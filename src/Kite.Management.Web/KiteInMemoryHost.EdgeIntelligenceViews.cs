using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kite.Core.Models;
using Kite.Core.Routing;
using Kite.Management.Core;

namespace Kite.Management.Web;

public sealed partial class KiteInMemoryHost
{
    private async ValueTask<InMemoryUiResponse> HandleEdgeSignUrlApiAsync(Stream? requestBody, CancellationToken ct)
    {
        var form = await ParseFormAsync(requestBody, ct).ConfigureAwait(false);
        string path = (form.GetValueOrDefault("path", "/downloads/file.zip") ?? "/downloads/file.zip").Trim();
        string secret = (form.GetValueOrDefault("secret", "") ?? "").Trim();
        string method = (form.GetValueOrDefault("method", "GET") ?? "GET").Trim().ToUpperInvariant();
        string clientIp = (form.GetValueOrDefault("clientIp", "") ?? "").Trim();
        int ttlSec = int.TryParse(form.GetValueOrDefault("expiresSeconds"), out int t) ? Math.Clamp(t, 1, 31_536_000) : 3600;

        if (string.IsNullOrWhiteSpace(secret))
        {
            ManagementWorkspaceSnapshot snap = await _managementService.GetWorkspaceSnapshotAsync(ct).ConfigureAwait(false);
            string? targetSiteId = form.GetValueOrDefault("siteId");
            SiteConfig? site = !string.IsNullOrWhiteSpace(targetSiteId)
                ? snap.Sites.FirstOrDefault(s => string.Equals(s.Config.Id, targetSiteId, StringComparison.OrdinalIgnoreCase))?.Config
                : null;
            SiteFeaturesConfig eff = site is not null
                ? CompiledSiteFeatures.ResolveEffectiveConfig(site.Features, snap.ServerConfig.Features, out _)
                : snap.ServerConfig.Features;
            secret = eff.SignedUrls.HmacSecret ?? "";
        }

        if (string.IsNullOrWhiteSpace(secret))
        {
            return BuildJsonResponse(400, """{"ok":false,"error":"Provide an HMAC secret or configure signedUrls.hmacSecret first."}""");
        }

        if (!path.StartsWith('/')) path = "/" + path;
        long expUnix = DateTimeOffset.UtcNow.AddSeconds(ttlSec).ToUnixTimeSeconds();
        string rawPath = path.Contains('?') ? path[..path.IndexOf('?')] : path;
        byte[] canonical = Encoding.UTF8.GetBytes($"{method}|{rawPath}|{expUnix}|{clientIp}");
        byte[] mac = HMACSHA384.HashData(Encoding.UTF8.GetBytes(secret), canonical);
        string sig = Convert.ToBase64String(mac).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        string sep = path.Contains('?') ? "&" : "?";
        string signedUrl = $"{path}{sep}exp={expUnix}&sig={sig}";

        string json = $$"""{"ok":true,"signedUrl":{{JsonSerializer.Serialize(signedUrl)}},"expiresUnix":{{expUnix}}}""";
        return BuildJsonResponse(200, json);
    }

