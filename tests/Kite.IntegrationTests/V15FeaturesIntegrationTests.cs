using System.IO.Compression;
using System.Text;
using Kite.Cli;
using Kite.Core.Models;
using Kite.Core.Serialization;
using Kite.Core.Storage;
using Kite.Grid;
using Kite.Management.Web;
using Kite.Server.Hosting;
using Xunit;

namespace Kite.IntegrationTests;

public sealed class V15FeaturesIntegrationTests
{
    [Fact]
    public async Task KiteGridPhase2_MultiNodeMapFailoverPinningAndScaffold_WorkEndToEnd()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"kite-v15-grid-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            // 1. Test `kite grid new` scaffolding for Rust, Go, and TS
            foreach (string lang in new[] { "rust", "go", "ts" })
            {
                string scaffoldOut = Path.Combine(tempRoot, $"worker-{lang}");
                using var swOut = new StringWriter();
                using var swErr = new StringWriter();
                int exit = await KiteCliRunner.ExecuteAsync(["grid", "new", $"demo-{lang}", "--lang", lang, "--out", scaffoldOut], swOut, swErr);
                Assert.Equal(0, exit);
                Assert.True(Directory.Exists(scaffoldOut));
            }

            // 2. Generate PQC signing keypair + two node identity keypairs (ECDSA-P384 + ML-DSA-87)
            (string modPriv, string modPub) = GridCrypto.GenerateSigningKeyPair();
            (string nodeAPriv, string nodeAPub) = GridCrypto.GenerateSigningKeyPair();
            (string nodeBPriv, string nodeBPub) = GridCrypto.GenerateSigningKeyPair();

            // Start Coordinator with PinnedNodePublicKeys (only node-a & node-b are trusted!)
            const string token = "v15-grid-secret";
            await using var coordinator = new KiteGridCoordinator(new KiteGridCoordinatorOptions(
                Port: 0,
                ListenHost: "127.0.0.1",
                JoinToken: token,
                StorageDirectory: Path.Combine(tempRoot, "coord"),
                JobTimeoutMs: 10_000,
                PinnedNodePublicKeys: [nodeAPub, nodeBPub]));
            await coordinator.StartAsync();

            // Node A connects with primary unreachable URL + coordinator as FallbackCoordinatorUrl (proves failover!)
            var layoutA = new KiteHomeLayout(Path.Combine(tempRoot, "node-a"));
            layoutA.EnsureDirectoriesCreated();
            await using var agentA = new KiteGridNodeAgent(layoutA, defaultNodeId: "node-a");
            await agentA.ReconcileConfigAsync(new GridConfig
            {
                Enabled = true,
                CoordinatorUrl = "ws://127.0.0.1:1/__kite/grid/ws", // unreachable primary
                FallbackCoordinatorUrls = [coordinator.WebSocketUrl],
                JoinToken = token,
                Region = "eu-central",
                NodeId = "node-a",
                NodeIdentityPrivateKeyPem = nodeAPriv,
                RequireSignedModules = true,
                TrustedSigningPublicKeys = [modPub]
            });

            // Node B connects directly with its pinned PQC identity key
            var layoutB = new KiteHomeLayout(Path.Combine(tempRoot, "node-b"));
            layoutB.EnsureDirectoriesCreated();
            await using var agentB = new KiteGridNodeAgent(layoutB, defaultNodeId: "node-b");
            await agentB.ReconcileConfigAsync(new GridConfig
            {
                Enabled = true,
                CoordinatorUrl = coordinator.WebSocketUrl,
                JoinToken = token,
                Region = "eu-central",
                NodeId = "node-b",
                NodeIdentityPrivateKeyPem = nodeBPriv,
                RequireSignedModules = true,
                TrustedSigningPublicKeys = [modPub]
            });

            for (int i = 0; i < 80 && (!agentA.IsConnected || !agentB.IsConnected); i++)
            {
                await Task.Delay(50);
            }
            Assert.True(agentA.IsConnected, "Node A did not fail over to fallback coordinator.");
            Assert.True(agentB.IsConnected, "Node B did not connect with pinned PQC identity.");

