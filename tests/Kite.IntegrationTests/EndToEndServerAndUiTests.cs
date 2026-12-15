using System.Text;
using Kite.Core.Models;
using Kite.Core.Serialization;
using Kite.Core.Storage;
using Kite.Management.Web;
using Kite.Server.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Kite.IntegrationTests;

public sealed class EndToEndServerAndUiTests
{
    [Fact]
    public async Task FullStack_FilesystemControlPlane_DualWorkloadHosting_AndZeroPortDesktopUiBridge()
    {
        string tempHome = Path.Combine(Path.GetTempPath(), $"kite-e2e-{Guid.NewGuid():N}");
        var layout = new KiteHomeLayout(tempHome);
        layout.EnsureDirectoriesCreated();

        string staticRoot = Path.Combine(tempHome, "www-root");
        string vdirMedia = Path.Combine(tempHome, "shared-media");
        Directory.CreateDirectory(staticRoot);
        Directory.CreateDirectory(vdirMedia);

        await File.WriteAllTextAsync(Path.Combine(staticRoot, "index.html"), "<h1>Root Static Site</h1>");
        await File.WriteAllTextAsync(Path.Combine(vdirMedia, "banner.txt"), "VirtualDirectoryBannerContent");

        // Start a real upstream Kestrel server for testing Mode A (OutOfProcessProxy / ExternalReverseProxy)
        string upstreamPipe = $"kite-e2e-proxy-{Guid.NewGuid():N}";
        WebApplicationBuilder upstreamBuilder = WebApplication.CreateSlimBuilder();
        upstreamBuilder.Logging.ClearProviders();
        if (OperatingSystem.IsWindows())
        {
            upstreamBuilder.WebHost.UseNamedPipes(options =>
            {
                options.CreateNamedPipeServerStream = static ctx => new System.IO.Pipes.NamedPipeServerStream(
                    ctx.NamedPipeEndPoint.PipeName,
                    System.IO.Pipes.PipeDirection.InOut,
                    System.IO.Pipes.NamedPipeServerStream.MaxAllowedServerInstances,
                    System.IO.Pipes.PipeTransmissionMode.Byte,
                    System.IO.Pipes.PipeOptions.Asynchronous);
            });
        }
        upstreamBuilder.WebHost.ConfigureKestrel(k => k.ListenNamedPipe(upstreamPipe));
        await using WebApplication upstreamApp = upstreamBuilder.Build();
        upstreamApp.Run(async ctx =>
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync($$"""{"mode":"ModeA_Proxy","path":"{{ctx.Request.Path}}"}""");
        });
        await upstreamApp.StartAsync();
        string upstreamUrl = $"http://{upstreamPipe}.pipe.local";

