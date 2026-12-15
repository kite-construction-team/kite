using System.Security.Cryptography;
using System.Text;
using Kite.Core.Models;
using Kite.Core.Routing;
using Kite.Server.HttpModules;
using Kite.Server.Observability;
using Kite.Server.Pipeline;
using Kite.Server.Pools;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Kite.UnitTests;

public sealed class EdgeV15FeatureTests
{
    [Fact]
    public void EdgeAuthentication_JwksEs384_ValidatesSignatureAndRejectsTamperedToken()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        ECParameters pub = ecdsa.ExportParameters(includePrivateParameters: false);
        string x = EdgeAuthenticationModule.EncodeBase64Url(pub.Q.X!);
        string y = EdgeAuthenticationModule.EncodeBase64Url(pub.Q.Y!);

        string jwksJson = $$"""{"keys":[{"kty":"EC","crv":"P-384","kid":"key-p384-1","x":"{{x}}","y":"{{y}}"}]}""";

        string header = EdgeAuthenticationModule.EncodeBase64Url(Encoding.UTF8.GetBytes("""{"alg":"ES384","typ":"JWT","kid":"key-p384-1"}"""));
        long exp = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds();
        string payload = EdgeAuthenticationModule.EncodeBase64Url(Encoding.UTF8.GetBytes($$"""{"sub":"alice@kite.dev","iss":"https://idp.kite.dev","aud":"kite-api","exp":{{exp}}}"""));
        byte[] signingInput = Encoding.ASCII.GetBytes($"{header}.{payload}");
        byte[] sig = ecdsa.SignData(signingInput, HashAlgorithmName.SHA384, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        string jwt = $"{header}.{payload}.{EdgeAuthenticationModule.EncodeBase64Url(sig)}";

        var feat = new SiteFeaturesConfig
        {
            InheritServerDefaults = false,
            Authentication = new AuthenticationConfig
            {
                AnonymousEnabled = false,
                JwtEnabled = true,
                JwtSigningAlgorithm = "ES384",
                JwtIssuer = "https://idp.kite.dev",
                JwtAudience = "kite-api",
                JwtJwksJson = jwksJson
            }
        };
        CompiledSiteFeatures compiled = CompiledSiteFeatures.Compile(new SiteConfig { Features = feat }, new ServerConfig());

        var ctx = new DefaultHttpContext();
        ctx.Request.Headers.Authorization = $"Bearer {jwt}";
        bool ok = EdgeAuthenticationModule.Authenticate(ctx, compiled, TimeProvider.System, out string? principal, out _, out string? err);
        Assert.True(ok, err);
        Assert.Equal("alice@kite.dev", principal);

        // Tampered payload must fail JWKS verification
        string badJwt = $"{header}.{payload}A.{EdgeAuthenticationModule.EncodeBase64Url(sig)}";
        var badCtx = new DefaultHttpContext();
        badCtx.Request.Headers.Authorization = $"Bearer {badJwt}";
        bool badOk = EdgeAuthenticationModule.Authenticate(badCtx, compiled, TimeProvider.System, out _, out _, out _);
        Assert.False(badOk);
    }

    [Fact]
    public void EdgeAuthentication_ApiKeyTiers_EnforcePerKeyQuotaAndEmitHeaders()
    {
        EdgeAuthenticationModule.ResetRateLimitStateForTests();
        var feat = new SiteFeaturesConfig
        {
            InheritServerDefaults = false,
            Authentication = new AuthenticationConfig
            {
                AnonymousEnabled = false,
                ApiKeyEnabled = true,
                ApiKeyTiers =
                {
                    ["tier-key-free"] = new ApiKeyTierConfig { TierName = "free", PrincipalName = "free-client", PermitLimit = 2, WindowSeconds = 60 }
                }
            }
        };
        CompiledSiteFeatures compiled = CompiledSiteFeatures.Compile(new SiteConfig { Features = feat }, new ServerConfig());

        for (int i = 0; i < 2; i++)
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Headers["X-API-Key"] = "tier-key-free";
            bool ok = EdgeAuthenticationModule.Authenticate(ctx, compiled, TimeProvider.System, out string? principal, out _, out string? err);
            Assert.True(ok, err);
            Assert.Equal("free-client", principal);
            Assert.Equal("free", ctx.Response.Headers["X-Kite-Auth-Tier"].ToString());
        }

        // 3rd request inside 60s window must trip tier quota (429 marker)
        var overCtx = new DefaultHttpContext();
        overCtx.Request.Headers["X-API-Key"] = "tier-key-free";
        bool thirdOk = EdgeAuthenticationModule.Authenticate(overCtx, compiled, TimeProvider.System, out _, out _, out string? detail);
        Assert.False(thirdOk);
        Assert.True(overCtx.Items.ContainsKey(EdgeAuthenticationModule.RateLimitedItemKey));
        Assert.Contains("rate limit exceeded", detail!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UpstreamClusterManager_StickyAffinityCookie_PinsHealthyDestination()
    {
        using var mgr = new UpstreamClusterManager();
        mgr.ReconcileClusters([
            new UpstreamClusterConfig
            {
                Id = "api",
                LoadBalancingPolicy = LoadBalancingPolicy.RoundRobin,
                StickyHeaderOrCookie = "cookie:KITE_AFFINITY",
                Destinations =
                [
                    new UpstreamDestinationConfig { Id = "d1", Address = "http://127.0.0.1:19001" },
                    new UpstreamDestinationConfig { Id = "d2", Address = "http://127.0.0.1:19002" }
                ]
            }
        ]);

        var ctx = new DefaultHttpContext();
        ctx.Request.Headers.Cookie = "KITE_AFFINITY=d2";
        for (int i = 0; i < 5; i++)
        {
            string? resolved = mgr.ResolveAddressForContext("api", ctx);
            Assert.Equal("http://127.0.0.1:19002", resolved);
        }
    }

    [Fact]
    public void KiteMetricsAndTracing_ExportsHttp3AndProtocolCountersInPrometheusFormat()
    {
        var srv = new ServerConfig
        {
            Transport = new HttpTransportConfig { EnableHttp3 = true, EnableQuicZeroRtt = true }
        };
        var routeTable = new HostRouteTable([], srv);
        using var pipeline = new KiteRequestPipeline(() => routeTable, static _ => null);

        string metrics = KiteMetricsAndTracing.FormatPrometheusMetrics(pipeline, routeTable, upstreamManager: null);
        Assert.Contains("kite_requests_by_protocol_total{protocol=\"HTTP/1.1\"}", metrics);
        Assert.Contains("kite_requests_by_protocol_total{protocol=\"HTTP/2\"}", metrics);
        Assert.Contains("kite_requests_by_protocol_total{protocol=\"HTTP/3\"}", metrics);
        Assert.Contains("kite_http3_enabled 1", metrics);
        Assert.Contains("kite_quic_0rtt_enabled 1", metrics);
    }
}