            // Deploy signed echo worker and run multi-node MapAsync fan-out across 6 items
            using var client = new KiteGridClient(coordinator.ListeningUrl, token);
            await client.DeployModuleAsync("echo", GridWasmTemplates.BuildEchoHttpWorker(), modPriv);

            GridHttpRequest[] batch = Enumerable.Range(0, 6)
                .Select(i => GridRequest.Get($"/item/{i}").Query("idx", i.ToString()).Build())
                .ToArray();

            GridMapResponse mapResp = await client.MapAsync("echo", batch, preferredRegion: "eu-central", maxParallelism: 6);
            Assert.Equal(6, mapResp.TotalItems);
            Assert.Equal(6, mapResp.SucceededCount);
            Assert.Equal(0, mapResp.FailedCount);
            Assert.True(mapResp.TotalFuelConsumed > 0);
            Assert.All(mapResp.Results, r => Assert.True(r.Succeeded));
            // Verify both contributor nodes participated in the map fan-out
            HashSet<string> usedNodes = mapResp.Results.Select(static r => r.NodeId!).ToHashSet(StringComparer.Ordinal);
            Assert.Contains("node-a", usedNodes);
            Assert.Contains("node-b", usedNodes);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task StudioGridAndTracesWaterfall_AndReplayApi_WorkEndToEnd()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"kite-v15-studio-{Guid.NewGuid():N}");
        var layout = new KiteHomeLayout(tempRoot);
        layout.EnsureDirectoriesCreated();

        try
        {
            await using var uiHost = new KiteInMemoryHost(layout);
            await uiHost.StartAsync(seedDefaults: true);

            // 1. Render Studio Kite Grid tab and save opt-in config via POST /actions/grid-save
            InMemoryUiResponse gridGet = await uiHost.SendAsync("GET", "/?scope=grid");
            Assert.Equal(200, gridGet.StatusCode);
            string gridHtml = await new StreamReader(gridGet.BodyStream).ReadToEndAsync();
            Assert.Contains("Kite Grid Distributed Wasm Compute", gridHtml);
            Assert.Contains("ECDH-P384+ML-KEM-1024+AES-256-GCM", gridHtml);

            string postBody = "gridEnabled=true&coordinatorUrl=ws%3A%2F%2F127.0.0.1%3A8480%2F__kite%2Fgrid%2Fws&region=us-east&maxConcurrentJobs=8&maxMemoryMbPerJob=32&maxFuelPerJob=20000000&maxExecutionMs=5000&pauseAboveLocalRps=250&requireSignedModules=true&allowEphemeralKv=true";
            using var postMs = new MemoryStream(Encoding.UTF8.GetBytes(postBody));
            InMemoryUiResponse gridSave = await uiHost.SendAsync("POST", "/actions/grid-save?scope=grid", postMs, "application/x-www-form-urlencoded");
            Assert.Equal(200, gridSave.StatusCode);

            (ServerConfig? savedSrv, _) = await AtomicJsonStore.ReadWithHashAsync(layout.ServerConfigPath, KiteJsonContext.Default.ServerConfig);
            Assert.NotNull(savedSrv);
            Assert.True(savedSrv!.Grid.Enabled);
            Assert.Equal("us-east", savedSrv.Grid.Region);
            Assert.Equal(8, savedSrv.Grid.MaxConcurrentJobs);
            Assert.True(savedSrv.Grid.Capabilities.AllowEphemeralKv);

            // 2. Seed a live trace snapshot and verify Studio Traces Waterfall view + /api/traces JSON
            var sampleTraces = new List<RequestTraceEntry>
            {
                new()
                {
                    TraceId = "0123456789abcdef0123456789abcdef",
                    Method = "GET",
                    Scheme = "http",
                    Host = "127.0.0.1:8080",
                    Path = "/hello",
                    Protocol = "HTTP/2",
                    StatusCode = 200,
                    SiteId = "default-site",
                    TotalDurationMs = 3.25,
                    Spans =
                    [
                        new RequestTraceSpan { Name = "RouteAndPolicy", StartOffsetMs = 0, DurationMs = 0.75, Category = "routing" },
                        new RequestTraceSpan { Name = "ExecuteAndSend", StartOffsetMs = 0.75, DurationMs = 2.50, Category = "handler" }
                    ]
                }
            };
            await AtomicJsonStore.WriteAtomicAsync(layout.TracesSnapshotPath, sampleTraces, KiteJsonContext.Default.ListRequestTraceEntry);

            InMemoryUiResponse tracesPage = await uiHost.SendAsync("GET", "/?scope=traces");
            Assert.Equal(200, tracesPage.StatusCode);
            string tracesHtml = await new StreamReader(tracesPage.BodyStream).ReadToEndAsync();
            Assert.Contains("Request Inspector, Trace Waterfall &amp; Replay", tracesHtml);
            Assert.Contains("RouteAndPolicy", tracesHtml);
            Assert.Contains("Replay", tracesHtml);

            InMemoryUiResponse tracesJson = await uiHost.SendAsync("GET", "/api/traces");
            Assert.Equal(200, tracesJson.StatusCode);
            string jsonBody = await new StreamReader(tracesJson.BodyStream).ReadToEndAsync();
            Assert.Contains("0123456789abcdef", jsonBody);

            // Replay guardrail must reject non-loopback targets (SSRF protection)
            using var badReplayMs = new MemoryStream(Encoding.UTF8.GetBytes("method=GET&url=http%3A%2F%2Fexample.com%2F"));
            InMemoryUiResponse ssrfBlocked = await uiHost.SendAsync("POST", "/api/traces/replay", badReplayMs, "application/x-www-form-urlencoded");
            Assert.Equal(403, ssrfBlocked.StatusCode);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task KiteUpgrade_VerifiesPostQuantumSignatureAndSwapsBinariesAtomically()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"kite-v15-upgrade-{Guid.NewGuid():N}");
        string installDir = Path.Combine(tempRoot, "install");
        string archivePath = Path.Combine(tempRoot, "kite-v1.5.0-win-x64.zip");
        Directory.CreateDirectory(installDir);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(installDir, "kite.version.txt"), "1.4.0");

            using (var zip = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                ZipArchiveEntry entry = zip.CreateEntry("kite.version.txt");
                using var sw = new StreamWriter(entry.Open());
                await sw.WriteAsync("1.5.0");
            }

            byte[] zipBytes = await File.ReadAllBytesAsync(archivePath);
            (string privPem, string pubB64) = GridCrypto.GenerateSigningKeyPair();
            (string sigB64, _) = GridCrypto.SignModule(zipBytes, privPem);
            await File.WriteAllTextAsync(archivePath + ".sig", sigB64);

            // 1. Valid ECDSA-P384 + ML-DSA-87 signed upgrade succeeds and swaps file atomically
            using var okOut = new StringWriter();
            using var okErr = new StringWriter();
            int okExit = await KiteCliRunner.ExecuteAsync(
                ["upgrade", "--from-archive", archivePath, "--verify-key", pubB64, "--target-dir", installDir],
                okOut,
                okErr);
            Assert.Equal(0, okExit);
            Assert.Contains("Kite Upgrade Complete", okOut.ToString());
            Assert.Equal("1.5.0", (await File.ReadAllTextAsync(Path.Combine(installDir, "kite.version.txt"))).Trim());

            // 2. Tampered archive must be rejected before modifying installDir
            zipBytes[^1] ^= 0xFF;
            string badZipPath = Path.Combine(tempRoot, "tampered.zip");
            await File.WriteAllBytesAsync(badZipPath, zipBytes);
            using var badOut = new StringWriter();
            using var badErr = new StringWriter();
            int badExit = await KiteCliRunner.ExecuteAsync(
                ["upgrade", "--from-archive", badZipPath, "--sig", sigB64, "--verify-key", pubB64, "--target-dir", installDir],
                badOut,
                badErr);
            Assert.Equal(1, badExit);
            Assert.Contains("failed", badErr.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }
}
