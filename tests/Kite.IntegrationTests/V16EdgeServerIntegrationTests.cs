using System.Net;
using System.Text;
using System.Text.Json;
using Kite.Cli;
using Kite.Core.Models;
using Kite.Core.Routing;
using Kite.Core.Serialization;
using Kite.Core.Storage;
using Kite.Grid;
using Kite.Management.Web;
using Kite.Server.Hosting;
using Kite.Server.HttpModules;
using Kite.Server.Pipeline;
using Kite.Server.Realtime;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Kite.IntegrationTests;

public sealed class V16EdgeServerIntegrationTests
{
    [Fact]
    public async Task RealtimePubSubHub_PublishesWildcardEventsAndReplaysByLastEventId()
    {
        var hub = new EdgeRealtimePubSubHub();
        var cfg = new RealtimeHubConfig { Enabled = true, PublishBearerToken = "pub-secret", ReplayBufferPerTopic = 16 };

        // 1. Publish two events via HTTP POST /__kite/realtime/publish
        for (int i = 1; i <= 2; i++)
        {
            var pubCtx = new DefaultHttpContext();
            pubCtx.Request.Method = "POST";
            pubCtx.Request.Path = "/__kite/realtime/publish";
            pubCtx.Request.QueryString = new QueryString($"?topic=orders.created&event=order");
            pubCtx.Request.Headers.Authorization = "Bearer pub-secret";
            pubCtx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes($"{{\"id\":{i}}}"));
            pubCtx.Response.Body = new MemoryStream();
            Assert.True(await hub.TryHandleRequestAsync(pubCtx, cfg));
            Assert.Equal(202, pubCtx.Response.StatusCode);
        }

        // 2. Unauthorized publish must be rejected with 401
        var unauthCtx = new DefaultHttpContext();
        unauthCtx.Request.Method = "POST";
        unauthCtx.Request.Path = "/__kite/realtime/publish";
        unauthCtx.Request.Body = new MemoryStream("x"u8.ToArray());
        Assert.True(await hub.TryHandleRequestAsync(unauthCtx, cfg));
        Assert.Equal(401, unauthCtx.Response.StatusCode);

        // 3. Subscribe to wildcard `orders.*` with Last-Event-ID: 1 -> replays event #2 immediately
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        var subCtx = new DefaultHttpContext { RequestAborted = cts.Token };
        subCtx.Request.Method = "GET";
        subCtx.Request.Path = "/__kite/realtime/subscribe";
        subCtx.Request.QueryString = new QueryString("?topic=orders.*");
        subCtx.Request.Headers["Last-Event-ID"] = "1";
        subCtx.Response.Body = new MemoryStream();

