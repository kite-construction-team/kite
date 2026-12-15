using System.Net;
using System.Security.Cryptography;
using System.Text;
using Kite.Core.Models;
using Kite.Grid;
using Kite.Server.Hosting;
using Kite.Server.HttpModules;
using Kite.Server.Observability;
using Kite.Server.Pipeline;
using Kite.Server.Plugins;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Kite.UnitTests;

public sealed class V16EdgeServerUnitTests
{
    [Fact]
    public async Task RequestCoalescer_CoalescesConcurrentCacheMissesIntoSingleExecution()
    {
        var coalescer = new RequestCoalescer();
        int executions = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<(CoalescedHttpResponse Response, bool WasCoalesced)>[] tasks = Enumerable.Range(0, 20)
            .Select(_ => coalescer.ExecuteAsync("GET:example.local:/hot", async ct =>
            {
                Interlocked.Increment(ref executions);
                await gate.Task.WaitAsync(ct);
                return new CoalescedHttpResponse(200, "text/plain", Encoding.UTF8.GetBytes("shared-body"), []);
            }))
            .ToArray();

        await Task.Delay(30);
        gate.SetResult();
        var results = await Task.WhenAll(tasks);

        Assert.Equal(1, executions);
        Assert.Equal(1, coalescer.TotalLeaderExecutions);
        Assert.Equal(19, coalescer.TotalCoalescedHits);
        Assert.All(results, r => Assert.Equal("shared-body", Encoding.UTF8.GetString(r.Response.Body)));
    }

    [Fact]
    public void AdaptiveConcurrencyLimiter_GrowsOnHealthyLatencyBacksOffOnCongestionAndShedsOverload()
    {
        var limiter = new AdaptiveConcurrencyLimiter();
        var cfg = new AdaptiveConcurrencyConfig
        {
            Enabled = true,
            InitialLimit = 2,
            MinLimit = 1,
            MaxLimit = 10,
            TargetLatencyMs = 50.0,
            BackoffRatio = 0.5
        };

        // Acquire 2 leases -> 3rd must shed immediately
        Assert.True(limiter.TryAcquire("site-a", cfg, out var l1, out _));
        Assert.True(limiter.TryAcquire("site-a", cfg, out var l2, out _));
        Assert.False(limiter.TryAcquire("site-a", cfg, out _, out int lim));
        Assert.Equal(2, lim);

        // Complete fast (10 ms < 50 ms target) -> limit grows additively
        l1.Complete(backendError: false, explicitLatencyMs: 10.0);
        l2.Complete(backendError: false, explicitLatencyMs: 10.0);
        var snapUp = limiter.GetSnapshot("site-a");
        Assert.Equal(4, snapUp.CurrentLimit);
        Assert.Equal(1, snapUp.TotalShed);

        // High latency (200 ms > 50 ms target) -> multiplicative backoff
        Assert.True(limiter.TryAcquire("site-a", cfg, out var l3, out _));
        l3.Complete(backendError: false, explicitLatencyMs: 200.0);
        var snapDown = limiter.GetSnapshot("site-a");
        Assert.Equal(2, snapDown.CurrentLimit);
    }

    [Fact]
    public async Task EdgeAutoBanEngine_BansAfterThresholdAndRespectsExemptIps()
    {
        var engine = new EdgeAutoBanEngine();
        var cfg = new AutoBanConfig
        {
            Enabled = true,
            StrikeThreshold = 3,
            StrikeWindowSeconds = 60,
            BanDurationSeconds = 120,
            ExemptIps = ["10.0.0.1"]
        };

        Assert.False(await engine.RecordStrikeAsync("203.0.113.5", "waf", cfg));
        Assert.False(await engine.RecordStrikeAsync("203.0.113.5", "waf", cfg));
        Assert.True(await engine.RecordStrikeAsync("203.0.113.5", "waf", cfg));

        (bool banned, int retryAfter) = await engine.CheckBanAsync("203.0.113.5", cfg);
        Assert.True(banned);
        Assert.True(retryAfter > 0);

        // Exempt IP must never be banned
        for (int i = 0; i < 5; i++)
        {
            Assert.False(await engine.RecordStrikeAsync("10.0.0.1", "waf", cfg));
        }
        (bool exemptBanned, _) = await engine.CheckBanAsync("10.0.0.1", cfg);
        Assert.False(exemptBanned);
    }