    private async ValueTask<(string Scope, string? Entity, string? Tab, string Flash)> HandleEdgeIntelligencePostAsync(
        string path,
        Dictionary<string, string> form,
        CancellationToken ct)
    {
        string? targetSiteId = string.IsNullOrWhiteSpace(form.GetValueOrDefault("targetSiteId"))
            ? null
            : form["targetSiteId"].Trim();

        async ValueTask MutateTargetFeaturesAsync(Action<SiteFeaturesConfig> mutate)
        {
            if (targetSiteId is null)
            {
                await _managementService.MutateServerConfigAsync(srv => mutate(srv.Features), ct).ConfigureAwait(false);
            }
            else
            {
                ManagementWorkspaceSnapshot snap = await _managementService.GetWorkspaceSnapshotAsync(ct).ConfigureAwait(false);
                SiteConfig? site = snap.Sites
                    .FirstOrDefault(s => string.Equals(s.Config.Id, targetSiteId, StringComparison.OrdinalIgnoreCase))
                    ?.Config;
                if (site is not null)
                {
                    if (site.Features.InheritServerDefaults)
                    {
                        site.Features = CompiledSiteFeatures.ResolveEffectiveConfig(site.Features, snap.ServerConfig.Features, out _);
                    }
                    site.Features.InheritServerDefaults = false;
                    mutate(site.Features);
                    await _managementService.SaveSiteConfigAsync(site, ct).ConfigureAwait(false);
                }
            }
        }

        string scopeLabel = targetSiteId is null ? "Server Defaults" : $"Site '{targetSiteId}'";

        switch (path)
        {
            case "/actions/edge-resilience-save":
            {
                bool singleflight = IsTruthy(form.GetValueOrDefault("enableSingleflight"));
                bool acEnabled = IsTruthy(form.GetValueOrDefault("acEnabled"));
                int acInit = int.TryParse(form.GetValueOrDefault("acInitialLimit"), out int i1) ? Math.Clamp(i1, 1, 4096) : 32;
                int acMin = int.TryParse(form.GetValueOrDefault("acMinLimit"), out int i2) ? Math.Clamp(i2, 1, acInit) : 4;
                int acMax = int.TryParse(form.GetValueOrDefault("acMaxLimit"), out int i3) ? Math.Clamp(i3, acInit, 16384) : 1024;
                double acTarget = double.TryParse(form.GetValueOrDefault("acTargetLatencyMs"), NumberStyles.Float, CultureInfo.InvariantCulture, out double d1) ? Math.Max(1, d1) : 150.0;
                double acBackoff = double.TryParse(form.GetValueOrDefault("acBackoffRatio"), NumberStyles.Float, CultureInfo.InvariantCulture, out double d2) ? Math.Clamp(d2, 0.3, 0.95) : 0.75;
                int acRetry = int.TryParse(form.GetValueOrDefault("acRetryAfterSeconds"), out int i4) ? Math.Clamp(i4, 1, 300) : 2;

                bool banEnabled = IsTruthy(form.GetValueOrDefault("autoBanEnabled"));
                int banStrikes = int.TryParse(form.GetValueOrDefault("banStrikeThreshold"), out int b1) ? Math.Clamp(b1, 1, 1000) : 5;
                int banWindow = int.TryParse(form.GetValueOrDefault("banStrikeWindowSeconds"), out int b2) ? Math.Clamp(b2, 5, 86400) : 60;
                int banDur = int.TryParse(form.GetValueOrDefault("banDurationSeconds"), out int b3) ? Math.Clamp(b3, 10, 604800) : 300;
                bool banWaf = IsTruthy(form.GetValueOrDefault("banCountWaf"));
                bool banAuth = IsTruthy(form.GetValueOrDefault("banCountAuth"));
                bool banRl = IsTruthy(form.GetValueOrDefault("banCountRateLimit"));
                List<string> exemptIps = SplitCsvLines(form.GetValueOrDefault("banExemptIps"));

                await MutateTargetFeaturesAsync(f =>
                {
                    f.Caching.EnableSingleflightCoalescing = singleflight;
                    f.AdaptiveConcurrency.Enabled = acEnabled;
                    f.AdaptiveConcurrency.InitialLimit = acInit;
                    f.AdaptiveConcurrency.MinLimit = acMin;
                    f.AdaptiveConcurrency.MaxLimit = acMax;
                    f.AdaptiveConcurrency.TargetLatencyMs = acTarget;
                    f.AdaptiveConcurrency.BackoffRatio = acBackoff;
                    f.AdaptiveConcurrency.RetryAfterSeconds = acRetry;
                    f.AutoBan.Enabled = banEnabled;
                    f.AutoBan.StrikeThreshold = banStrikes;
                    f.AutoBan.StrikeWindowSeconds = banWindow;
                    f.AutoBan.BanDurationSeconds = banDur;
                    f.AutoBan.CountWafBlocks = banWaf;
                    f.AutoBan.CountAuthFailures = banAuth;
                    f.AutoBan.CountRateLimitRejections = banRl;
                    f.AutoBan.ExemptIps = exemptIps;
                }).ConfigureAwait(false);

                return ("edge", targetSiteId, null, $"Saved Resilience (Singleflight, Adaptive Concurrency, AutoBan) on {scopeLabel}.");
            }

            case "/actions/edge-security-save":
            {
                bool signedEnabled = IsTruthy(form.GetValueOrDefault("signedUrlsEnabled"));
                List<string> signedPrefixes = SplitCsvLines(form.GetValueOrDefault("signedPrefixes"));
                string hmacSecret = (form.GetValueOrDefault("signedHmacSecret", "") ?? "").Trim();
                string p384Pub = (form.GetValueOrDefault("signedEcdsaPubPem", "") ?? "").Trim();
                bool bindIp = IsTruthy(form.GetValueOrDefault("signedBindClientIp"));

                bool geoEnabled = IsTruthy(form.GetValueOrDefault("geoIpEnabled"));
                string mmdbPath = (form.GetValueOrDefault("geoMmdbPath", "") ?? "").Trim();
                bool geoHeaders = IsTruthy(form.GetValueOrDefault("geoInjectHeaders"));
                List<string> blockedCountries = SplitCsvLines(form.GetValueOrDefault("geoBlockedCountries")).Select(static c => c.ToUpperInvariant()).ToList();
                List<string> allowedCountries = SplitCsvLines(form.GetValueOrDefault("geoAllowedCountries")).Select(static c => c.ToUpperInvariant()).ToList();
                int denyCode = int.TryParse(form.GetValueOrDefault("geoDenyStatusCode"), out int dc) ? Math.Clamp(dc, 400, 499) : 451;
                var cidrOverrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (string line in SplitLines(form.GetValueOrDefault("geoCidrOverrides")))
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0 && eq < line.Length - 1)
                    {
                        cidrOverrides[line[..eq].Trim()] = line[(eq + 1)..].Trim();
                    }
                }

                await MutateTargetFeaturesAsync(f =>
                {
                    f.SignedUrls.Enabled = signedEnabled;
                    if (signedPrefixes.Count > 0) f.SignedUrls.ProtectedPathPrefixes = signedPrefixes;
                    if (!string.IsNullOrEmpty(hmacSecret)) f.SignedUrls.HmacSecret = hmacSecret;
                    if (!string.IsNullOrEmpty(p384Pub)) f.SignedUrls.EcdsaP384PublicKeyPem = p384Pub;
                    f.SignedUrls.BindClientIp = bindIp;

                    f.GeoIp.Enabled = geoEnabled;
                    f.GeoIp.MmdbDatabasePath = string.IsNullOrWhiteSpace(mmdbPath) ? null : mmdbPath;
                    f.GeoIp.InjectHeaders = geoHeaders;
                    f.GeoIp.BlockedCountries = blockedCountries;
                    f.GeoIp.AllowedCountries = allowedCountries;
                    f.GeoIp.DenyStatusCode = denyCode;
                    f.GeoIp.CidrCountryOverrides = cidrOverrides;
                }).ConfigureAwait(false);

                return ("edge", targetSiteId, null, $"Saved Signed URLs & GeoIP policy on {scopeLabel}.");
            }

            case "/actions/edge-wasm-save":
            {
                bool wasmEnabled = IsTruthy(form.GetValueOrDefault("wasmEnabled"));
                string modPath = (form.GetValueOrDefault("wasmModulePath", "") ?? "").Trim();
                List<string> prefixes = SplitCsvLines(form.GetValueOrDefault("wasmPrefixes"));
                int maxMem = int.TryParse(form.GetValueOrDefault("wasmMaxMemMb"), out int mm) ? Math.Clamp(mm, 1, 256) : 16;
                ulong maxFuel = ulong.TryParse(form.GetValueOrDefault("wasmMaxFuel"), out ulong mf) ? Math.Max(10_000UL, mf) : 10_000_000UL;
                int maxMs = int.TryParse(form.GetValueOrDefault("wasmMaxExecutionMs"), out int ms) ? Math.Clamp(ms, 20, 30_000) : 100;
                bool allowKv = IsTruthy(form.GetValueOrDefault("wasmAllowKv"));

                await MutateTargetFeaturesAsync(f =>
                {
                    f.WasmMiddleware.Enabled = wasmEnabled;
                    f.WasmMiddleware.ModulePath = modPath;
                    f.WasmMiddleware.PathPrefixes = prefixes.Count > 0 ? prefixes : ["/"];
                    f.WasmMiddleware.MaxMemoryMb = maxMem;
                    f.WasmMiddleware.MaxFuel = maxFuel;
                    f.WasmMiddleware.MaxExecutionMs = maxMs;
                    f.WasmMiddleware.Capabilities.AllowEphemeralKv = allowKv;
                }).ConfigureAwait(false);

                return ("edge", targetSiteId, null, $"Saved Inline Wasm Middleware on {scopeLabel}.");
            }