        try
        {
            // 1. Seed Application Pools (Pool 1: Mode B KiteWorkerIpc, Pool 2: Mode A Proxy)
            var ipcPool = new ApplicationPoolConfig
            {
                Id = "ipc-pool",
                Name = "IPC Worker Pool",
                DesiredState = DesiredResourceState.Started,
                RecycleVersion = 1,
                ProcessModel = new PoolProcessModelConfig { WorkerCount = 2, GcMode = PoolGcMode.DatasServer }
            };
            var proxyPool = new ApplicationPoolConfig
            {
                Id = "proxy-pool",
                Name = "Reverse Proxy Pool",
                DesiredState = DesiredResourceState.Started,
                RecycleVersion = 1
            };

            await AtomicJsonStore.WriteAtomicAsync(layout.GetPoolConfigPath(ipcPool.Id), ipcPool, KiteJsonContext.Default.ApplicationPoolConfig);
            await AtomicJsonStore.WriteAtomicAsync(layout.GetPoolConfigPath(proxyPool.Id), proxyPool, KiteJsonContext.Default.ApplicationPoolConfig);

            // 2. Seed Site with Root Static App + Virtual Directory (/media) + Nested App (/ipc-api) + Nested App (/proxy-api)
            var site = new SiteConfig
            {
                Id = "enterprise-portal",
                Name = "Enterprise Portal",
                DesiredState = DesiredResourceState.Started,
                Bindings =
                [
                    new SiteBindingConfig { Protocol = "http", IpAddress = "*", Port = 18080, Host = "portal.kite.local" }
                ],
                RootApplication = new SiteApplicationConfig
                {
                    Path = "/",
                    PoolId = "ipc-pool",
                    PhysicalPath = staticRoot,
                    HostingMode = WorkloadHostingMode.StaticOnly,
                    VirtualDirectories =
                    [
                        new VirtualDirectoryConfig { VirtualPath = "/media", PhysicalPath = vdirMedia }
                    ]
                },
                NestedApplications =
                [
                    new SiteApplicationConfig
                    {
                        Path = "/ipc-api",
                        PoolId = "ipc-pool",
                        HostingMode = WorkloadHostingMode.KiteWorkerIpc
                    },
                    new SiteApplicationConfig
                    {
                        Path = "/proxy-api",
                        PoolId = "proxy-pool",
                        HostingMode = WorkloadHostingMode.ExternalReverseProxy,
                        UpstreamUrl = upstreamUrl
                    }
                ]
            };

            await AtomicJsonStore.WriteAtomicAsync(layout.GetSiteConfigPath(site.Id), site, KiteJsonContext.Default.SiteConfig);

            // 2b. Before KiteServerEngine starts, verify KiteManagementService accurately reports Offline & Stopped
            var preStartMgmt = new Kite.Management.Core.KiteManagementService(layout);
            var offlineSnapshot = await preStartMgmt.GetWorkspaceSnapshotAsync();
            Assert.False(offlineSnapshot.IsServerOnline);
            Assert.All(offlineSnapshot.Pools, p => Assert.Equal(RuntimeResourceState.Stopped, p.EffectiveState));
            Assert.All(offlineSnapshot.Sites, s => Assert.Equal(RuntimeResourceState.Stopped, s.EffectiveState));

            // 3. Start KiteServerEngine (in-memory listener mode for deterministic test execution)
            await using var serverEngine = new KiteServerEngine(layout, enableKestrelListeners: false);
            await serverEngine.StartAsync(seedDefaultsIfEmpty: false);

            var onlineSnapshot = await preStartMgmt.GetWorkspaceSnapshotAsync();
            Assert.True(onlineSnapshot.IsServerOnline);
            Assert.All(onlineSnapshot.Pools, p => Assert.Equal(RuntimeResourceState.Started, p.EffectiveState));
            Assert.All(onlineSnapshot.Sites, s => Assert.Equal(RuntimeResourceState.Started, s.EffectiveState));

            // Verify state/*.status.json files were written to disk
            Assert.True(File.Exists(layout.ServerStatusPath));
            Assert.True(File.Exists(layout.GetPoolStatusPath("ipc-pool")));
            Assert.True(File.Exists(layout.GetSiteStatusPath("enterprise-portal")));

            // 4. Verify Root Static File serving
            DefaultHttpContext staticCtx = CreatePortalRequest("GET", "/");
            await serverEngine.Pipeline.ExecuteAsync(staticCtx);
            Assert.Equal(200, staticCtx.Response.StatusCode);
            Assert.Contains("Root Static Site", ReadBody(staticCtx));

            // 5. Verify Virtual Directory (/media/banner.txt) serving
            DefaultHttpContext vdirCtx = CreatePortalRequest("GET", "/media/banner.txt");
            await serverEngine.Pipeline.ExecuteAsync(vdirCtx);
            Assert.Equal(200, vdirCtx.Response.StatusCode);
            Assert.Equal("VirtualDirectoryBannerContent", ReadBody(vdirCtx));

            // 6. Verify Nested Application Mode B (KiteWorkerIpc over Named Pipes)
            DefaultHttpContext ipcCtx = CreatePortalRequest("GET", "/ipc-api/orders");
            await serverEngine.Pipeline.ExecuteAsync(ipcCtx);
            Assert.Equal(200, ipcCtx.Response.StatusCode);
            string ipcJson = ReadBody(ipcCtx);
            Assert.Contains("\"mode\":\"KiteWorkerIpc\"", ipcJson);
            Assert.Contains("\"/orders\"", ipcJson);

            // 7. Verify Nested Application Mode A (Reverse Proxy over HTTP Loopback)
            DefaultHttpContext proxyCtx = CreatePortalRequest("GET", "/proxy-api/customers");
            await serverEngine.Pipeline.ExecuteAsync(proxyCtx);
            Assert.Equal(200, proxyCtx.Response.StatusCode);
            string proxyJson = ReadBody(proxyCtx);
            Assert.Contains("\"mode\":\"ModeA_Proxy\"", proxyJson);
            Assert.Contains("\"/customers\"", proxyJson);

            // 8. Start Zero-Port Desktop UI In-Memory Bridge (KiteInMemoryHost) and verify all Top Menu Bar Scopes
            await using var uiHost = new KiteInMemoryHost(layout);
            await uiHost.StartAsync(seedDefaults: false);

            // Scope: Server
            using InMemoryHttpResponse serverPage = await uiHost.DispatchAsync(new InMemoryHttpRequest
            {
                Method = "GET",
                PathAndQuery = "/?scope=server"
            });
            Assert.Equal(200, serverPage.StatusCode);
            string serverHtml = await serverPage.ReadBodyAsStringAsync();
            Assert.Contains("Server Node:", serverHtml);
            Assert.Contains("IPC Worker Pool", serverHtml);
            Assert.Contains("Enterprise Portal", serverHtml);
            Assert.DoesNotContain("v@p.Config.RecycleVersion", serverHtml);
            Assert.Contains("v1", serverHtml);

            // Scope: Application Pools
            using InMemoryHttpResponse poolsPage = await uiHost.DispatchAsync(new InMemoryHttpRequest
            {
                Method = "GET",
                PathAndQuery = "/?scope=pools&entity=ipc-pool"
            });
            Assert.Equal(200, poolsPage.StatusCode);
            string poolsHtml = await poolsPage.ReadBodyAsStringAsync();
            Assert.Contains("Application Pool: IPC Worker Pool", poolsHtml);
            Assert.Contains("Overlapped Recycle", poolsHtml);

            // Scope: Sites
            using InMemoryHttpResponse sitesPage = await uiHost.DispatchAsync(new InMemoryHttpRequest
            {
                Method = "GET",
                PathAndQuery = "/?scope=sites&entity=enterprise-portal"
            });
            Assert.Equal(200, sitesPage.StatusCode);
            string sitesHtml = await sitesPage.ReadBodyAsStringAsync();
            Assert.Contains("Site: Enterprise Portal", sitesHtml);
            Assert.Contains("/ipc-api", sitesHtml);
            Assert.Contains("/proxy-api", sitesHtml);

            // 9. Trigger Overlapped Recycle from the Desktop UI via POST (writes to config/pools/ipc-pool.json)
            string formBody = "poolId=ipc-pool&actionType=recycle";
            using InMemoryHttpResponse recyclePost = await uiHost.DispatchAsync(new InMemoryHttpRequest
            {
                Method = "POST",
                PathAndQuery = "/?handler=PoolAction",
                ContentType = "application/x-www-form-urlencoded",
                Body = Encoding.UTF8.GetBytes(formBody)
            });
            Assert.Equal(200, recyclePost.StatusCode);
            string recycleHtml = await recyclePost.ReadBodyAsStringAsync();
            Assert.Contains("RecycleVersion=2", recycleHtml);

            // Reconcile on server and verify AppliedRecycleVersion updated to 2 via filesystem!
            await serverEngine.ConfigMonitor.ReloadIfChangedAsync();
            Assert.Equal(2, serverEngine.GetPoolSupervisor("ipc-pool")!.AppliedRecycleVersion);
        }
        finally
        {
            await upstreamApp.StopAsync();
            if (Directory.Exists(tempHome))
            {
                try { Directory.Delete(tempHome, recursive: true); } catch { }
            }
        }
    }

    [Fact]
    public async Task DashboardTelemetryGraphs_ReflectRealTrafficAndSwitchModes()
    {
        string tempHome = Path.Combine(Path.GetTempPath(), $"kite-graphs-{Guid.NewGuid():N}");
        var layout = new KiteHomeLayout(tempHome);
        layout.EnsureDirectoriesCreated();

        try
        {
            await using var serverEngine = new KiteServerEngine(layout, enableKestrelListeners: false);
            await serverEngine.StartAsync(seedDefaultsIfEmpty: true);

            await using var uiHost = new KiteInMemoryHost(layout);
            await uiHost.StartAsync(seedDefaults: true);

            // 1. Initial idle dashboard renders flat baseline sparkline (never hardcoded mock curve)
            using InMemoryUiResponse idlePage = await uiHost.SendAsync("/?scope=server");
            Assert.Equal(200, idlePage.StatusCode);
            string idleHtml = await idlePage.ReadBodyAsStringAsync();
            Assert.Contains($"Kite Manager Studio v{KiteInMemoryHost.AppVersion}", idleHtml);
            Assert.DoesNotContain("Kite Manager Studio v10.0", idleHtml);
            Assert.DoesNotContain("M0,26 Q20,28 40,18 T80,20 T120,10 T160,8", idleHtml);
            Assert.Contains("id=\"spark-line\"", idleHtml);
            Assert.Contains("id=\"telemetry-chart-svg\"", idleHtml);
            Assert.Contains("d=\"M0,33 L160,33\"", idleHtml);

            // 2. Drive real 2xx and 4xx traffic across two telemetry publish intervals
            for (int i = 0; i < 4; i++)
            {
                var okCtx = new DefaultHttpContext();
                okCtx.Request.Method = "GET";
                okCtx.Request.Scheme = "http";
                okCtx.Request.Headers["Host"] = "localhost";
                okCtx.Connection.LocalPort = 80;
                okCtx.Request.Path = "/index.html";
                okCtx.Response.Body = new MemoryStream();
                await serverEngine.Pipeline.ExecuteAsync(okCtx);
                Assert.Equal(200, okCtx.Response.StatusCode);
            }
            await serverEngine.PublishStateSnapshotsAsync();

            for (int i = 0; i < 2; i++)
            {
                var notFoundCtx = new DefaultHttpContext();
                notFoundCtx.Request.Method = "GET";
                notFoundCtx.Request.Scheme = "http";
                notFoundCtx.Request.Headers["Host"] = "localhost";
                notFoundCtx.Connection.LocalPort = 80;
                notFoundCtx.Request.Path = "/missing-endpoint-" + i;
                notFoundCtx.Response.Body = new MemoryStream();
                await serverEngine.Pipeline.ExecuteAsync(notFoundCtx);
                Assert.Equal(404, notFoundCtx.Response.StatusCode);
            }
            await serverEngine.PublishStateSnapshotsAsync();

            // 3. /api/telemetry immediately sees new ServerStatus buckets without waiting for 1s cache expiry
            using InMemoryUiResponse telemetryResp = await uiHost.SendAsync("/api/telemetry");
            Assert.Equal(200, telemetryResp.StatusCode);
            string telemetryJson = await telemetryResp.ReadBodyAsStringAsync();
            Assert.Contains("\"requests\":6", telemetryJson);
            Assert.Contains("\"c2\":4", telemetryJson);
            Assert.Contains("\"c4\":2", telemetryJson);

            // 4. Dashboard SSR now plots real non-flat curves in both sparkline & 4-series chart
            using InMemoryUiResponse activePage = await uiHost.SendAsync("/?scope=server");
            string activeHtml = await activePage.ReadBodyAsStringAsync();
            Assert.DoesNotContain("d=\"M0,33 L160,33\"", activeHtml);
            Assert.Contains("peak 4 req/bucket", activeHtml);
            Assert.Contains("id=\"chart-line-4xx\"", activeHtml);
            Assert.Contains("setTelemetryChartMode('rps')", activeHtml);
        }
        finally
        {
            if (Directory.Exists(tempHome))
            {
                try { Directory.Delete(tempHome, recursive: true); } catch { }
            }
        }
    }

    private static DefaultHttpContext CreatePortalRequest(string method, string path)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = method;
        ctx.Request.Scheme = "http";
        ctx.Request.Headers["Host"] = "portal.kite.local:18080";
        ctx.Connection.LocalPort = 18080;
        ctx.Request.Path = path;
        ctx.Response.Body = new MemoryStream();
        return ctx;
    }

    [Fact]
    public async Task AdminUi_AddingSecondLocalhostBinding_DoesNotDuplicateSite_AndServesBothBindingsLive()
    {
        string tempHome = Path.Combine(Path.GetTempPath(), $"kite-multibind-e2e-{Guid.NewGuid():N}");
        var layout = new KiteHomeLayout(tempHome);

        static int AllocateFreePort()
        {
            using var l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            l.Start();
            return ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
        }

        int port1 = AllocateFreePort();
        int port2 = AllocateFreePort();
        int port3 = AllocateFreePort();

        try
        {
            layout.EnsureDirectoriesCreated();
            string siteRoot = Path.Combine(tempHome, "wwwroot", "demo-site");
            Directory.CreateDirectory(siteRoot);
            await File.WriteAllTextAsync(Path.Combine(siteRoot, "index.html"), "<h1>Multi-Binding Live OK</h1>");

            await AtomicJsonStore.WriteAtomicAsync(layout.ServerConfigPath, new ServerConfig
            {
                ServerName = "MultiBind-Test",
                Mesh = new MeshConfig { Mode = MeshMode.Disabled },
                Observability = new ObservabilityConfig { LogStore = new LogStoreConfig { Enabled = false } }
            }, KiteJsonContext.Default.ServerConfig);

            await AtomicJsonStore.WriteAtomicAsync(layout.GetPoolConfigPath("default-pool"), new ApplicationPoolConfig
            {
                Id = "default-pool",
                Name = "Default Pool",
                DesiredState = DesiredResourceState.Started,
                ProcessModel = new PoolProcessModelConfig { WorkerCount = 0 }
            }, KiteJsonContext.Default.ApplicationPoolConfig);

            // Seed site under a non-canonical .site.json filename that sorts AFTER demo-site.site.json
            // (plus a non-.site.json file that must be ignored completely).
            var initialSite = new SiteConfig
            {
                Id = "demo-site",
                Name = "Demo Local Site",
                DesiredState = DesiredResourceState.Started,
                Bindings =
                [
                    new SiteBindingConfig { Protocol = "http", IpAddress = "127.0.0.1", Port = port1, Host = "localhost" }
                ],
                RootApplication = new SiteApplicationConfig
                {
                    Path = "/",
                    PoolId = "default-pool",
                    PhysicalPath = siteRoot,
                    HostingMode = WorkloadHostingMode.StaticOnly
                }
            };
            string nonCanonicalPath = Path.Combine(layout.SitesConfigDirectory, "z-custom-site.site.json");
            await AtomicJsonStore.WriteAtomicAsync(nonCanonicalPath, initialSite, KiteJsonContext.Default.SiteConfig);
            await AtomicJsonStore.WriteAtomicAsync(
                Path.Combine(layout.SitesConfigDirectory, "ignored-without-suffix.json"),
                new SiteConfig { Id = "ignored-site", Name = "Ignored Site", DesiredState = DesiredResourceState.Started },
                KiteJsonContext.Default.SiteConfig);

            await using var engine = new KiteServerEngine(layout, enableKestrelListeners: true, meshModeOverride: MeshMode.Disabled);
            await engine.StartAsync(seedDefaultsIfEmpty: false);

            await using var uiHost = new KiteInMemoryHost(layout);
            await uiHost.StartAsync(seedDefaults: false);

            // 1. Edit site via Admin UI Raw JSON editor to add a second localhost binding (and a host:port alias)
            initialSite.Bindings.Add(new SiteBindingConfig
            {
                Protocol = "http",
                IpAddress = "127.0.0.1",
                Port = port2,
                Host = $"localhost:{port2}"
            });
            initialSite.Bindings.Add(new SiteBindingConfig
            {
                Protocol = "http",
                IpAddress = "127.0.0.1",
                Port = port1,
                Host = "alt.localhost"
            });

            string updatedJson = System.Text.Json.JsonSerializer.Serialize(initialSite, KiteJsonContext.Default.SiteConfig);
            string rawForm = $"targetSiteId=demo-site&rawJson={Uri.EscapeDataString(updatedJson)}";
            using var rawStream = new MemoryStream(Encoding.UTF8.GetBytes(rawForm));
            using InMemoryUiResponse rawResp = await uiHost.SendAsync("POST", "/actions/raw-config-save", rawStream, "application/x-www-form-urlencoded");
            Assert.Equal(200, rawResp.StatusCode);

            // Non-canonical stale .site.json file must be cleaned up -> exactly 1 *.site.json file on disk, zero UI duplicates
            string[] siteFiles = Directory.GetFiles(layout.SitesConfigDirectory, KiteHomeLayout.SiteConfigSearchPattern);
            Assert.Single(siteFiles);
            Assert.Equal("demo-site.site.json", Path.GetFileName(siteFiles[0]), StringComparer.OrdinalIgnoreCase);

            var snap = await uiHost.ManagementService.GetWorkspaceSnapshotAsync();
            Assert.Single(snap.Sites);
            Assert.Equal("demo-site", snap.Sites[0].Config.Id);
            Assert.Equal(3, snap.Sites[0].Config.Bindings.Count);

            // Wait for hot-reload & Kestrel listener rebind
            await engine.ConfigMonitor.ReloadIfChangedAsync();

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

            async Task<string> FetchWithHostAsync(int port, string hostHeader)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/");
                req.Headers.Host = hostHeader;
                using HttpResponseMessage resp = await http.SendAsync(req);
                Assert.Equal(System.Net.HttpStatusCode.OK, resp.StatusCode);
                return await resp.Content.ReadAsStringAsync();
            }

            Assert.Contains("Multi-Binding Live OK", await FetchWithHostAsync(port1, $"localhost:{port1}"));
            Assert.Contains("Multi-Binding Live OK", await FetchWithHostAsync(port2, $"localhost:{port2}"));
            Assert.Contains("Multi-Binding Live OK", await FetchWithHostAsync(port1, $"alt.localhost:{port1}"));

            // 2. Saving via the Sites tab form with extraBindings preserves existing & adds a 3rd port live
            string extraLines = $"http://127.0.0.1:{port2}/localhost\nhttp://127.0.0.1:{port1}/alt.localhost\nhttp://127.0.0.1:{port3}/third.localhost";
            string siteForm =
                $"id=demo-site&name=Demo+Local+Site&poolId=default-pool&physicalPath={Uri.EscapeDataString(siteRoot)}" +
                $"&hostingMode=StaticOnly&hostHeader=localhost&httpPort={port1}&routingFieldsPresent=true" +
                $"&extraBindingsPresent=true&extraBindings={Uri.EscapeDataString(extraLines)}";
            using var siteFormStream = new MemoryStream(Encoding.UTF8.GetBytes(siteForm));
            using InMemoryUiResponse siteSaveResp = await uiHost.SendAsync("POST", "/actions/site-save", siteFormStream, "application/x-www-form-urlencoded");
            Assert.Equal(200, siteSaveResp.StatusCode);
            string siteSaveHtml = await siteSaveResp.ReadBodyAsStringAsync();
            Assert.Contains("1 Configured", siteSaveHtml);

            await engine.ConfigMonitor.ReloadIfChangedAsync();
            Assert.Contains("Multi-Binding Live OK", await FetchWithHostAsync(port3, $"third.localhost:{port3}"));
            Assert.Contains("Multi-Binding Live OK", await FetchWithHostAsync(port2, $"localhost:{port2}"));
            Assert.Contains("Multi-Binding Live OK", await FetchWithHostAsync(port1, $"localhost:{port1}"));
        }
        finally
        {
            if (Directory.Exists(tempHome))
            {
                try { Directory.Delete(tempHome, recursive: true); } catch { }
            }
        }
    }

    private static string ReadBody(HttpContext ctx) =>
        Encoding.UTF8.GetString(((MemoryStream)ctx.Response.Body).ToArray());
}