    [Fact]
    public void SignedUrlValidator_ValidatesHmacSha384AndEcdsaP384AndRejectsExpiredOrTampered()
    {
        DateTimeOffset future = DateTimeOffset.UtcNow.AddMinutes(5);
        DateTimeOffset past = DateTimeOffset.UtcNow.AddMinutes(-5);

        // 1. HMAC-SHA384
        var hmacCfg = new SignedUrlConfig
        {
            Enabled = true,
            ProtectedPathPrefixes = ["/downloads"],
            HmacSecret = "super-secret-hmac-key"
        };

        string validUrl = SignedUrlValidator.SignPathHmacSha384("/downloads/kit.zip", future, hmacCfg.HmacSecret);
        var okCtx = BuildContextFromUrl(validUrl);
        Assert.True(SignedUrlValidator.Validate(okCtx, hmacCfg, TimeProvider.System, out string? err), err);

        // Expired URL rejected
        string expiredUrl = SignedUrlValidator.SignPathHmacSha384("/downloads/kit.zip", past, hmacCfg.HmacSecret);
        Assert.False(SignedUrlValidator.Validate(BuildContextFromUrl(expiredUrl), hmacCfg, TimeProvider.System, out _));

        // Tampered path rejected
        string tamperedUrl = validUrl.Replace("kit.zip", "other.zip");
        Assert.False(SignedUrlValidator.Validate(BuildContextFromUrl(tamperedUrl), hmacCfg, TimeProvider.System, out _));

        // 2. ECDSA-P384
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        var p384Cfg = new SignedUrlConfig
        {
            Enabled = true,
            ProtectedPathPrefixes = ["/private"],
            EcdsaP384PublicKeyPem = ecdsa.ExportSubjectPublicKeyInfoPem()
        };
        string p384Url = SignedUrlValidator.SignPathEcdsaP384("/private/doc.pdf", future, ecdsa.ExportPkcs8PrivateKeyPem());
        Assert.True(SignedUrlValidator.Validate(BuildContextFromUrl(p384Url), p384Cfg, TimeProvider.System, out string? p384Err), p384Err);
    }

    [Fact]
    public void GeoIpDatabaseReader_ParsesBinaryMmdbAndEnforcesCountryPolicy()
    {
        byte[] mmdb = GeoIpDatabaseReader.BuildMinimalTestMmdb("DE", 24940);
        var reader = new GeoIpDatabaseReader(mmdb);
        GeoIpLookupResult res = reader.Find(IPAddress.Parse("198.51.100.42"));
        Assert.Equal("DE", res.CountryCode);
        Assert.Equal("AS24940", res.Asn);

        var cfg = new GeoIpConfig
        {
            Enabled = true,
            BlockedCountries = ["KP"],
            CidrCountryOverrides = { ["198.51.100.0/24"] = "KP|AS131279" }
        };
        GeoIpLookupResult blockedRes = GeoIpDatabaseReader.Lookup(IPAddress.Parse("198.51.100.7"), cfg);
        Assert.Equal("KP", blockedRes.CountryCode);
        Assert.False(GeoIpDatabaseReader.IsAllowedByPolicy(blockedRes, cfg, out _));
        Assert.True(GeoIpDatabaseReader.IsAllowedByPolicy(res, cfg, out _));
    }

    [Fact]
    public void EdgeCronScheduler_MatchesStandardFiveFieldExpressions()
    {
        var dt = new DateTimeOffset(2026, 12, 15, 14, 30, 0, TimeSpan.Zero); // Tuesday (dow=2)
        Assert.True(EdgeCronScheduler.CronMatches("*/5 * * * *", dt));
        Assert.True(EdgeCronScheduler.CronMatches("30 14 15 12 2", dt));
        Assert.True(EdgeCronScheduler.CronMatches("0,30 10-16 * * 1-5", dt));
        Assert.False(EdgeCronScheduler.CronMatches("15 14 * * *", dt));
        Assert.False(EdgeCronScheduler.CronMatches("*/7 * * * *", dt));
    }