            case "/actions/edge-grpc-save":
            {
                string ruleAction = (form.GetValueOrDefault("ruleAction", "add") ?? "add").Trim().ToLowerInvariant();
                string ruleId = (form.GetValueOrDefault("ruleId", "") ?? "").Trim();
                if (string.IsNullOrWhiteSpace(ruleId)) ruleId = $"grpc-{Guid.NewGuid():N}"[..11];

                await MutateTargetFeaturesAsync(f =>
                {
                    f.GrpcTranscodeRoutes.RemoveAll(r => string.Equals(r.Id, ruleId, StringComparison.OrdinalIgnoreCase));
                    if (ruleAction != "remove")
                    {
                        f.GrpcTranscodeRoutes.Add(new GrpcTranscodeRuleConfig
                        {
                            Id = ruleId,
                            Enabled = true,
                            HttpMethod = (form.GetValueOrDefault("httpMethod", "POST") ?? "POST").Trim().ToUpperInvariant(),
                            HttpPathPattern = (form.GetValueOrDefault("httpPathPattern", "/v1/grpc") ?? "/v1/grpc").Trim(),
                            GrpcService = (form.GetValueOrDefault("grpcService", "example.Service") ?? "example.Service").Trim(),
                            GrpcMethod = (form.GetValueOrDefault("grpcMethod", "Call") ?? "Call").Trim(),
                            UpstreamAddress = (form.GetValueOrDefault("upstreamAddress", "http://127.0.0.1:50051") ?? "http://127.0.0.1:50051").Trim(),
                            TimeoutMilliseconds = int.TryParse(form.GetValueOrDefault("timeoutMs"), out int tm) ? Math.Clamp(tm, 250, 120_000) : 10_000
                        });
                    }
                }).ConfigureAwait(false);

                return ("edge", targetSiteId, null, ruleAction == "remove"
                    ? $"Removed gRPC transcode rule '{ruleId}' from {scopeLabel}."
                    : $"Saved gRPC transcode rule '{ruleId}' on {scopeLabel}.");
            }

            case "/actions/fleet-realtime-save":
            {
                bool rtEnabled = IsTruthy(form.GetValueOrDefault("rtEnabled"));
                string rtPrefix = (form.GetValueOrDefault("rtPathPrefix", "/__kite/realtime") ?? "/__kite/realtime").Trim();
                string rtToken = (form.GetValueOrDefault("rtPublishToken", "") ?? "").Trim();
                int rtReplay = int.TryParse(form.GetValueOrDefault("rtReplayBuffer"), out int rb) ? Math.Clamp(rb, 0, 4096) : 64;
                int rtMaxSubs = int.TryParse(form.GetValueOrDefault("rtMaxSubscribers"), out int ms) ? Math.Clamp(ms, 1, 1_000_000) : 100_000;

                await _managementService.MutateServerConfigAsync(srv =>
                {
                    srv.RealtimeHub.Enabled = rtEnabled;
                    srv.RealtimeHub.PathPrefix = string.IsNullOrWhiteSpace(rtPrefix) ? "/__kite/realtime" : rtPrefix;
                    if (!string.IsNullOrEmpty(rtToken)) srv.RealtimeHub.PublishBearerToken = rtToken;
                    srv.RealtimeHub.ReplayBufferPerTopic = rtReplay;
                    srv.RealtimeHub.MaxSubscribersPerTopic = rtMaxSubs;
                }, ct).ConfigureAwait(false);

                return ("fleet", null, null, "Saved Realtime SSE/WebSocket Pub-Sub Hub settings to config/server.json.");
            }

            case "/actions/fleet-schedule-save":
            {
                string op = (form.GetValueOrDefault("scheduleAction", "add") ?? "add").Trim().ToLowerInvariant();
                string jobId = (form.GetValueOrDefault("jobId", "") ?? "").Trim();
                if (string.IsNullOrWhiteSpace(jobId)) jobId = $"cron-{Guid.NewGuid():N}"[..11];

                await _managementService.MutateServerConfigAsync(srv =>
                {
                    srv.Schedules.RemoveAll(j => string.Equals(j.Id, jobId, StringComparison.OrdinalIgnoreCase));
                    if (op != "remove")
                    {
                        srv.Schedules.Add(new ScheduledJobConfig
                        {
                            Id = jobId,
                            Enabled = true,
                            Cron = (form.GetValueOrDefault("cronExpr", "*/5 * * * *") ?? "*/5 * * * *").Trim(),
                            ActionType = (form.GetValueOrDefault("actionType", "webhook") ?? "webhook").Trim().ToLowerInvariant(),
                            Target = (form.GetValueOrDefault("target", "") ?? "").Trim(),
                            HttpMethod = (form.GetValueOrDefault("httpMethod", "POST") ?? "POST").Trim().ToUpperInvariant(),
                            PayloadJson = string.IsNullOrWhiteSpace(form.GetValueOrDefault("payloadJson")) ? null : form["payloadJson"].Trim()
                        });
                    }
                }, ct).ConfigureAwait(false);

                return ("fleet", null, null, op == "remove"
                    ? $"Removed scheduled cron job '{jobId}'."
                    : $"Saved scheduled cron job '{jobId}' to config/server.json.");
            }

