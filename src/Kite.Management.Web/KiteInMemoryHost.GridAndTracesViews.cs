using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Kite.Core.Memory;
using Kite.Core.Models;
using Kite.Core.Serialization;
using Kite.Core.Storage;
using Kite.Management.Core;

namespace Kite.Management.Web;

public sealed partial class KiteInMemoryHost
{
    private static readonly HttpClient ReplayHttpClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(5)
    })
    {
        Timeout = TimeSpan.FromSeconds(10)
    };

    private sealed record GridLiveTelemetrySummary(
        bool Connected,
        bool PausedForLocalLoad,
        string NodeId,
        string Region,
        string ActiveCoordinator,
        string CryptoSuite,
        string SigningSuite,
        int ActiveJobs,
        int MaxConcurrentJobs,
        long TotalJobsServed,
        long TotalJobsFailed,
        ulong TotalFuelConsumed,
        int CachedModuleCount,
        string? LastError);

    private async ValueTask<GridLiveTelemetrySummary?> ReadGridLiveStatusAsync(CancellationToken ct)
    {
        string path = _managementService.Layout.GridStatusPath;
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            string raw = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(raw);
            JsonElement root = doc.RootElement;
            static string Str(JsonElement r, string name, string fallback = "") =>
                r.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.String ? (el.GetString() ?? fallback) : fallback;
            static bool Bool(JsonElement r, string name) =>
                r.TryGetProperty(name, out JsonElement el) && el.ValueKind == JsonValueKind.True;
            static int Int(JsonElement r, string name) =>
                r.TryGetProperty(name, out JsonElement el) && el.TryGetInt32(out int v) ? v : 0;
            static long Long(JsonElement r, string name) =>
                r.TryGetProperty(name, out JsonElement el) && el.TryGetInt64(out long v) ? v : 0;
            static ulong ULong(JsonElement r, string name) =>
                r.TryGetProperty(name, out JsonElement el) && el.TryGetUInt64(out ulong v) ? v : 0;

            return new GridLiveTelemetrySummary(
                Connected: Bool(root, "connected"),
                PausedForLocalLoad: Bool(root, "pausedForLocalLoad"),
                NodeId: Str(root, "nodeId", "-"),
                Region: Str(root, "region", "default"),
                ActiveCoordinator: Str(root, "activeCoordinatorUrl", Str(root, "coordinatorUrl", "-")),
                CryptoSuite: Str(root, "cryptoSuite", "ECDH-P384+ML-KEM-1024+AES-256-GCM"),
                SigningSuite: Str(root, "signingSuite", "ECDSA-P384+ML-DSA-87"),
                ActiveJobs: Int(root, "activeJobs"),
                MaxConcurrentJobs: Int(root, "maxConcurrentJobs"),
                TotalJobsServed: Long(root, "totalJobsServed"),
                TotalJobsFailed: Long(root, "totalJobsFailed"),
                TotalFuelConsumed: ULong(root, "totalFuelConsumed"),
                CachedModuleCount: Int(root, "cachedModuleCount"),
                LastError: root.TryGetProperty("lastError", out JsonElement errEl) && errEl.ValueKind == JsonValueKind.String ? errEl.GetString() : null);
        }
        catch
        {
            return null;
        }
    }

    private async ValueTask<List<RequestTraceEntry>> ReadRecentTracesAsync(CancellationToken ct)
    {
        try
        {
            (List<RequestTraceEntry>? traces, _) = await AtomicJsonStore
                .ReadWithHashAsync(_managementService.Layout.TracesSnapshotPath, KiteJsonContext.Default.ListRequestTraceEntry, ct)
                .ConfigureAwait(false);
            return traces ?? [];
        }
        catch
        {
            return [];
        }
    }

    private async ValueTask<InMemoryUiResponse> HandleTracesReplayApiAsync(Stream? requestBody, CancellationToken ct)
    {
        var form = await ParseFormAsync(requestBody, ct).ConfigureAwait(false);
        string method = (form.GetValueOrDefault("method", "GET") ?? "GET").Trim().ToUpperInvariant();
        string url = (form.GetValueOrDefault("url", "") ?? "").Trim();

        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? targetUri) ||
            (targetUri.Scheme != Uri.UriSchemeHttp && targetUri.Scheme != Uri.UriSchemeHttps))
        {
            return BuildJsonResponse(400, """{"ok":false,"error":"Invalid replay target URL."}""");
        }

        // Security guardrail: Studio replay only targets loopback addresses so it cannot be abused as an SSRF proxy.
        if (!targetUri.IsLoopback && !targetUri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            return BuildJsonResponse(403, """{"ok":false,"error":"Request replay is restricted to loopback / *.localhost targets."}""");
        }

        long ts = Stopwatch.GetTimestamp();
        try
        {
            using var req = new HttpRequestMessage(new HttpMethod(method), targetUri);
            req.Headers.TryAddWithoutValidation("X-Kite-Replay", "true");
            using HttpResponseMessage resp = await ReplayHttpClient.SendAsync(req, ct).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            double ms = Math.Round(Stopwatch.GetElapsedTime(ts).TotalMilliseconds, 2);
            if (body.Length > 1024) body = body[..1024] + "...";

            string json = $$"""{"ok":true,"statusCode":{{(int)resp.StatusCode}},"durationMs":{{ms.ToString(CultureInfo.InvariantCulture)}},"protocol":"HTTP/{{resp.Version}}","bodyPreview":{{JsonSerializer.Serialize(body)}}}""";
            return BuildJsonResponse(200, json);
        }
        catch (Exception ex)
        {
            double ms = Math.Round(Stopwatch.GetElapsedTime(ts).TotalMilliseconds, 2);
            string json = $$"""{"ok":false,"durationMs":{{ms.ToString(CultureInfo.InvariantCulture)}},"error":{{JsonSerializer.Serialize(ex.Message)}}}""";
            return BuildJsonResponse(502, json);
        }
    }

    private static InMemoryUiResponse BuildJsonResponse(int statusCode, string json)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        var ms = new SegmentedBufferStream();
        ms.Write(bytes);
        ms.Position = 0;
        return new InMemoryUiResponse(
            statusCode,
            "application/json; charset=utf-8",
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Cache-Control"] = "no-store" },
            ms);
    }

    private static bool IsTruthy(string? val) =>
        val is not null && (val.Equals("true", StringComparison.OrdinalIgnoreCase) || val.Equals("on", StringComparison.OrdinalIgnoreCase) || val == "1");

    private async ValueTask<(string Scope, string? Entity, string? Tab, string Flash)> HandleGridSaveActionAsync(
        Dictionary<string, string> form,
        CancellationToken ct)
    {
        bool enabled = IsTruthy(form.GetValueOrDefault("gridEnabled"));
        string coordinatorUrl = (form.GetValueOrDefault("coordinatorUrl", "") ?? "").Trim();
        string fallbacksRaw = (form.GetValueOrDefault("fallbackCoordinators", "") ?? "").Trim();
        string region = (form.GetValueOrDefault("region", "default") ?? "default").Trim();
        string nodeId = (form.GetValueOrDefault("nodeId", "") ?? "").Trim();
        string joinToken = (form.GetValueOrDefault("joinToken", "") ?? "").Trim();
        int maxJobs = int.TryParse(form.GetValueOrDefault("maxConcurrentJobs"), out int mj) ? Math.Clamp(mj, 1, 64) : 4;
        int maxMemMb = int.TryParse(form.GetValueOrDefault("maxMemoryMbPerJob"), out int mm) ? Math.Clamp(mm, 1, 256) : 16;
        ulong maxFuel = ulong.TryParse(form.GetValueOrDefault("maxFuelPerJob"), out ulong mf) ? Math.Max(10_000UL, mf) : 10_000_000UL;
        int maxExecMs = int.TryParse(form.GetValueOrDefault("maxExecutionMs"), out int me) ? Math.Clamp(me, 20, 300_000) : 250;
        double pauseRps = double.TryParse(form.GetValueOrDefault("pauseAboveLocalRps"), NumberStyles.Float, CultureInfo.InvariantCulture, out double pr) ? Math.Max(0, pr) : 500.0;
        bool requireSigned = IsTruthy(form.GetValueOrDefault("requireSignedModules"));
        bool allowKv = IsTruthy(form.GetValueOrDefault("allowEphemeralKv"));

        List<string> fallbacks = fallbacksRaw
            .Split([',', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        await _managementService.MutateServerConfigAsync(srv =>
        {
            srv.Grid.Enabled = enabled;
            srv.Grid.CoordinatorUrl = string.IsNullOrWhiteSpace(coordinatorUrl) ? null : coordinatorUrl;
            srv.Grid.FallbackCoordinatorUrls = fallbacks;
            srv.Grid.Region = string.IsNullOrWhiteSpace(region) ? "default" : region;
            srv.Grid.NodeId = string.IsNullOrWhiteSpace(nodeId) ? null : nodeId;
            if (!string.IsNullOrWhiteSpace(joinToken))
            {
                srv.Grid.JoinToken = joinToken;
            }
            srv.Grid.MaxConcurrentJobs = maxJobs;
            srv.Grid.MaxMemoryMbPerJob = maxMemMb;
            srv.Grid.MaxFuelPerJob = maxFuel;
            srv.Grid.MaxExecutionMs = maxExecMs;
            srv.Grid.PauseAboveLocalRps = pauseRps;
            srv.Grid.RequireSignedModules = requireSigned;
            srv.Grid.Capabilities.AllowEphemeralKv = allowKv;
        }, ct).ConfigureAwait(false);

        return ("grid", null, null, enabled
            ? $"Saved Kite Grid opt-in settings (Region={region}, MaxJobs={maxJobs}, MaxExec={maxExecMs}ms)."
            : "Kite Grid contributor disabled and saved to config/server.json.");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RenderKiteGridView(
        StringBuilder sb,
        ManagementWorkspaceSnapshot workspace,
        GridLiveTelemetrySummary? live)
    {
        GridConfig cfg = workspace.ServerConfig.Grid;
        bool connected = live is not null && live.Connected && workspace.IsServerOnline;
        string statusBadge = connected
            ? """<span class="px-2 py-0.5 rounded bg-tertiary-container/20 text-tertiary-container font-badge-label">● CONNECTED</span>"""
            : (cfg.Enabled
                ? """<span class="px-2 py-0.5 rounded bg-amber-500/20 text-amber-300 font-badge-label">◌ CONNECTING / STANDBY</span>"""
                : """<span class="px-2 py-0.5 rounded bg-surface-container-high text-on-surface-variant font-badge-label">○ OPTED OUT</span>""");

        sb.Append($"""
            <section class="flex flex-col gap-space-md" data-view="kite-grid">
                <div class="flex items-center justify-between flex-wrap gap-space-sm">
                    <div>
                        <h1 class="font-display-sm text-on-surface flex items-center gap-2">
                            <span>Kite Grid Distributed Wasm Compute</span>
                            {statusBadge}
                        </h1>
                        <p class="font-body-sm text-on-surface-variant mt-0.5">
                            Opt-in Wasmtime edge compute contributor • Post-Quantum Transport: <code class="text-primary">{Enc(live?.CryptoSuite ?? "ECDH-P384+ML-KEM-1024+AES-256-GCM")}</code> • Signing: <code class="text-tertiary-container">{Enc(live?.SigningSuite ?? "ECDSA-P384+ML-DSA-87")}</code>
                        </p>
                    </div>
                </div>

                <div class="grid grid-cols-1 md:grid-cols-4 gap-space-sm">
                    <div class="p-space-md rounded-lg bg-surface-container border border-surface-variant">
                        <div class="font-badge-label uppercase text-on-surface-variant">Active / Max Jobs</div>
                        <div class="font-display-sm text-primary mt-1">{(live?.ActiveJobs ?? 0)} / {cfg.MaxConcurrentJobs}</div>
                        <div class="font-label-code-sm text-on-surface-variant mt-0.5">Node: {Enc(live?.NodeId ?? cfg.NodeId ?? "(auto)")}</div>
                    </div>
                    <div class="p-space-md rounded-lg bg-surface-container border border-surface-variant">
                        <div class="font-badge-label uppercase text-on-surface-variant">Jobs Served / Failed</div>
                        <div class="font-display-sm text-tertiary-container mt-1">{(live?.TotalJobsServed ?? 0):N0} <span class="text-on-surface-variant text-base">/ {(live?.TotalJobsFailed ?? 0):N0}</span></div>
                        <div class="font-label-code-sm text-on-surface-variant mt-0.5">Region: {Enc(cfg.Region)}</div>
                    </div>
                    <div class="p-space-md rounded-lg bg-surface-container border border-surface-variant">
                        <div class="font-badge-label uppercase text-on-surface-variant">Total Wasm Fuel</div>
                        <div class="font-display-sm text-on-surface mt-1">{(live?.TotalFuelConsumed ?? 0):N0}</div>
                        <div class="font-label-code-sm text-on-surface-variant mt-0.5">Cap: {cfg.MaxFuelPerJob:N0} ops/job</div>
                    </div>
                    <div class="p-space-md rounded-lg bg-surface-container border border-surface-variant">
                        <div class="font-badge-label uppercase text-on-surface-variant">Cached Wasm Modules</div>
                        <div class="font-display-sm text-primary-container mt-1">{(live?.CachedModuleCount ?? 0)}</div>
                        <div class="font-label-code-sm text-on-surface-variant mt-0.5">Active Coord: {Enc(live?.ActiveCoordinator ?? cfg.CoordinatorUrl ?? "-")}</div>
                    </div>
                </div>

                <form method="post" action="/actions/grid-save?scope=grid" class="p-space-md rounded-lg bg-surface-container border border-surface-variant flex flex-col gap-space-md">
                    <div class="flex items-center justify-between border-b border-surface-variant pb-space-xs">
                        <h2 class="font-title-md text-on-surface">Contributor Configuration (config/server.json)</h2>
                        <button type="submit" class="px-space-md py-1.5 rounded bg-primary-container text-on-primary-container font-semibold font-body-sm hover:opacity-90">Save Grid Config</button>
                    </div>

                    <div class="grid grid-cols-1 md:grid-cols-2 gap-space-md">
                        <label class="flex items-center gap-2 font-body-sm text-on-surface">
                            <input type="checkbox" name="gridEnabled" value="true" {(cfg.Enabled ? "checked" : "")} />
                            <span>Enable Kite Grid Contributor (Opt-In)</span>
                        </label>
                        <label class="flex items-center gap-2 font-body-sm text-on-surface">
                            <input type="checkbox" name="requireSignedModules" value="true" {(cfg.RequireSignedModules ? "checked" : "")} />
                            <span>Require ECDSA-P384 + ML-DSA-87 Signed Wasm Modules</span>
                        </label>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">Primary Coordinator URL</span>
                            <input type="text" name="coordinatorUrl" value="{Enc(cfg.CoordinatorUrl ?? "")}" placeholder="ws://127.0.0.1:8480/__kite/grid/ws" class="px-2.5 py-1.5 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        </label>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">Fallback Coordinator URLs (comma-separated failover)</span>
                            <input type="text" name="fallbackCoordinators" value="{Enc(string.Join(", ", cfg.FallbackCoordinatorUrls))}" placeholder="ws://backup:8480/__kite/grid/ws" class="px-2.5 py-1.5 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        </label>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">Region</span>
                            <input type="text" name="region" value="{Enc(cfg.Region)}" class="px-2.5 py-1.5 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        </label>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">Node ID (optional)</span>
                            <input type="text" name="nodeId" value="{Enc(cfg.NodeId ?? "")}" placeholder="auto-generated" class="px-2.5 py-1.5 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        </label>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">Join Token (leave blank to keep current)</span>
                            <input type="password" name="joinToken" value="" placeholder="(unchanged)" class="px-2.5 py-1.5 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        </label>
                        <label class="flex items-center gap-2 font-body-sm text-on-surface">
                            <input type="checkbox" name="allowEphemeralKv" value="true" {(cfg.Capabilities.AllowEphemeralKv ? "checked" : "")} />
                            <span>Grant Opt-In Scoped Ephemeral KV Host Capability (kite_host::kv)</span>
                        </label>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">Max Concurrent Jobs</span>
                            <input type="number" name="maxConcurrentJobs" value="{cfg.MaxConcurrentJobs}" min="1" max="64" class="px-2.5 py-1.5 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        </label>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">Max Memory / Job (MB)</span>
                            <input type="number" name="maxMemoryMbPerJob" value="{cfg.MaxMemoryMbPerJob}" min="1" max="256" class="px-2.5 py-1.5 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        </label>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">Max Fuel / Job (Wasm ops)</span>
                            <input type="number" name="maxFuelPerJob" value="{cfg.MaxFuelPerJob}" min="10000" class="px-2.5 py-1.5 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        </label>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">Max Execution Timeout (ms, up to 300000)</span>
                            <input type="number" name="maxExecutionMs" value="{cfg.MaxExecutionMs}" min="20" max="300000" class="px-2.5 py-1.5 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        </label>
                        <label class="flex flex-col gap-1 font-body-sm">
                            <span class="text-on-surface-variant">Auto-Yield Above Local RPS</span>
                            <input type="number" step="1" name="pauseAboveLocalRps" value="{cfg.PauseAboveLocalRps.ToString(CultureInfo.InvariantCulture)}" min="0" class="px-2.5 py-1.5 rounded bg-surface-container-lowest border border-surface-variant text-on-surface font-label-code-sm" />
                        </label>
                    </div>
                </form>
            </section>
            """);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RenderTracesWaterfallView(
        StringBuilder sb,
        ManagementWorkspaceSnapshot workspace,
        IReadOnlyList<RequestTraceEntry> traces)
    {
        ServerStatus? st = workspace.ServerStatus;
        long h1 = st?.Http1Requests ?? 0;
        long h2 = st?.Http2Requests ?? 0;
        long h3 = st?.Http3Requests ?? 0;
        bool h3Enabled = workspace.ServerConfig.Transport.EnableHttp3;

        sb.Append($"""
            <section class="flex flex-col gap-space-md" data-view="traces-waterfall">
                <div class="flex items-center justify-between flex-wrap gap-space-sm">
                    <div>
                        <h1 class="font-display-sm text-on-surface">Request Inspector, Trace Waterfall &amp; Replay</h1>
                        <p class="font-body-sm text-on-surface-variant mt-0.5">
                            Live OpenTelemetry span timings captured directly by Kestrel — zero external Jaeger/Grafana required.
                        </p>
                    </div>
                    <div class="flex items-center gap-2 font-label-code-sm">
                        <span class="px-2 py-1 rounded bg-surface-container border border-surface-variant">HTTP/1.1: <strong class="text-on-surface">{h1:N0}</strong></span>
                        <span class="px-2 py-1 rounded bg-surface-container border border-surface-variant">HTTP/2: <strong class="text-primary">{h2:N0}</strong></span>
                        <span class="px-2 py-1 rounded bg-surface-container border border-surface-variant">HTTP/3 (QUIC): <strong class="text-tertiary-container">{h3:N0}</strong> {(h3Enabled ? "✓" : "(off)")}</span>
                    </div>
                </div>

                <div id="replay-output" class="hidden p-space-sm rounded-lg bg-surface-container border border-primary/40 font-label-code-sm text-on-surface"></div>
            """);

        if (traces.Count == 0)
        {
            sb.Append("""
                <div class="p-space-lg rounded-lg bg-surface-container border border-surface-variant text-center text-on-surface-variant font-body-sm">
                    No live request traces captured yet. Send traffic to any hosted Kite site and refresh to inspect OpenTelemetry span waterfalls and replay requests.
                </div>
            """);
        }
        else
        {
            sb.Append("""
                <div class="flex flex-col gap-space-sm">
            """);
            foreach (RequestTraceEntry t in traces.Take(40))
            {
                string statusCls = t.StatusCode switch
                {
                    >= 500 => "text-red-400",
                    >= 400 => "text-amber-300",
                    >= 300 => "text-primary",
                    _ => "text-tertiary-container"
                };
                string replayUrl = $"{t.Scheme}://{t.Host}{t.Path}{t.Query}";
                double maxDur = Math.Max(0.1, t.TotalDurationMs);

                sb.Append($"""
                    <div class="p-space-sm px-space-md rounded-lg bg-surface-container border border-surface-variant flex flex-col gap-2">
                        <div class="flex items-center justify-between flex-wrap gap-2">
                            <div class="flex items-center gap-2 font-label-code-sm">
                                <span class="px-1.5 py-0.5 rounded bg-surface-container-high text-primary font-semibold">{Enc(t.Method)}</span>
                                <span class="font-semibold {statusCls}">{t.StatusCode}</span>
                                <span class="text-on-surface">{Enc(t.Path + t.Query)}</span>
                                <span class="text-on-surface-variant">({Enc(t.Protocol)} • {Enc(t.SiteId ?? "-")} • {t.TotalDurationMs:F2} ms)</span>
                            </div>
                            <div class="flex items-center gap-2">
                                <a href="/?scope=logs&trace={Uri.EscapeDataString(t.TraceId)}" class="px-2 py-0.5 rounded bg-surface-container-high text-primary font-label-code-sm hover:underline">Logs ({Enc(t.TraceId.Length > 8 ? t.TraceId[..8] : t.TraceId)})</a>
                                <button type="button" onclick="replayTrace('{Enc(t.Method)}','{Enc(replayUrl)}')" class="px-2 py-0.5 rounded bg-primary-container text-on-primary-container font-label-code-sm font-semibold hover:opacity-90">↻ Replay</button>
                            </div>
                        </div>
                        <div class="flex flex-col gap-1">
                """);

                foreach (RequestTraceSpan sp in t.Spans)
                {
                    double leftPct = Math.Clamp((sp.StartOffsetMs / maxDur) * 100.0, 0, 95);
                    double widthPct = Math.Clamp((sp.DurationMs / maxDur) * 100.0, 3, 100 - leftPct);
                    string barColor = sp.Category switch
                    {
                        "auth" => "#f59e0b",
                        "cache" => "#10b981",
                        "routing" => "#38bdf8",
                        _ => "#818cf8"
                    };

                    sb.Append($"""
                            <div class="grid grid-cols-12 items-center gap-2 font-label-code-sm">
                                <div class="col-span-3 truncate text-on-surface-variant">{Enc(sp.Name)}</div>
                                <div class="col-span-7 h-3 rounded bg-surface-container-lowest relative overflow-hidden">
                                    <div style="position:absolute;left:{leftPct.ToString("F1", CultureInfo.InvariantCulture)}%;width:{widthPct.ToString("F1", CultureInfo.InvariantCulture)}%;top:0;bottom:0;background:{barColor};border-radius:3px;"></div>
                                </div>
                                <div class="col-span-2 text-right text-on-surface">{sp.DurationMs:F2} ms</div>
                            </div>
                    """);
                }

                sb.Append("""
                        </div>
                    </div>
                """);
            }
            sb.Append("""
                </div>
            """);
        }

        sb.Append("""
                <script>
                async function replayTrace(method, url) {
                    const out = document.getElementById('replay-output');
                    out.classList.remove('hidden');
                    out.textContent = 'Replaying ' + method + ' ' + url + '...';
                    try {
                        const body = new URLSearchParams({ method, url });
                        const resp = await fetch('/api/traces/replay', { method: 'POST', body });
                        const data = await resp.json();
                        out.textContent = data.ok
                            ? 'Replay OK: HTTP ' + data.statusCode + ' (' + data.protocol + ') in ' + data.durationMs + ' ms — ' + (data.bodyPreview || '')
                            : 'Replay failed: ' + (data.error || 'unknown error');
                    } catch (e) {
                        out.textContent = 'Replay error: ' + e;
                    }
                }
                </script>
            </section>
            """);
    }
}