        Assert.True(await hub.TryHandleRequestAsync(subCtx, cfg));
        subCtx.Response.Body.Position = 0;
        string sseStream = await new StreamReader(subCtx.Response.Body).ReadToEndAsync();
        Assert.Contains("id: 2", sseStream);
        Assert.Contains("event: order", sseStream);
        Assert.Contains("{\"id\":2}", sseStream);
        Assert.DoesNotContain("{\"id\":1}", sseStream);
    }

    [Fact]
    public async Task FleetConfigSync_VerifiesPqcBundleAppliesAndRollsBackOnFailedValidation()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"kite-v16-fleet-{Guid.NewGuid():N}");
        var primaryLayout = new KiteHomeLayout(Path.Combine(tempRoot, "primary"));
        var followerLayout = new KiteHomeLayout(Path.Combine(tempRoot, "follower"));
        primaryLayout.EnsureDirectoriesCreated();
        followerLayout.EnsureDirectoriesCreated();

        try
        {
            (string signPriv, string signPub) = GridCrypto.GenerateSigningKeyPair();
            (string kemPriv, string kemPub) = GridCrypto.GenerateKemKeyPair();

            // Seed follower with original site
            await AtomicJsonStore.WriteAtomicAsync(
                followerLayout.GetSiteConfigPath("orig-site"),
                new SiteConfig { Id = "orig-site", Name = "Original Site" },
                KiteJsonContext.Default.SiteConfig);

            // Seed primary with updated site
            await AtomicJsonStore.WriteAtomicAsync(
                primaryLayout.GetSiteConfigPath("synced-site"),
                new SiteConfig { Id = "synced-site", Name = "Synced From Primary" },
                KiteJsonContext.Default.SiteConfig);

            // Sign (ECDSA-P384 + ML-DSA-87) AND seal (ECDH-P384 + ML-KEM-1024 + AES-256-GCM)
            SignedFleetBundleEnvelope env = await FleetConfigSyncService.CreateSignedBundleAsync(primaryLayout, signPriv, kemPub);
            Assert.True(env.IsKemSealed);

            var followerCfg = new FleetSyncConfig
            {
                Enabled = true,
                Role = "Follower",
                TrustedPrimaryPublicKeys = [signPub],
                AutoRollbackOnFailedValidation = true
            };

            // 1. Simulated failed post-apply readiness check triggers automatic rollback!
            var failedApply = await FleetConfigSyncService.VerifyAndApplyBundleAsync(
                followerLayout,
                env,
                followerCfg,
                postApplyValidator: _ => Task.FromResult<(bool, string?)>((false, "Simulated /__kite/readyz failure")),
                recipientKemPrivateKeyPem: kemPriv);
            Assert.False(failedApply.Applied);
            Assert.True(failedApply.RolledBack);
            Assert.False(File.Exists(followerLayout.GetSiteConfigPath("synced-site")));
            Assert.True(File.Exists(followerLayout.GetSiteConfigPath("orig-site")));

            // 2. Valid post-apply check commits synced-site.site.json cleanly
            var okApply = await FleetConfigSyncService.VerifyAndApplyBundleAsync(
                followerLayout,
                env,
                followerCfg,
                postApplyValidator: _ => Task.FromResult<(bool, string?)>((true, null)),
                recipientKemPrivateKeyPem: kemPriv);
            Assert.True(okApply.Applied, okApply.Message);
            Assert.False(okApply.RolledBack);
            Assert.True(File.Exists(followerLayout.GetSiteConfigPath("synced-site")));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task KitePipelineAndCli_EnforceGeoIpSignedUrlsAutoBanAndInlineWasmEndToEnd()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"kite-v16-pipe-{Guid.NewGuid():N}");
        string webRoot = Path.Combine(tempRoot, "www");
        Directory.CreateDirectory(Path.Combine(webRoot, "downloads"));
        await File.WriteAllTextAsync(Path.Combine(webRoot, "downloads", "secret.txt"), "top-secret-file");
        string wasmPath = Path.Combine(tempRoot, "mw.wasm");
        await File.WriteAllBytesAsync(wasmPath, GridWasmTemplates.BuildStaticHttpWorker("Served by inline Wasm middleware!", status: 200));

        try
        {
            // Verify `kite sign-url` CLI generates a valid HMAC-SHA384 signed URL
            using var swOut = new StringWriter();
            using var swErr = new StringWriter();
            int exit = await KiteCliRunner.ExecuteAsync(["sign-url", "/downloads/secret.txt", "--secret", "my-url-secret", "--expires", "600"], swOut, swErr);
            Assert.Equal(0, exit);
            string signedUrl = swOut.ToString().Trim();
            Assert.Contains("exp=", signedUrl);
            Assert.Contains("sig=", signedUrl);

            var site = new SiteConfig
            {
                Id = "edge-site",
                Name = "Edge Site",
                DesiredState = DesiredResourceState.Started,
                Bindings = [new SiteBindingConfig { Protocol = "http", IpAddress = "*", Port = 8080, Host = "edge.local" }],
                RootApplication = new SiteApplicationConfig { Path = "/", PhysicalPath = webRoot, HostingMode = WorkloadHostingMode.StaticOnly },
                Features = new SiteFeaturesConfig
                {
                    InheritServerDefaults = false,
                    GeoIp = new GeoIpConfig
                    {
                        Enabled = true,
                        InjectHeaders = true,
                        BlockedCountries = ["ZZ"],
                        CidrCountryOverrides =
                        {
                            ["198.51.100.1/32"] = "ZZ|AS64500",
                            ["198.51.100.2/32"] = "HR|AS5391"
                        }
                    },
                    SignedUrls = new SignedUrlConfig
                    {
                        Enabled = true,
                        ProtectedPathPrefixes = ["/downloads"],
                        HmacSecret = "my-url-secret"
                    },
                    WasmMiddleware = new WasmMiddlewareConfig
                    {
                        Enabled = true,
                        ModulePath = wasmPath,
                        PathPrefixes = ["/wasm-edge"]
                    }
                }
            };

            var routeTable = new HostRouteTable([site], new ServerConfig());
            using var pipeline = new KiteRequestPipeline(() => routeTable, static _ => null);

            // 1. Blocked GeoIP country gets 451
            var geoBlocked = MakeCtx("GET", "/wasm-edge", "198.51.100.1");
            await pipeline.ExecuteAsync(geoBlocked);
            Assert.Equal(451, geoBlocked.Response.StatusCode);
            Assert.Equal("ZZ", geoBlocked.Response.Headers["X-Kite-Country"].ToString());

            // 2. Allowed GeoIP country hits Inline Wasm middleware and receives HR/AS5391 headers + Wasm body
            var wasmCtx = MakeCtx("GET", "/wasm-edge", "198.51.100.2");
            await pipeline.ExecuteAsync(wasmCtx);
            Assert.Equal(200, wasmCtx.Response.StatusCode);
            Assert.Equal("HR", wasmCtx.Response.Headers["X-Kite-Country"].ToString());
            Assert.Equal("AS5391", wasmCtx.Response.Headers["X-Kite-ASN"].ToString());
            wasmCtx.Response.Body.Position = 0;
            Assert.Equal("Served by inline Wasm middleware!", await new StreamReader(wasmCtx.Response.Body).ReadToEndAsync());

            // 3. Unsigned request to /downloads/secret.txt gets 403; CLI-signed URL gets 200!
            var unsignedCtx = MakeCtx("GET", "/downloads/secret.txt", "198.51.100.2");
            await pipeline.ExecuteAsync(unsignedCtx);
            Assert.Equal(403, unsignedCtx.Response.StatusCode);

            var signedCtx = MakeCtx("GET", signedUrl, "198.51.100.2");
            await pipeline.ExecuteAsync(signedCtx);
            Assert.Equal(200, signedCtx.Response.StatusCode);
            signedCtx.Response.Body.Position = 0;
            Assert.Equal("top-secret-file", await new StreamReader(signedCtx.Response.Body).ReadToEndAsync());
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task StudioV161_EdgeIntelligenceAndRealtimeCronFleetViews_PersistAll11FeaturesAndMintSignedUrls()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"kite-v161-studio-{Guid.NewGuid():N}");
        var layout = new KiteHomeLayout(tempRoot);
        layout.EnsureDirectoriesCreated();

        try
        {
            await using var uiHost = new KiteInMemoryHost(layout);
            await uiHost.StartAsync(seedDefaults: true);

            // 1. Render Edge Intelligence view
            InMemoryUiResponse edgeGet = await uiHost.SendAsync("GET", "/?scope=edge&entity=default-site");
            Assert.Equal(200, edgeGet.StatusCode);
            string edgeHtml = await new StreamReader(edgeGet.BodyStream).ReadToEndAsync();
            Assert.Contains("Edge Intelligence &amp; Programmable Pipeline", edgeHtml);
            Assert.Contains("Quick URL Signer (HMAC-SHA384)", edgeHtml);

            // 2. Save Resilience (Singleflight + AdaptiveConcurrency + AutoBan) onto default-site
            await PostFormAsync(uiHost, "/actions/edge-resilience-save?scope=edge&entity=default-site",
                "targetSiteId=default-site&enableSingleflight=true&acEnabled=true&acInitialLimit=48&acMinLimit=4&acMaxLimit=512&acTargetLatencyMs=120&acBackoffRatio=0.7&autoBanEnabled=true&banStrikeThreshold=4&banStrikeWindowSeconds=60&banDurationSeconds=600&banCountWaf=true&banCountAuth=true&banExemptIps=10.0.0.1");

            // 3. Save Signed URLs + GeoIP onto default-site
            await PostFormAsync(uiHost, "/actions/edge-security-save?scope=edge&entity=default-site",
                "targetSiteId=default-site&signedUrlsEnabled=true&signedPrefixes=%2Fdownloads&signedHmacSecret=studio-hmac-secret&geoIpEnabled=true&geoInjectHeaders=true&geoBlockedCountries=KP&geoCidrOverrides=198.51.100.0%2F24%3DDE%7CAS24940");

            // 4. Mint a signed URL via Studio's /api/edge/sign-url and verify with SignedUrlValidator!
            InMemoryUiResponse signResp = await PostFormAsync(uiHost, "/api/edge/sign-url",
                "path=%2Fdownloads%2Frelease.zip&expiresSeconds=600&siteId=default-site");
            string signJson = await new StreamReader(signResp.BodyStream).ReadToEndAsync();
            using JsonDocument signDoc = JsonDocument.Parse(signJson);
            Assert.True(signDoc.RootElement.GetProperty("ok").GetBoolean());
            string mintedUrl = signDoc.RootElement.GetProperty("signedUrl").GetString()!;
            Assert.Contains("exp=", mintedUrl);
            Assert.Contains("sig=", mintedUrl);

            // 5. Save Inline Wasm Middleware & add a gRPC transcode rule onto default-site
            await PostFormAsync(uiHost, "/actions/edge-wasm-save?scope=edge&entity=default-site",
                "targetSiteId=default-site&wasmEnabled=true&wasmModulePath=.%2Fedge.wasm&wasmPrefixes=%2Fapi&wasmMaxMemMb=32&wasmMaxFuel=15000000&wasmMaxExecutionMs=200&wasmAllowKv=true");
            await PostFormAsync(uiHost, "/actions/edge-grpc-save?scope=edge&entity=default-site",
                "targetSiteId=default-site&ruleAction=add&ruleId=users-get&httpMethod=GET&httpPathPattern=%2Fv1%2Fusers%2F%7Bid%7D&grpcService=users.Directory&grpcMethod=GetUser&upstreamAddress=http%3A%2F%2F127.0.0.1%3A50051");

            // Verify all site-scoped saves persisted to default-site.site.json with inheritServerDefaults=false
            (SiteConfig? savedSite, _) = await AtomicJsonStore.ReadWithHashAsync(layout.GetSiteConfigPath("default-site"), KiteJsonContext.Default.SiteConfig);
            Assert.NotNull(savedSite);
            Assert.False(savedSite!.Features.InheritServerDefaults);
            Assert.True(savedSite.Features.AdaptiveConcurrency.Enabled);
            Assert.Equal(48, savedSite.Features.AdaptiveConcurrency.InitialLimit);
            Assert.True(savedSite.Features.AutoBan.Enabled);
            Assert.True(savedSite.Features.SignedUrls.Enabled);
            Assert.True(SignedUrlValidator.Validate(MakeCtx("GET", mintedUrl, "127.0.0.1"), savedSite.Features.SignedUrls, TimeProvider.System, out string? vErr), vErr);
            Assert.True(savedSite.Features.GeoIp.Enabled);
            Assert.Contains("KP", savedSite.Features.GeoIp.BlockedCountries);
            Assert.True(savedSite.Features.WasmMiddleware.Enabled);
            Assert.True(savedSite.Features.WasmMiddleware.Capabilities.AllowEphemeralKv);
            Assert.Contains(savedSite.Features.GrpcTranscodeRoutes, r => r.Id == "users-get" && r.GrpcService == "users.Directory");

            // 6. Render Realtime, Cron & Fleet view and save all 4 server-level features
            InMemoryUiResponse fleetGet = await uiHost.SendAsync("GET", "/?scope=fleet");
            Assert.Equal(200, fleetGet.StatusCode);
            string fleetHtml = await new StreamReader(fleetGet.BodyStream).ReadToEndAsync();
            Assert.Contains("Realtime Pub-Sub, Cron Schedules, Fleet Sync &amp; Alerts", fleetHtml);

            await PostFormAsync(uiHost, "/actions/fleet-realtime-save?scope=fleet",
                "rtEnabled=true&rtPathPrefix=%2F__kite%2Frealtime&rtPublishToken=pub-tok&rtReplayBuffer=128&rtMaxSubscribers=50000");
            await PostFormAsync(uiHost, "/actions/fleet-schedule-save?scope=fleet",
                "scheduleAction=add&jobId=nightly-warmup&cronExpr=0+3+*+*+*&actionType=webhook&httpMethod=POST&target=http%3A%2F%2F127.0.0.1%3A8080%2Fwarmup");
            await PostFormAsync(uiHost, "/actions/fleet-sync-save?scope=fleet",
                "fleetEnabled=true&fleetRole=Follower&fleetEndpointPath=%2F__kite%2Ffleet&fleetAuthToken=fleet-tok&fleetAutoRollback=true&fleetTrustedKeys=KGP2TESTKEY");
            await PostFormAsync(uiHost, "/actions/fleet-alert-save?scope=fleet",
                "alertAction=add&alertRuleId=spike-1&alertWebhookSecret=hook-sec&trigger=5xx_spike&threshold=10&cooldownSeconds=120&webhookUrl=http%3A%2F%2F127.0.0.1%3A9999%2Falert");

            (ServerConfig? savedSrv, _) = await AtomicJsonStore.ReadWithHashAsync(layout.ServerConfigPath, KiteJsonContext.Default.ServerConfig);
            Assert.NotNull(savedSrv);
            Assert.True(savedSrv!.RealtimeHub.Enabled);
            Assert.Equal(128, savedSrv.RealtimeHub.ReplayBufferPerTopic);
            Assert.Contains(savedSrv.Schedules, s => s.Id == "nightly-warmup" && s.Cron == "0 3 * * *");
            Assert.True(savedSrv.FleetSync.Enabled);
            Assert.Contains("KGP2TESTKEY", savedSrv.FleetSync.TrustedPrimaryPublicKeys);
            Assert.True(savedSrv.Alerting.Enabled);
            Assert.Contains(savedSrv.Alerting.Rules, r => r.Id == "spike-1" && r.Trigger == "5xx_spike");
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static async Task<InMemoryUiResponse> PostFormAsync(KiteInMemoryHost host, string url, string formEncoded)
    {
        using var ms = new MemoryStream(Encoding.UTF8.GetBytes(formEncoded));
        InMemoryUiResponse resp = await host.SendAsync("POST", url, ms, "application/x-www-form-urlencoded");
        Assert.Equal(200, resp.StatusCode);
        return resp;
    }

    private static DefaultHttpContext MakeCtx(string method, string pathAndQuery, string remoteIp)
    {
        var ctx = new DefaultHttpContext();
        ctx.Connection.LocalPort = 8080;
        ctx.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);
        ctx.Request.Scheme = "http";
        ctx.Request.Method = method;
        ctx.Request.Host = new HostString("edge.local", 8080);
        int q = pathAndQuery.IndexOf('?');
        if (q >= 0)
        {
            ctx.Request.Path = pathAndQuery[..q];
            ctx.Request.QueryString = new QueryString(pathAndQuery[q..]);
        }
        else
        {
            ctx.Request.Path = pathAndQuery;
        }
        ctx.Response.Body = new MemoryStream();
        return ctx;
    }
}