            case "/actions/fleet-sync-save":
            {
                bool fsEnabled = IsTruthy(form.GetValueOrDefault("fleetEnabled"));
                string fsRole = (form.GetValueOrDefault("fleetRole", "Follower") ?? "Follower").Trim();
                string fsPath = (form.GetValueOrDefault("fleetEndpointPath", "/__kite/fleet") ?? "/__kite/fleet").Trim();
                string fsToken = (form.GetValueOrDefault("fleetAuthToken", "") ?? "").Trim();
                List<string> trustedKeys = SplitLines(form.GetValueOrDefault("fleetTrustedKeys"));
                List<string> followerUrls = SplitCsvLines(form.GetValueOrDefault("fleetFollowerUrls"));
                bool rollback = IsTruthy(form.GetValueOrDefault("fleetAutoRollback"));

                await _managementService.MutateServerConfigAsync(srv =>
                {
                    srv.FleetSync.Enabled = fsEnabled;
                    srv.FleetSync.Role = fsRole;
                    srv.FleetSync.EndpointPath = string.IsNullOrWhiteSpace(fsPath) ? "/__kite/fleet" : fsPath;
                    if (!string.IsNullOrEmpty(fsToken)) srv.FleetSync.SharedAuthToken = fsToken;
                    if (trustedKeys.Count > 0) srv.FleetSync.TrustedPrimaryPublicKeys = trustedKeys;
                    srv.FleetSync.FollowerUrls = followerUrls;
                    srv.FleetSync.AutoRollbackOnFailedValidation = rollback;
                }, ct).ConfigureAwait(false);

                return ("fleet", null, null, $"Saved Post-Quantum Fleet Sync configuration (Role={fsRole}, Rollback={(rollback ? "on" : "off")}).");
            }

            case "/actions/fleet-alert-save":
            {
                string op = (form.GetValueOrDefault("alertAction", "save") ?? "save").Trim().ToLowerInvariant();
                bool alertsEnabled = IsTruthy(form.GetValueOrDefault("alertingEnabled"));
                string secret = (form.GetValueOrDefault("alertWebhookSecret", "") ?? "").Trim();
                string ruleId = (form.GetValueOrDefault("alertRuleId", "") ?? "").Trim();

                await _managementService.MutateServerConfigAsync(srv =>
                {
                    if (op == "toggle")
                    {
                        srv.Alerting.Enabled = alertsEnabled;
                        if (!string.IsNullOrEmpty(secret)) srv.Alerting.WebhookSecret = secret;
                        return;
                    }

                    if (op == "remove" && !string.IsNullOrWhiteSpace(ruleId))
                    {
                        srv.Alerting.Rules.RemoveAll(r => string.Equals(r.Id, ruleId, StringComparison.OrdinalIgnoreCase));
                        return;
                    }

                    srv.Alerting.Enabled = true;
                    if (!string.IsNullOrEmpty(secret)) srv.Alerting.WebhookSecret = secret;
                    if (string.IsNullOrWhiteSpace(ruleId)) ruleId = $"alert-{Guid.NewGuid():N}"[..11];
                    srv.Alerting.Rules.RemoveAll(r => string.Equals(r.Id, ruleId, StringComparison.OrdinalIgnoreCase));
                    srv.Alerting.Rules.Add(new AlertRuleConfig
                    {
                        Id = ruleId,
                        Enabled = true,
                        Trigger = (form.GetValueOrDefault("trigger", "5xx_spike") ?? "5xx_spike").Trim(),
                        Threshold = double.TryParse(form.GetValueOrDefault("threshold"), NumberStyles.Float, CultureInfo.InvariantCulture, out double th) ? th : 5.0,
                        CooldownSeconds = int.TryParse(form.GetValueOrDefault("cooldownSeconds"), out int cd) ? Math.Clamp(cd, 5, 86400) : 300,
                        WebhookUrl = (form.GetValueOrDefault("webhookUrl", "") ?? "").Trim()
                    });
                }, ct).ConfigureAwait(false);

                return ("fleet", null, null, op == "remove"
                    ? $"Removed alerting rule '{ruleId}'."
                    : "Saved Alerting Webhook rules to config/server.json.");
            }

