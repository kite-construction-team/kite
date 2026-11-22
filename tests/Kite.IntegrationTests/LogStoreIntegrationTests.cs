using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Kite.Cli;
using Kite.Core.Logging;
using Kite.Core.Models;
using Kite.Core.Serialization;
using Kite.Core.Storage;
using Kite.Management.Core;
using Kite.Management.Web;
using Kite.Server.Hosting;
using Kite.Server.LogStore;
using Xunit;

namespace Kite.IntegrationTests;

public sealed class LogStoreIntegrationTests
{
    [Fact]
    public async Task LogStoreService_IngestsOtlpAndNdjson_EnforcesBearerAuth_AndStreamsLiveSseTail()
    {
        string tempHome = Path.Combine(Path.GetTempPath(), $"kite-logsvc-int-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempHome);
        try
        {
            var layout = new KiteHomeLayout(tempHome);
            layout.EnsureDirectoriesCreated();

            var cfg = new LogStoreConfig
            {
                Enabled = true,
                HttpPort = 0,
                ListenHost = "127.0.0.1",
                BearerToken = "kite-secret-token"
            };
            await AtomicJsonStore.WriteAtomicAsync(
                layout.ServerConfigPath,
                new ServerConfig
                {
                    Observability = new ObservabilityConfig { LogStore = cfg }
                },
                KiteJsonContext.Default.ServerConfig);

            await using var service = new KiteLogStoreService(layout, cfg, writeStatusDescriptor: true);
            await service.StartAsync();

            Assert.NotNull(service.EndpointDescriptor);
            Assert.True(File.Exists(layout.LogStoreStatusPath));
            string baseUrl = service.EndpointDescriptor!.HttpUrl;

            using var unauthClient = new HttpClient();
            HttpResponseMessage unauthorized = await unauthClient.GetAsync($"{baseUrl}/v1/stats");
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

            using var authedClient = new HttpClient();
            authedClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "kite-secret-token");

            // 1. Ingest NDJSON batch
            string ndjson = """
                {"level":"info","msg":"Worker booted cleanly","app":"api-app","traceId":"tr-001","region":"us-east"}
                {"level":"error","msg":"Redis socket reset by peer","app":"api-app","traceId":"tr-002","retry":"true"}
                """;
            using var ingestResp = await authedClient.PostAsync(
                $"{baseUrl}/v1/ingest",
                new StringContent(ndjson, Encoding.UTF8, "application/x-ndjson"));
            Assert.Equal(HttpStatusCode.OK, ingestResp.StatusCode);
            LogIngestAck? ack = JsonSerializer.Deserialize(
                await ingestResp.Content.ReadAsStringAsync(),
                LogStoreJsonContext.Default.LogIngestAck);
            Assert.NotNull(ack);
            Assert.Equal(2, ack!.Accepted);

            // 2. Ingest OTLP/HTTP JSON logs
            string otlpPayload = """
                {
                  "resourceLogs": [{
                    "resource": { "attributes": [{ "key": "service.name", "value": { "stringValue": "otlp-worker" } }] },
                    "scopeLogs": [{
                      "logRecords": [{
                        "severityText": "WARN",
                        "body": { "stringValue": "OTLP batch backpressure high" },
                        "traceId": "tr-otlp-9"
                      }]
                    }]
                  }]
                }
                """;
            using var otlpResp = await authedClient.PostAsync(
                $"{baseUrl}/v1/logs",
                new StringContent(otlpPayload, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, otlpResp.StatusCode);

            // 3. Query via KiteLogStoreClient (live HTTP path)
            using var client = new KiteLogStoreClient(layout);
            LogQueryResponse queryResp = await client.QueryAsync(new LogQueryRequest
            {
                App = "api-app",
                MinLevel = KiteLogLevel.Error,
                Limit = 10
            });
            Assert.Single(queryResp.Records);
            Assert.Equal("Redis socket reset by peer", queryResp.Records[0].Message);
            Assert.Equal("tr-002", queryResp.Records[0].TraceId);

            // 4. Verify live SSE tail (/v1/tail) streams both backlog and subsequent real-time record
            using var sseCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var tailed = new List<LogRecordView>();
            Task tailTask = client.StreamTailAsync(
                new LogQueryRequest { Query = "SseRealtimeEvent" },
                backlog: 10,
                rec =>
                {
                    tailed.Add(rec);
                    if (tailed.Count >= 1) sseCts.Cancel();
                    return ValueTask.CompletedTask;
                },
                sseCts.Token);

            await Task.Delay(200);
            using var livePost = await authedClient.PostAsync(
                $"{baseUrl}/v1/ingest",
                new StringContent("""{"level":"info","msg":"SseRealtimeEvent delivered instantly","app":"api-app"}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.OK, livePost.StatusCode);

            try { await tailTask; } catch (OperationCanceledException) { }
            Assert.Contains(tailed, r => r.Message.Contains("SseRealtimeEvent", StringComparison.Ordinal));
        }
        finally
        {
            if (Directory.Exists(tempHome))
            {
                try { Directory.Delete(tempHome, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task KiteServerEngine_CapturesHostedWorkerStdoutJson_AndCliAndUiQueryLiveAndOffline()
    {
        string tempHome = Path.Combine(Path.GetTempPath(), $"kite-logserver-int-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempHome);
        try
        {
            string nodeExe = ResolveExecutable("node", @"C:\Program Files\nodejs\node.exe");
            string scriptPath = Path.Combine(tempHome, "worker_logger.js");
            await File.WriteAllTextAsync(scriptPath, """
                const http = require('http');
                const url = require('url');
                console.log(JSON.stringify({
                  level: 'info',
                  msg: 'HostedNodeStarted',
                  injectedLogUrl: process.env.KITE_LOG_URL || '',
                  injectedOtlpUrl: process.env.OTEL_EXPORTER_OTLP_LOGS_ENDPOINT || '',
                  injectedApp: process.env.KITE_LOG_APP || ''
                }));
                console.error(JSON.stringify({
                  level: 'error',
                  msg: 'SampleStderrJsonFailure777',
                  traceId: 'trace-node-777'
                }));
                const server = http.createServer((req, res) => {
                  res.writeHead(200, {'Content-Type': 'text/plain'});
                  res.end('ok');
                });
                const u = new URL(process.env.KITE_UPSTREAM_URL || 'http://127.0.0.1:0');
                server.listen(Number(u.port), '127.0.0.1');
                """);

            var layout = new KiteHomeLayout(tempHome);
            layout.EnsureDirectoriesCreated();

            int edgePort = AllocateFreePort();
            await AtomicJsonStore.WriteAtomicAsync(layout.ServerConfigPath, new ServerConfig
            {
                ServerName = "LogStore-Test-Node",
                Observability = new ObservabilityConfig
                {
                    LogStore = new LogStoreConfig { Enabled = true, HttpPort = 0 }
                }
            }, KiteJsonContext.Default.ServerConfig);

            await AtomicJsonStore.WriteAtomicAsync(layout.GetPoolConfigPath("node-log-pool"), new ApplicationPoolConfig
            {
                Id = "node-log-pool",
                Name = "Node Log Pool",
                DesiredState = DesiredResourceState.Started,
                ProcessModel = new PoolProcessModelConfig { WorkerCount = 1, MinWorkers = 1, MaxWorkers = 1 }
            }, KiteJsonContext.Default.ApplicationPoolConfig);

            await AtomicJsonStore.WriteAtomicAsync(layout.GetSiteConfigPath("orders-site"), new SiteConfig
            {
                Id = "orders-site",
                Name = "Orders Site",
                DesiredState = DesiredResourceState.Started,
                Bindings = [new SiteBindingConfig { Protocol = "http", IpAddress = "127.0.0.1", Port = edgePort, Host = "*" }],
                RootApplication = new SiteApplicationConfig
                {
                    PoolId = "node-log-pool",
                    HostingMode = WorkloadHostingMode.OutOfProcessProxy,
                    Executable = nodeExe,
                    Arguments = $"\"{scriptPath}\"",
                    PhysicalPath = tempHome
                }
            }, KiteJsonContext.Default.SiteConfig);

            await using (var engine = new KiteServerEngine(layout, enableKestrelListeners: true, meshModeOverride: MeshMode.Disabled))
            {
                await engine.StartAsync(seedDefaultsIfEmpty: false);

                // Wait up to 3s for stdout/stderr JSON lines from the Node subprocess
                LogQueryResponse workerLogs = new();
                for (int i = 0; i < 30; i++)
                {
                    workerLogs = await engine.LogStoreService.Engine.QueryAsync(new LogQueryRequest
                    {
                        App = "orders-site",
                        Limit = 20
                    });
                    if (workerLogs.Records.Any(r => r.Message.Contains("SampleStderrJsonFailure777", StringComparison.Ordinal)) &&
                        workerLogs.Records.Any(r => r.Message.Contains("HostedNodeStarted", StringComparison.Ordinal)))
                    {
                        break;
                    }
                    await Task.Delay(100);
                }

                LogRecordView startedRec = Assert.Single(workerLogs.Records, r => r.Message == "HostedNodeStarted");
                Assert.NotNull(startedRec.Attributes);
                Assert.StartsWith("http://127.0.0.1:", startedRec.Attributes!["injectedLogUrl"]);
                Assert.EndsWith("/v1/logs", startedRec.Attributes["injectedOtlpUrl"]);
                Assert.Equal("orders-site", startedRec.Attributes["injectedApp"]);

                LogRecordView errRec = Assert.Single(workerLogs.Records, r => r.Message == "SampleStderrJsonFailure777");
                Assert.Equal(KiteLogLevel.Error, errRec.Level);
                Assert.Equal("trace-node-777", errRec.TraceId);

                await engine.LogStoreService.Engine.FlushAsync();

                // Verify Web Management Host API + Scope=logs Explorer UI
                await using var uiHost = new KiteInMemoryHost(layout);
                await uiHost.StartAsync(seedDefaults: false);

                using InMemoryUiResponse uiResp = await uiHost.SendAsync("GET", "/?scope=logs&app=orders-site");
                string html = await ReadUiResponseAsync(uiResp);
                Assert.Contains("Log Store Service", html);
                Assert.Contains("SampleStderrJsonFailure777", html);

                using InMemoryUiResponse apiResp = await uiHost.SendAsync("GET", "/api/logs/query?q=SampleStderrJsonFailure777");
                string apiJson = await ReadUiResponseAsync(apiResp);
                LogQueryResponse? parsedApi = JsonSerializer.Deserialize(apiJson, LogStoreJsonContext.Default.LogQueryResponse);
                Assert.NotNull(parsedApi);
                Assert.Single(parsedApi!.Records);

                // Verify CLI `kite logs` live HTTP query & --stats
                var cliOut = new StringWriter();
                var cliErr = new StringWriter();
                int exitCode = await KiteCliRunner.ExecuteAsync(
                    ["logs", "--home", tempHome, "--app", "orders-site", "--level", "error", "--q", "SampleStderrJsonFailure777"],
                    cliOut,
                    cliErr);
                Assert.Equal(0, exitCode);
                Assert.Contains("SampleStderrJsonFailure777", cliOut.ToString());
                Assert.Contains("trace=trace-node-777", cliOut.ToString());
            }

            // Now server is stopped/disposed -> verify CLI offline forensic query against sealed disk segments!
            var offlineOut = new StringWriter();
            var offlineErr = new StringWriter();
            int offlineCode = await KiteCliRunner.ExecuteAsync(
                ["logs", "--home", tempHome, "--trace", "trace-node-777", "--json"],
                offlineOut,
                offlineErr);
            Assert.Equal(0, offlineCode);
            Assert.Contains("SampleStderrJsonFailure777", offlineOut.ToString());

            var statsOut = new StringWriter();
            int statsCode = await KiteCliRunner.ExecuteAsync(["logs", "--home", tempHome, "--stats"], statsOut, new StringWriter());
            Assert.Equal(0, statsCode);
            Assert.Contains("orders-site", statsOut.ToString());
        }
        finally
        {
            if (Directory.Exists(tempHome))
            {
                try { Directory.Delete(tempHome, recursive: true); } catch { }
            }
        }
    }

    private static async Task<string> ReadUiResponseAsync(InMemoryUiResponse resp)
    {
        resp.BodyStream.Position = 0;
        using var reader = new StreamReader(resp.BodyStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
        return await reader.ReadToEndAsync();
    }

    private static string ResolveExecutable(string cmd, string fallbackWindowsPath)
    {
        if (OperatingSystem.IsWindows() && File.Exists(fallbackWindowsPath))
        {
            return fallbackWindowsPath;
        }
        return cmd;
    }

    private static int AllocateFreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