    [Fact]
    public void GrpcJsonTranscoder_FramesMessagesMergesPathParamsAndMapsStatuses()
    {
        var rules = new List<GrpcTranscodeRuleConfig>
        {
            new() { HttpMethod = "GET", HttpPathPattern = "/v1/users/{userId}/orders/{orderId}", GrpcService = "shop.Orders", GrpcMethod = "GetOrder" }
        };
        Assert.True(GrpcJsonTranscoder.TryMatchRule(rules, "GET", "/v1/users/u-42/orders/o-9", out var matched, out var p));
        Assert.Equal("shop.Orders", matched!.GrpcService);
        Assert.Equal("u-42", p["userId"]);
        Assert.Equal("o-9", p["orderId"]);

        byte[] merged = GrpcJsonTranscoder.MergePathParamsIntoJson("""{"expand":true}"""u8.ToArray(), p);
        string mergedStr = Encoding.UTF8.GetString(merged);
        Assert.Contains("\"userId\":\"u-42\"", mergedStr);
        Assert.Contains("\"expand\":true", mergedStr);

        byte[] framed = GrpcJsonTranscoder.EncodeGrpcFrame(merged);
        Assert.True(GrpcJsonTranscoder.TryDecodeGrpcFrame(framed, out byte[] decoded));
        Assert.Equal(merged, decoded);

        Assert.Equal(200, GrpcJsonTranscoder.MapGrpcStatusToHttpStatus(0));
        Assert.Equal(404, GrpcJsonTranscoder.MapGrpcStatusToHttpStatus(5));
        Assert.Equal(401, GrpcJsonTranscoder.MapGrpcStatusToHttpStatus(16));
        Assert.Equal(503, GrpcJsonTranscoder.MapGrpcStatusToHttpStatus(14));
    }

    [Fact]
    public async Task InlineWasmMiddlewareHost_ShortCircuitsAndContinuesWithHeaderMutations()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"kite-wasm-mw-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string shortWasmPath = Path.Combine(tempDir, "short.wasm");
            await File.WriteAllBytesAsync(shortWasmPath, GridWasmTemplates.BuildStaticHttpWorker("Intercepted by Inline Wasm!", status: 202));

            using var host = new InlineWasmMiddlewareHost();
            var ctx = new DefaultHttpContext();
            ctx.Request.Method = "GET";
            ctx.Request.Path = "/edge";
            ctx.Response.Body = new MemoryStream();

            bool handled = await host.TryExecuteAsync(ctx, new WasmMiddlewareConfig
            {
                Enabled = true,
                ModulePath = shortWasmPath,
                PathPrefixes = ["/edge"]
            });
            Assert.True(handled);
            Assert.Equal(202, ctx.Response.StatusCode);
            ctx.Response.Body.Position = 0;
            string body = await new StreamReader(ctx.Response.Body).ReadToEndAsync();
            Assert.Equal("Intercepted by Inline Wasm!", body);
            Assert.True(ctx.Response.Headers.ContainsKey("X-Kite-Wasm-Fuel"));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task EdgeAlertWebhookService_FiresSignedWebhookAndRespectsCooldown()
    {
        var receivedRequests = new List<(string Body, string? Sig)>();
        using var mockClient = new HttpClient(new CaptureHandler(async req =>
        {
            string body = await req.Content!.ReadAsStringAsync();
            string? sig = req.Headers.TryGetValues("X-Kite-Alert-Signature", out var vals) ? vals.FirstOrDefault() : null;
            receivedRequests.Add((body, sig));
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));

        using var svc = new EdgeAlertWebhookService(httpClient: mockClient);
        var cfg = new AlertingConfig
        {
            Enabled = true,
            WebhookSecret = "alert-secret-key",
            Rules = [new AlertRuleConfig { Id = "r1", Trigger = "5xx_spike", Threshold = 3, CooldownSeconds = 300, WebhookUrl = "http://alerts.local/hook" }]
        };

        var bucket = new TelemetrySampleBucket { Status5xxCount = 7 };
        int fired1 = await svc.EvaluateAndNotifyAsync(cfg, "Kite-Prod", bucket, [], [], []);
        int fired2 = await svc.EvaluateAndNotifyAsync(cfg, "Kite-Prod", bucket, [], [], []); // suppressed by cooldown

        Assert.Equal(1, fired1);
        Assert.Equal(0, fired2);
        Assert.Single(receivedRequests);
        Assert.Contains("5xx spike", receivedRequests[0].Body);
        Assert.Equal(EdgeAlertWebhookService.ComputeHmacSha384Signature(receivedRequests[0].Body, "alert-secret-key"), receivedRequests[0].Sig);
    }

    private static DefaultHttpContext BuildContextFromUrl(string pathAndQuery)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "GET";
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
        return ctx;
    }

    private sealed class CaptureHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request);
    }
}