            default:
                return ("edge", targetSiteId, null, "No changes applied.");
        }
    }

    private static List<string> SplitCsvLines(string? raw) =>
        string.IsNullOrWhiteSpace(raw)
            ? []
            : raw.Split([',', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                 .Distinct(StringComparer.OrdinalIgnoreCase)
                 .ToList();

    private static List<string> SplitLines(string? raw) =>
        string.IsNullOrWhiteSpace(raw)
            ? []
            : raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                 .ToList();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RenderEdgeIntelligenceView(
        StringBuilder sb,
        ManagementWorkspaceSnapshot workspace,
        SiteCompositeView? selectedSite)
    {
        SiteFeaturesConfig feat = selectedSite is not null
            ? CompiledSiteFeatures.ResolveEffectiveConfig(selectedSite.Config.Features, workspace.ServerConfig.Features, out _)
            : workspace.ServerConfig.Features;

        string targetId = selectedSite?.Config.Id ?? "";
        string targetQuery = string.IsNullOrEmpty(targetId) ? "" : $"&entity={Uri.EscapeDataString(targetId)}";
        string hiddenTarget = $"""<input type="hidden" name="targetSiteId" value="{Enc(targetId)}" />""";

        sb.Append($"""
            <section class="flex flex-col gap-space-md" data-view="edge-intelligence">
                <div class="flex items-center justify-between flex-wrap gap-space-sm">
                    <div>
                        <h1 class="font-display-sm text-on-surface">Edge Intelligence &amp; Programmable Pipeline</h1>
                        <p class="font-body-sm text-on-surface-variant mt-0.5">
                            Singleflight coalescing, AIMD/Vegas adaptive concurrency, Fail2Ban AutoBan, Signed URLs, MaxMind GeoIP MMDB, Inline Wasm Middleware, and HTTP-to-gRPC Transcoding.
                        </p>
                    </div>
                    <form method="get" action="/" class="flex items-center gap-2">
                        <input type="hidden" name="scope" value="edge" />
                        <label class="font-label-code-sm text-on-surface-variant">Target Scope:</label>
                        <select name="entity" onchange="this.form.submit()" class="px-2.5 py-1.5 rounded bg-surface-container border border-surface-variant text-on-surface font-label-code-sm">
                            <option value="" {(selectedSite is null ? "selected" : "")}>Server Defaults (server.json)</option>
            """);
        foreach (SiteCompositeView s in workspace.Sites)
        {
            bool sel = selectedSite is not null && string.Equals(selectedSite.Config.Id, s.Config.Id, StringComparison.OrdinalIgnoreCase);
            sb.Append($"""<option value="{Enc(s.Config.Id)}" {(sel ? "selected" : "")}>Site: {Enc(s.Config.Name)} ({Enc(s.Config.Id)}.site.json)</option>""");
        }
        sb.Append("""
                        </select>
                    </form>
                </div>
            """);

        // 1. Resilience: Singleflight + Adaptive Concurrency + AutoBan
        sb.Append($"""
                <form method="post" action="/actions/edge-resilience-save?scope=edge{targetQuery}" class="p-space-md rounded-lg bg-surface-container border border-surface-variant flex flex-col gap-space-md">
                    {hiddenTarget}
                    <div class="flex items-center justify-between border-b border-surface-variant pb-space-xs">
                        <h2 class="font-title-md text-on-surface">1. Resilience: Singleflight, Adaptive Concurrency &amp; AutoBan</h2>
                        <button type="submit" class="px-space-md py-1.5 rounded bg-primary-container text-on-primary-container font-semibold font-body-sm">Save Resilience</button>
                    </div>
                    <div class="grid grid-cols-1 md:grid-cols-3 gap-space-md">
                        <label class="flex items-center gap-2 font-body-sm text-on-surface">
                            <input type="checkbox" name="enableSingleflight" value="true" {(feat.Caching.EnableSingleflightCoalescing ? "checked" : "")} />
                            <span>Cache Singleflight Coalescing</span>
                        </label>
                        <label class="flex items-center gap-2 font-body-sm text-on-surface">
                            <input type="checkbox" name="acEnabled" value="true" {(feat.AdaptiveConcurrency.Enabled ? "checked" : "")} />
                            <span>Adaptive Concurrency (AIMD / Vegas)</span>
                        </label>
                        <label class="flex items-center gap-2 font-body-sm text-on-surface">
                            <input type="checkbox" name="autoBanEnabled" value="true" {(feat.AutoBan.Enabled ? "checked" : "")} />
                            <span>AutoBan / Fail2Ban IP Engine</span>
                        </label>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">Adaptive Initial / Min / Max Limit</span>
                            <div class="grid grid-cols-3 gap-1">
                                <input type="number" name="acInitialLimit" value="{feat.AdaptiveConcurrency.InitialLimit}" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                                <input type="number" name="acMinLimit" value="{feat.AdaptiveConcurrency.MinLimit}" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                                <input type="number" name="acMaxLimit" value="{feat.AdaptiveConcurrency.MaxLimit}" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                            </div>
                        </label>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">Target Latency (ms) / Backoff Ratio</span>
                            <div class="grid grid-cols-2 gap-1">
                                <input type="number" step="1" name="acTargetLatencyMs" value="{feat.AdaptiveConcurrency.TargetLatencyMs.ToString(CultureInfo.InvariantCulture)}" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                                <input type="number" step="0.05" name="acBackoffRatio" value="{feat.AdaptiveConcurrency.BackoffRatio.ToString(CultureInfo.InvariantCulture)}" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                            </div>
                        </label>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">AutoBan Strikes / Window(s) / Ban(s)</span>
                            <div class="grid grid-cols-3 gap-1">
                                <input type="number" name="banStrikeThreshold" value="{feat.AutoBan.StrikeThreshold}" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                                <input type="number" name="banStrikeWindowSeconds" value="{feat.AutoBan.StrikeWindowSeconds}" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                                <input type="number" name="banDurationSeconds" value="{feat.AutoBan.BanDurationSeconds}" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                            </div>
                        </label>
                        <div class="flex items-center gap-4 font-body-sm text-on-surface md:col-span-2">
                            <label class="flex items-center gap-1.5"><input type="checkbox" name="banCountWaf" value="true" {(feat.AutoBan.CountWafBlocks ? "checked" : "")} /><span>Count WAF</span></label>
                            <label class="flex items-center gap-1.5"><input type="checkbox" name="banCountAuth" value="true" {(feat.AutoBan.CountAuthFailures ? "checked" : "")} /><span>Count 401/403</span></label>
                            <label class="flex items-center gap-1.5"><input type="checkbox" name="banCountRateLimit" value="true" {(feat.AutoBan.CountRateLimitRejections ? "checked" : "")} /><span>Count 429</span></label>
                        </div>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">Exempt IPs (comma-separated)</span>
                            <input type="text" name="banExemptIps" value="{Enc(string.Join(", ", feat.AutoBan.ExemptIps))}" placeholder="127.0.0.1, 10.0.0.1" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        </label>
                    </div>
                </form>
            """);

        // 2. Signed URLs + GeoIP MMDB
        string cidrLines = string.Join("\n", feat.GeoIp.CidrCountryOverrides.Select(kv => $"{kv.Key}={kv.Value}"));
        sb.Append($"""
                <form method="post" action="/actions/edge-security-save?scope=edge{targetQuery}" class="p-space-md rounded-lg bg-surface-container border border-surface-variant flex flex-col gap-space-md">
                    {hiddenTarget}
                    <div class="flex items-center justify-between border-b border-surface-variant pb-space-xs">
                        <h2 class="font-title-md text-on-surface">2. Signed Expiring URLs &amp; GeoIP (MaxMind MMDB)</h2>
                        <button type="submit" class="px-space-md py-1.5 rounded bg-primary-container text-on-primary-container font-semibold font-body-sm">Save Access Policy</button>
                    </div>
                    <div class="grid grid-cols-1 md:grid-cols-2 gap-space-md">
                        <label class="flex items-center gap-2 font-body-sm text-on-surface">
                            <input type="checkbox" name="signedUrlsEnabled" value="true" {(feat.SignedUrls.Enabled ? "checked" : "")} />
                            <span>Require Signed Expiring URLs (HMAC-SHA384 / ECDSA-P384)</span>
                        </label>
                        <label class="flex items-center gap-2 font-body-sm text-on-surface">
                            <input type="checkbox" name="geoIpEnabled" value="true" {(feat.GeoIp.Enabled ? "checked" : "")} />
                            <span>Enable GeoIP Lookup &amp; Country Policy</span>
                        </label>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">Protected URL Prefixes (comma-separated)</span>
                            <input type="text" name="signedPrefixes" value="{Enc(string.Join(", ", feat.SignedUrls.ProtectedPathPrefixes))}" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        </label>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">MaxMind .mmdb File Path (optional)</span>
                            <input type="text" name="geoMmdbPath" value="{Enc(feat.GeoIp.MmdbDatabasePath ?? "")}" placeholder="C:\data\GeoLite2-Country.mmdb" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        </label>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">Signed URL HMAC-SHA384 Secret (blank = keep)</span>
                            <input type="password" name="signedHmacSecret" value="" placeholder="{(string.IsNullOrEmpty(feat.SignedUrls.HmacSecret) ? "not set" : "configured (hidden)")}" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        </label>
                        <div class="grid grid-cols-2 gap-2">
                            <label class="flex flex-col gap-1 font-body-sm">
                                <span class="text-on-surface-variant">Blocked Countries (ISO)</span>
                                <input type="text" name="geoBlockedCountries" value="{Enc(string.Join(", ", feat.GeoIp.BlockedCountries))}" placeholder="KP, SY" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                            </label>
                            <label class="flex flex-col gap-1 font-body-sm">
                                <span class="text-on-surface-variant">Allowed Countries (ISO)</span>
                                <input type="text" name="geoAllowedCountries" value="{Enc(string.Join(", ", feat.GeoIp.AllowedCountries))}" placeholder="HR, DE, US" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                            </label>
                        </div>
                        <div class="flex items-center gap-4 font-body-sm text-on-surface">
                            <label class="flex items-center gap-1.5"><input type="checkbox" name="signedBindClientIp" value="true" {(feat.SignedUrls.BindClientIp ? "checked" : "")} /><span>Bind URL to Client IP</span></label>
                            <label class="flex items-center gap-1.5"><input type="checkbox" name="geoInjectHeaders" value="true" {(feat.GeoIp.InjectHeaders ? "checked" : "")} /><span>Inject X-Kite-Country / ASN</span></label>
                        </div>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">CIDR Country Overrides (one per line: CIDR=CC|ASN)</span>
                            <textarea name="geoCidrOverrides" rows="2" placeholder="198.51.100.0/24=DE|AS24940" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm">{Enc(cidrLines)}</textarea>
                        </label>
                    </div>
                </form>

                <div class="p-space-md rounded-lg bg-surface-container border border-surface-variant flex flex-col gap-2">
                    <div class="font-title-sm text-on-surface">Quick URL Signer (HMAC-SHA384)</div>
                    <div class="flex flex-wrap items-center gap-2">
                        <input id="sign-url-path" type="text" value="/downloads/report.pdf" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm flex-1" />
                        <input id="sign-url-ttl" type="number" value="3600" class="w-24 px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        <button type="button" onclick="mintSignedUrl('{Enc(targetId)}')" class="px-3 py-1 rounded bg-primary-container text-on-primary-container font-semibold font-label-code-sm">Mint Signed URL</button>
                    </div>
                    <div id="sign-url-out" class="hidden p-2 rounded bg-surface-container-lowest font-label-code-sm text-tertiary-container break-all"></div>
                </div>
            """);

        // 3. Inline Wasm Middleware
        sb.Append($"""
                <form method="post" action="/actions/edge-wasm-save?scope=edge{targetQuery}" class="p-space-md rounded-lg bg-surface-container border border-surface-variant flex flex-col gap-space-md">
                    {hiddenTarget}
                    <div class="flex items-center justify-between border-b border-surface-variant pb-space-xs">
                        <h2 class="font-title-md text-on-surface">3. Inline Per-Site Wasmtime Middleware</h2>
                        <button type="submit" class="px-space-md py-1.5 rounded bg-primary-container text-on-primary-container font-semibold font-body-sm">Save Wasm Middleware</button>
                    </div>
                    <div class="grid grid-cols-1 md:grid-cols-3 gap-space-md">
                        <label class="flex items-center gap-2 font-body-sm text-on-surface">
                            <input type="checkbox" name="wasmEnabled" value="true" {(feat.WasmMiddleware.Enabled ? "checked" : "")} />
                            <span>Enable Inline Wasm Middleware</span>
                        </label>
                        <label class="flex items-center gap-2 font-body-sm text-on-surface">
                            <input type="checkbox" name="wasmAllowKv" value="true" {(feat.WasmMiddleware.Capabilities.AllowEphemeralKv ? "checked" : "")} />
                            <span>Grant Scoped Ephemeral KV Capability</span>
                        </label>
                        <div></div>
                        <label class="flex flex-col gap-1 font-body-sm md:col-span-2">
                            <span class="text-on-surface-variant">Path to .wasm Binary (auto-hot-reloads on overwrite)</span>
                            <input type="text" name="wasmModulePath" value="{Enc(feat.WasmMiddleware.ModulePath)}" placeholder="./plugins/edge-auth.wasm" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        </label>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">Path Prefixes</span>
                            <input type="text" name="wasmPrefixes" value="{Enc(string.Join(", ", feat.WasmMiddleware.PathPrefixes))}" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        </label>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">Max Memory (MB)</span>
                            <input type="number" name="wasmMaxMemMb" value="{feat.WasmMiddleware.MaxMemoryMb}" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        </label>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">Max Fuel (Wasm ops)</span>
                            <input type="number" name="wasmMaxFuel" value="{feat.WasmMiddleware.MaxFuel}" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        </label>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">Timeout (ms)</span>
                            <input type="number" name="wasmMaxExecutionMs" value="{feat.WasmMiddleware.MaxExecutionMs}" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        </label>
                    </div>
                </form>
            """);

        // 4. HTTP-to-gRPC JSON Transcoding Routes
        sb.Append($"""
                <div class="p-space-md rounded-lg bg-surface-container border border-surface-variant flex flex-col gap-space-sm">
                    <h2 class="font-title-md text-on-surface border-b border-surface-variant pb-space-xs">4. HTTP-to-gRPC JSON Transcoding Routes ({feat.GrpcTranscodeRoutes.Count})</h2>
            """);
        if (feat.GrpcTranscodeRoutes.Count > 0)
        {
            sb.Append("""<div class="flex flex-col gap-1">""");
            foreach (GrpcTranscodeRuleConfig r in feat.GrpcTranscodeRoutes)
            {
                sb.Append($"""
                        <div class="flex items-center justify-between p-2 rounded bg-surface-container-lowest font-label-code-sm">
                            <span><strong class="text-primary">{Enc(r.HttpMethod)} {Enc(r.HttpPathPattern)}</strong> → {Enc(r.UpstreamAddress)}/{Enc(r.GrpcService)}/{Enc(r.GrpcMethod)}</span>
                            <form method="post" action="/actions/edge-grpc-save?scope=edge{targetQuery}">
                                {hiddenTarget}
                                <input type="hidden" name="ruleAction" value="remove" />
                                <input type="hidden" name="ruleId" value="{Enc(r.Id)}" />
                                <button type="submit" class="text-red-400 hover:underline">Remove</button>
                            </form>
                        </div>
                    """);
            }
            sb.Append("""</div>""");
        }
        sb.Append($$"""
                    <form method="post" action="/actions/edge-grpc-save?scope=edge{{targetQuery}}" class="grid grid-cols-1 md:grid-cols-6 gap-2 items-end">
                        {{hiddenTarget}}
                        <input type="hidden" name="ruleAction" value="add" />
                        <input type="text" name="ruleId" placeholder="rule-id" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        <input type="text" name="httpMethod" value="POST" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        <input type="text" name="httpPathPattern" placeholder="/v1/users/{id}" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        <input type="text" name="grpcService" placeholder="pkg.UserService" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        <input type="text" name="grpcMethod" placeholder="GetUser" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        <div class="flex gap-1">
                            <input type="text" name="upstreamAddress" value="http://127.0.0.1:50051" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm flex-1" />
                            <button type="submit" class="px-2.5 py-1 rounded bg-primary-container text-on-primary-container font-semibold font-label-code-sm">Add</button>
                        </div>
                    </form>
                </div>
            """);
        sb.Append("""
                <script>
                async function mintSignedUrl(siteId) {
                    const out = document.getElementById('sign-url-out');
                    out.classList.remove('hidden');
                    const path = document.getElementById('sign-url-path').value;
                    const expiresSeconds = document.getElementById('sign-url-ttl').value;
                    const body = new URLSearchParams({ path, expiresSeconds, siteId });
                    const resp = await fetch('/api/edge/sign-url', { method: 'POST', body });
                    const data = await resp.json();
                    out.textContent = data.ok ? data.signedUrl : ('Error: ' + (data.error || 'failed'));
                }
                </script>
            </section>
            """);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RenderRealtimeCronFleetView(
        StringBuilder sb,
        ManagementWorkspaceSnapshot workspace)
    {
        ServerConfig srv = workspace.ServerConfig;
        RealtimeHubConfig rt = srv.RealtimeHub;
        FleetSyncConfig fs = srv.FleetSync;
        AlertingConfig al = srv.Alerting;

        sb.Append($"""
            <section class="flex flex-col gap-space-md" data-view="realtime-cron-fleet">
                <div>
                    <h1 class="font-display-sm text-on-surface">Realtime Pub-Sub, Cron Schedules, Fleet Sync &amp; Alerts</h1>
                    <p class="font-body-sm text-on-surface-variant mt-0.5">
                        Server-wide SSE/WebSocket fan-out hub, 5-field Cron scheduler, CNSA 2.0 post-quantum Fleet Config Sync, and HMAC-SHA384 Alerting Webhooks.
                    </p>
                </div>

                <form method="post" action="/actions/fleet-realtime-save?scope=fleet" class="p-space-md rounded-lg bg-surface-container border border-surface-variant flex flex-col gap-space-md">
                    <div class="flex items-center justify-between border-b border-surface-variant pb-space-xs">
                        <h2 class="font-title-md text-on-surface">1. Native SSE &amp; WebSocket Pub-Sub Hub</h2>
                        <button type="submit" class="px-space-md py-1.5 rounded bg-primary-container text-on-primary-container font-semibold font-body-sm">Save Pub-Sub Hub</button>
                    </div>
                    <div class="grid grid-cols-1 md:grid-cols-3 gap-space-md">
                        <label class="flex items-center gap-2 font-body-sm text-on-surface">
                            <input type="checkbox" name="rtEnabled" value="true" {(rt.Enabled ? "checked" : "")} />
                            <span>Enable Pub-Sub Hub ({Enc(rt.PathPrefix)}/*)</span>
                        </label>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">Endpoint Prefix</span>
                            <input type="text" name="rtPathPrefix" value="{Enc(rt.PathPrefix)}" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        </label>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">Publish Bearer Token (blank = keep)</span>
                            <input type="password" name="rtPublishToken" value="" placeholder="{(string.IsNullOrEmpty(rt.PublishBearerToken) ? "open (no token)" : "configured (hidden)")}" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        </label>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">Replay Ring Buffer / Topic (Last-Event-ID)</span>
                            <input type="number" name="rtReplayBuffer" value="{rt.ReplayBufferPerTopic}" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        </label>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">Max Subscribers / Topic</span>
                            <input type="number" name="rtMaxSubscribers" value="{rt.MaxSubscribersPerTopic}" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        </label>
                    </div>
                </form>

                <div class="p-space-md rounded-lg bg-surface-container border border-surface-variant flex flex-col gap-space-sm">
                    <h2 class="font-title-md text-on-surface border-b border-surface-variant pb-space-xs">2. Built-In Cron Schedules ({srv.Schedules.Count})</h2>
            """);

        foreach (ScheduledJobConfig job in srv.Schedules)
        {
            sb.Append($"""
                    <div class="flex items-center justify-between p-2 rounded bg-surface-container-lowest font-label-code-sm">
                        <span><strong class="text-primary">{Enc(job.Id)}</strong> • <code>{Enc(job.Cron)}</code> • {Enc(job.ActionType)} → {Enc(job.Target)}</span>
                        <form method="post" action="/actions/fleet-schedule-save?scope=fleet">
                            <input type="hidden" name="scheduleAction" value="remove" />
                            <input type="hidden" name="jobId" value="{Enc(job.Id)}" />
                            <button type="submit" class="text-red-400 hover:underline">Remove</button>
                        </form>
                    </div>
                """);
        }

        sb.Append($"""
                    <form method="post" action="/actions/fleet-schedule-save?scope=fleet" class="grid grid-cols-1 md:grid-cols-6 gap-2 items-end">
                        <input type="hidden" name="scheduleAction" value="add" />
                        <input type="text" name="jobId" placeholder="warmup-job" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        <input type="text" name="cronExpr" value="*/5 * * * *" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        <select name="actionType" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm">
                            <option value="webhook">webhook</option>
                            <option value="wasm">wasm</option>
                        </select>
                        <input type="text" name="httpMethod" value="POST" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        <input type="text" name="target" placeholder="http://127.0.0.1:8080/warmup" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        <button type="submit" class="px-2.5 py-1 rounded bg-primary-container text-on-primary-container font-semibold font-label-code-sm">Add Cron</button>
                    </form>
                </div>

                <form method="post" action="/actions/fleet-sync-save?scope=fleet" class="p-space-md rounded-lg bg-surface-container border border-surface-variant flex flex-col gap-space-md">
                    <div class="flex items-center justify-between border-b border-surface-variant pb-space-xs">
                        <h2 class="font-title-md text-on-surface">3. Signed Fleet Config Sync (ECDSA-P384 + ML-DSA-87 / ML-KEM-1024)</h2>
                        <button type="submit" class="px-space-md py-1.5 rounded bg-primary-container text-on-primary-container font-semibold font-body-sm">Save Fleet Sync</button>
                    </div>
                    <div class="grid grid-cols-1 md:grid-cols-3 gap-space-md">
                        <label class="flex items-center gap-2 font-body-sm text-on-surface">
                            <input type="checkbox" name="fleetEnabled" value="true" {(fs.Enabled ? "checked" : "")} />
                            <span>Enable Fleet Sync Endpoint</span>
                        </label>
                        <label class="flex items-center gap-2 font-body-sm text-on-surface">
                            <input type="checkbox" name="fleetAutoRollback" value="true" {(fs.AutoRollbackOnFailedValidation ? "checked" : "")} />
                            <span>Auto-Rollback on Failed Validation</span>
                        </label>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">Node Role</span>
                            <select name="fleetRole" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm">
                                <option value="Follower" {(fs.Role.Equals("Follower", StringComparison.OrdinalIgnoreCase) ? "selected" : "")}>Follower</option>
                                <option value="Primary" {(fs.Role.Equals("Primary", StringComparison.OrdinalIgnoreCase) ? "selected" : "")}>Primary</option>
                            </select>
                        </label>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">Endpoint Path</span>
                            <input type="text" name="fleetEndpointPath" value="{Enc(fs.EndpointPath)}" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        </label>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">Shared Auth Token (blank = keep)</span>
                            <input type="password" name="fleetAuthToken" value="" placeholder="{(string.IsNullOrEmpty(fs.SharedAuthToken) ? "not set" : "configured (hidden)")}" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        </label>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">Follower URLs (Primary only)</span>
                            <input type="text" name="fleetFollowerUrls" value="{Enc(string.Join(", ", fs.FollowerUrls))}" placeholder="https://edge-2:8443" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        </label>
                        <label class="flex flex-col gap-1 font-body-sm md:col-span-3">
                            <span class="text-on-surface-variant">Trusted Primary Public Keys (one Base64 KGP2 key per line)</span>
                            <textarea name="fleetTrustedKeys" rows="2" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm">{Enc(string.Join("\n", fs.TrustedPrimaryPublicKeys))}</textarea>
                        </label>
                    </div>
                </form>

                <div class="p-space-md rounded-lg bg-surface-container border border-surface-variant flex flex-col gap-space-sm">
                    <div class="flex items-center justify-between border-b border-surface-variant pb-space-xs">
                        <h2 class="font-title-md text-on-surface">4. Alerting Webhooks (HMAC-SHA384 Signed • {al.Rules.Count} Rules)</h2>
                        <form method="post" action="/actions/fleet-alert-save?scope=fleet" class="flex items-center gap-2">
                            <input type="hidden" name="alertAction" value="toggle" />
                            <label class="flex items-center gap-1.5 font-body-sm text-on-surface">
                                <input type="checkbox" name="alertingEnabled" value="true" {(al.Enabled ? "checked" : "")} />
                                <span>Enabled</span>
                            </label>
                            <input type="password" name="alertWebhookSecret" placeholder="HMAC secret" class="w-36 px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                            <button type="submit" class="px-2.5 py-1 rounded bg-primary-container text-on-primary-container font-semibold font-label-code-sm">Save</button>
                        </form>
                    </div>
            """);

        foreach (AlertRuleConfig rule in al.Rules)
        {
            sb.Append($"""
                    <div class="flex items-center justify-between p-2 rounded bg-surface-container-lowest font-label-code-sm">
                        <span><strong class="text-primary">{Enc(rule.Id)}</strong> • <code>{Enc(rule.Trigger)}</code> (threshold={rule.Threshold}, cooldown={rule.CooldownSeconds}s) → {Enc(rule.WebhookUrl)}</span>
                        <form method="post" action="/actions/fleet-alert-save?scope=fleet">
                            <input type="hidden" name="alertAction" value="remove" />
                            <input type="hidden" name="alertRuleId" value="{Enc(rule.Id)}" />
                            <button type="submit" class="text-red-400 hover:underline">Remove</button>
                        </form>
                    </div>
                """);
        }

        sb.Append("""
                    <form method="post" action="/actions/fleet-alert-save?scope=fleet" class="grid grid-cols-1 md:grid-cols-6 gap-2 items-end">
                        <input type="hidden" name="alertAction" value="add" />
                        <input type="text" name="alertRuleId" placeholder="5xx-alert" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        <select name="trigger" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm">
                            <option value="5xx_spike">5xx_spike</option>
                            <option value="cert_expiry">cert_expiry</option>
                            <option value="pool_rapid_fail">pool_rapid_fail</option>
                            <option value="upstream_circuit_open">upstream_circuit_open</option>
                        </select>
                        <input type="number" step="1" name="threshold" value="5" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        <input type="number" name="cooldownSeconds" value="300" class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        <input type="text" name="webhookUrl" placeholder="https://hooks.slack.com/services/..." class="px-2 py-1 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        <button type="submit" class="px-2.5 py-1 rounded bg-primary-container text-on-primary-container font-semibold font-label-code-sm">Add Alert</button>
                    </form>
                </div>
            </section>
            """);
    }
}
