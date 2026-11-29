using System.Globalization;
using System.Text;
using System.Text.Json;
using Kite.Core.Logging;
using Kite.Core.Models;
using Kite.Core.Serialization;
using Kite.Management.Core;

namespace Kite.Management.Web;

public sealed partial class KiteInMemoryHost
{
    private static void RenderLogStoreExplorerView(
        StringBuilder sb,
        ManagementWorkspaceSnapshot workspace,
        LogQueryResponse logResponse,
        LogQueryRequest filter)
    {
        LogStoreStats stats = logResponse.Stats ?? new LogStoreStats();
        LogStoreEndpointDescriptor? endpoint = workspace.ServerStatus?.LogStore;
        string endpointDisplay = stats.EndpointHttpUrl ?? endpoint?.HttpUrl ?? "(offline — querying disk segments directly)";
        string ingestDisplay = endpoint?.IngestUrl ?? (stats.EndpointHttpUrl is not null ? $"{stats.EndpointHttpUrl}/v1/ingest" : endpointDisplay);
        string otlpDisplay = endpoint?.OtlpLogsUrl ?? (stats.EndpointHttpUrl is not null ? $"{stats.EndpointHttpUrl}/v1/logs" : endpointDisplay);

        string rawSizeStr = FormatBytes(stats.RawBytes);
        string compSizeStr = FormatBytes(stats.CompressedBytes);
        int totalBlocksTouched = logResponse.ScannedBlocks + logResponse.SkippedBlocks;
        double skipPct = totalBlocksTouched > 0 ? (logResponse.SkippedBlocks * 100.0) / totalBlocksTouched : 0.0;

        string initialRecordsJson = JsonSerializer.Serialize(logResponse.Records, LogStoreJsonContext.Default.ListLogRecordView);

        sb.Append($"""
            <div class="flex flex-wrap items-center justify-between gap-space-md pb-space-xs">
                <div class="flex flex-col">
                    <h1 class="font-display-lg text-primary">Log Store Service &amp; Live Explorer</h1>
                    <span class="font-label-code-md text-on-surface-variant">Segmented Binary Storage • ZLib Fastest Block Compression • 512-bit Trigram Bloom Index • OTLP &amp; Stdout Ingest</span>
                </div>
                <div class="flex items-center gap-space-sm font-label-code-sm">
                    <span class="px-2.5 py-1 rounded bg-surface-container border border-surface-variant text-tertiary-container">
                        Service: <strong id="ls-endpoint-label">{Enc(endpointDisplay)}</strong>
                    </span>
                    <button type="button" onclick="toggleLogsTail()" id="ls-tail-btn" class="cyber-btn-secondary px-3 py-1.5 rounded flex items-center gap-1.5">
                        <span id="ls-tail-dot" class="dot-emerald animate-pulse"></span>
                        <span id="ls-tail-text">Live Tail: ON</span>
                    </button>
                </div>
            </div>

            <!-- KPI Cards -->
            <div class="grid grid-cols-1 md:grid-cols-2 lg:grid-cols-4 gap-space-md">
                <div class="obsidian-card p-space-md rounded-xl flex flex-col gap-1">
                    <span class="font-badge-label uppercase text-on-surface-variant">Stored Records</span>
                    <span id="ls-kpi-records" class="font-display-lg text-primary font-bold">{stats.TotalRecords:N0}</span>
                    <span id="ls-kpi-subrecords" class="font-label-code-sm text-on-surface-variant">{stats.ActiveHotRecords} hot • {stats.DroppedRecords} dropped • seq #{stats.LatestSeq}</span>
                </div>
                <div class="obsidian-card p-space-md rounded-xl flex flex-col gap-1">
                    <span class="font-badge-label uppercase text-on-surface-variant">Compressed Footprint</span>
                    <span id="ls-kpi-disk" class="font-display-lg text-secondary font-bold">{Enc(compSizeStr)} <span class="text-sm text-tertiary-container">({stats.CompressionRatio:F2}x)</span></span>
                    <span id="ls-kpi-raw" class="font-label-code-sm text-on-surface-variant">{Enc(rawSizeStr)} raw across {stats.SegmentCount} seg / {stats.BlockCount} blk</span>
                </div>
                <div class="obsidian-card p-space-md rounded-xl flex flex-col gap-1">
                    <span class="font-badge-label uppercase text-on-surface-variant">Index Pruning Speed</span>
                    <span id="ls-kpi-latency" class="font-display-lg text-tertiary-container font-bold">{logResponse.QueryDurationMs:F2} ms</span>
                    <span id="ls-kpi-blocks" class="font-label-code-sm text-on-surface-variant">{logResponse.ScannedBlocks} read / {logResponse.SkippedBlocks} skipped ({skipPct:F0}% pruned)</span>
                </div>
                <div class="obsidian-card p-space-md rounded-xl flex flex-col gap-1">
                    <span class="font-badge-label uppercase text-on-surface-variant">Hosted App Ingestion</span>
                    <span class="font-label-code-md text-primary-container font-semibold truncate" title="{Enc(ingestDisplay)}">POST /v1/ingest (NDJSON)</span>
                    <span class="font-label-code-sm text-on-surface-variant truncate" title="{Enc(otlpDisplay)}">OTLP: POST /v1/logs • Auto Stdout/JSON</span>
                </div>
            </div>

            <!-- Filter Bar -->
            <div class="obsidian-card p-space-md rounded-xl flex flex-wrap items-end gap-space-sm">
                <div class="flex flex-col gap-1 flex-1" style="min-width: 220px;">
                    <label class="font-label-code-sm text-on-surface-variant">Search (3-gram Bloom or key=value)</label>
                    <input id="ls-q" type="text" value="{Enc(filter.Query ?? "")}" placeholder="e.g. NullReferenceException, status=500, timeout..." class="obsidian-input px-2.5 py-1.5 font-label-code-md" onkeydown="handleLogFilterKey(event)" />
                </div>
                <div class="flex flex-col gap-1" style="min-width: 140px;">
                    <label class="font-label-code-sm text-on-surface-variant">App / Site</label>
                    <select id="ls-app" class="obsidian-input px-2 py-1.5 font-label-code-md" onchange="refreshLogQuery(true)">
                        <option value="">All Apps</option>
            """);

        var seenApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (SiteCompositeView s in workspace.Sites)
        {
            if (seenApps.Add(s.Config.Id))
            {
                string sel = string.Equals(filter.App, s.Config.Id, StringComparison.OrdinalIgnoreCase) ? " selected=\"selected\"" : "";
                sb.Append($"""<option value="{Enc(s.Config.Id)}"{sel}>{Enc(s.Config.Id)}</option>""");
            }
        }
        foreach (AppLogCount ac in stats.PerAppCounts)
        {
            if (!string.IsNullOrWhiteSpace(ac.App) && seenApps.Add(ac.App))
            {
                string sel = string.Equals(filter.App, ac.App, StringComparison.OrdinalIgnoreCase) ? " selected=\"selected\"" : "";
                sb.Append($"""<option value="{Enc(ac.App)}"{sel}>{Enc(ac.App)} ({ac.TotalCount})</option>""");
            }
        }

        sb.Append("""
                    </select>
                </div>
                <div class="flex flex-col gap-1" style="min-width: 130px;">
                    <label class="font-label-code-sm text-on-surface-variant">Pool</label>
                    <select id="ls-pool" class="obsidian-input px-2 py-1.5 font-label-code-md" onchange="refreshLogQuery(true)">
                        <option value="">All Pools</option>
            """);
        foreach (PoolCompositeView p in workspace.Pools)
        {
            string sel = string.Equals(filter.Pool, p.Config.Id, StringComparison.OrdinalIgnoreCase) ? " selected=\"selected\"" : "";
            sb.Append($"""<option value="{Enc(p.Config.Id)}"{sel}>{Enc(p.Config.Id)}</option>""");
        }

        string selLevel = filter.MinLevel?.ToString() ?? "";
        sb.Append($"""
                    </select>
                </div>
                <div class="flex flex-col gap-1" style="min-width: 110px;">
                    <label class="font-label-code-sm text-on-surface-variant">Min Level</label>
                    <select id="ls-level" class="obsidian-input px-2 py-1.5 font-label-code-md" onchange="refreshLogQuery(true)">
                        <option value=""{(selLevel == "" ? " selected=\"selected\"" : "")}>ALL</option>
                        <option value="Trace"{(selLevel == "Trace" ? " selected=\"selected\"" : "")}>Trace</option>
                        <option value="Debug"{(selLevel == "Debug" ? " selected=\"selected\"" : "")}>Debug+</option>
                        <option value="Info"{(selLevel == "Info" ? " selected=\"selected\"" : "")}>Info+</option>
                        <option value="Warning"{(selLevel == "Warning" ? " selected=\"selected\"" : "")}>Warning+</option>
                        <option value="Error"{(selLevel == "Error" ? " selected=\"selected\"" : "")}>Error+</option>
                        <option value="Fatal"{(selLevel == "Fatal" ? " selected=\"selected\"" : "")}>Fatal</option>
                    </select>
                </div>
                <div class="flex flex-col gap-1" style="min-width: 110px;">
                    <label class="font-label-code-sm text-on-surface-variant">Window</label>
                    <select id="ls-since" class="obsidian-input px-2 py-1.5 font-label-code-md" onchange="refreshLogQuery(true)">
                        <option value="">All Time</option>
                        <option value="5m">Last 5m</option>
                        <option value="15m">Last 15m</option>
                        <option value="1h">Last 1h</option>
                        <option value="24h">Last 24h</option>
                        <option value="7d">Last 7d</option>
                    </select>
                </div>
                <div class="flex flex-col gap-1" style="min-width: 130px;">
                    <label class="font-label-code-sm text-on-surface-variant">Worker / Trace</label>
                    <input id="ls-worker" type="text" value="{Enc(filter.Worker ?? "")}" placeholder="worker id" class="obsidian-input px-2 py-1.5 font-label-code-md" style="width: 120px;" onkeydown="handleLogFilterKey(event)" />
                </div>
                <input id="ls-trace" type="hidden" value="{Enc(filter.TraceId ?? "")}" />
                <div class="flex items-center gap-space-xs">
                    <button type="button" onclick="refreshLogQuery(true)" class="cyber-btn-primary px-3 py-1.5 rounded font-label-code-md">Query</button>
                    <button type="button" onclick="clearLogFilters()" class="cyber-btn-secondary px-2.5 py-1.5 rounded font-label-code-md">Reset</button>
                </div>
            </div>

            <!-- Log Feed Table -->
            <div class="obsidian-card rounded-xl overflow-hidden flex flex-col">
                <div class="flex items-center justify-between px-space-md py-2 bg-surface-container border-b border-surface-variant font-label-code-sm text-on-surface-variant">
                    <span id="ls-match-summary">Showing {logResponse.Records.Count} record(s) • Cursor seq #{logResponse.NextAfterSeq}</span>
                    <div id="ls-trace-pill-wrap" class="{(string.IsNullOrWhiteSpace(filter.TraceId) ? "hidden" : "flex")} items-center gap-2">
                        <span class="px-2 py-0.5 rounded bg-primary-container/20 text-primary">Trace: <strong id="ls-trace-pill">{Enc(filter.TraceId ?? "")}</strong></span>
                        <button type="button" onclick="clearTraceFilter()" class="text-error hover:underline">✕ Clear trace</button>
                    </div>
                </div>
                <div class="overflow-x-auto bg-surface-container-lowest" style="max-height: 540px; overflow-y: auto;">
                    <table class="w-full text-left border-collapse font-mono font-label-code-sm">
                        <thead class="sticky top-0 bg-surface-container text-on-surface-variant border-b border-surface-variant z-10">
                            <tr>
                                <th class="py-1.5 px-3 w-44">UTC Timestamp</th>
                                <th class="py-1.5 px-2 w-20">Level</th>
                                <th class="py-1.5 px-2 w-40">App / Worker</th>
                                <th class="py-1.5 px-2 w-28">Trace</th>
                                <th class="py-1.5 px-3">Message &amp; Attributes</th>
                            </tr>
                        </thead>
                        <tbody id="ls-rows"></tbody>
                    </table>
                </div>
            </div>

            <script>
                let lsTailEnabled = true;
                let lsRecords = {initialRecordsJson};
                let lsLastSeq = {logResponse.NextAfterSeq.ToString(CultureInfo.InvariantCulture)};
                let lsInFlight = false;
            """);

        sb.Append("""
                function handleLogFilterKey(ev) {
                    if (ev.key === 'Enter') {
                        ev.preventDefault();
                        refreshLogQuery(true);
                    }
                }

                function lsLevelBadge(lvl) {
                    const l = String(lvl || 'Info').toUpperCase();
                    if (l === 'FATAL' || l === 'CRITICAL') return '<span class="px-1.5 py-0.5 rounded bg-error-container text-error font-bold">FTL</span>';
                    if (l === 'ERROR') return '<span class="px-1.5 py-0.5 rounded bg-error-container/70 text-error font-bold">ERR</span>';
                    if (l === 'WARNING' || l === 'WARN') return '<span class="px-1.5 py-0.5 rounded bg-secondary-container/40 text-secondary font-bold">WRN</span>';
                    if (l === 'DEBUG') return '<span class="px-1.5 py-0.5 rounded bg-surface-container-high text-on-surface-variant">DBG</span>';
                    if (l === 'TRACE') return '<span class="px-1.5 py-0.5 rounded bg-surface-container text-on-surface-variant/70">TRC</span>';
                    return '<span class="px-1.5 py-0.5 rounded bg-primary-container/20 text-primary-container">INF</span>';
                }

                function lsFormatTs(iso) {
                    try {
                        const d = new Date(iso);
                        return d.toISOString().replace('T', ' ').replace('Z', '');
                    } catch { return String(iso || ''); }
                }

                function lsEsc(s) {
                    return String(s ?? '').replace(/&/g,'&amp;').replace(/</g,'&lt;').replace(/>/g,'&gt;').replace(/"/g,'&quot;');
                }

                function renderLogRows(animateNewCount) {
                    const tbody = document.getElementById('ls-rows');
                    if (!tbody) return;
                    if (!lsRecords || lsRecords.length === 0) {
                        tbody.innerHTML = '<tr><td colspan="5" class="py-6 px-4 text-center text-on-surface-variant">No log records matched current filter. Hosted apps can log via stdout/stderr, POST /v1/ingest (NDJSON), or POST /v1/logs (OTLP).</td></tr>';
                        return;
                    }
                    const animLimit = Number(animateNewCount || 0);
                    let html = '';
                    for (let i = 0; i < lsRecords.length; i++) {
                        const r = lsRecords[i];
                        const isErr = r.level === 'Error' || r.level === 'Fatal';
                        const animCls = i < animLimit ? ' kite-row-enter' : '';
                        const rowCls = (isErr ? 'bg-error-container/10 hover:bg-error-container/20 border-b border-surface-variant/40' : 'hover:bg-surface-container/60 border-b border-surface-variant/30') + animCls;
                        let attrHtml = '';
                        if (r.attributes) {
                            const entries = Object.entries(r.attributes);
                            if (entries.length > 0) {
                                attrHtml = '<div class="flex flex-wrap gap-1 mt-1">' + entries.map(kv => `<span class="px-1.5 py-0.5 rounded bg-surface-container text-on-surface-variant">${lsEsc(kv[0])}=<strong class="text-on-surface">${lsEsc(kv[1])}</strong></span>`).join('') + '</div>';
                            }
                        }
                        const traceHtml = r.traceId
                            ? `<button type="button" onclick="filterByTrace('${lsEsc(r.traceId)}')" class="text-primary hover:underline truncate max-w-28" title="${lsEsc(r.traceId)}">${lsEsc(r.traceId.slice(0, 12))}</button>`
                            : '<span class="text-on-surface-variant/40">-</span>';
                        html += `<tr class="${rowCls}" data-filterable>
                            <td class="py-1.5 px-3 text-on-surface-variant whitespace-nowrap">${lsEsc(lsFormatTs(r.timestampUtc))}</td>
                            <td class="py-1.5 px-2 whitespace-nowrap">${lsLevelBadge(r.level)} <span class="text-on-surface-variant/60">${lsEsc(r.stream)}</span></td>
                            <td class="py-1.5 px-2 whitespace-nowrap"><span class="text-primary font-semibold">${lsEsc(r.app)}</span> <span class="text-on-surface-variant">${lsEsc(r.worker)}</span></td>
                            <td class="py-1.5 px-2 whitespace-nowrap">${traceHtml}</td>
                            <td class="py-1.5 px-3 text-on-surface break-all">${lsEsc(r.message)}${attrHtml}</td>
                        </tr>`;
                    }
                    tbody.innerHTML = html;
                }

                function filterByTrace(tid) {
                    document.getElementById('ls-trace').value = tid;
                    document.getElementById('ls-trace-pill').innerText = tid;
                    document.getElementById('ls-trace-pill-wrap').classList.remove('hidden');
                    document.getElementById('ls-trace-pill-wrap').classList.add('flex');
                    refreshLogQuery(true);
                }

                function clearTraceFilter() {
                    document.getElementById('ls-trace').value = '';
                    document.getElementById('ls-trace-pill-wrap').classList.add('hidden');
                    document.getElementById('ls-trace-pill-wrap').classList.remove('flex');
                    refreshLogQuery(true);
                }

                function clearLogFilters() {
                    document.getElementById('ls-q').value = '';
                    document.getElementById('ls-app').value = '';
                    document.getElementById('ls-pool').value = '';
                    document.getElementById('ls-level').value = '';
                    document.getElementById('ls-since').value = '';
                    document.getElementById('ls-worker').value = '';
                    clearTraceFilter();
                }

                function buildLogQueryParams(incremental) {
                    const p = new URLSearchParams();
                    const q = document.getElementById('ls-q').value.trim();
                    const app = document.getElementById('ls-app').value;
                    const pool = document.getElementById('ls-pool').value;
                    const lvl = document.getElementById('ls-level').value;
                    const since = document.getElementById('ls-since').value;
                    const worker = document.getElementById('ls-worker').value.trim();
                    const trace = document.getElementById('ls-trace').value.trim();
                    if (q) p.set('q', q);
                    if (app) p.set('app', app);
                    if (pool) p.set('pool', pool);
                    if (lvl) p.set('minLevel', lvl);
                    if (since) p.set('since', since);
                    if (worker) p.set('worker', worker);
                    if (trace) p.set('traceId', trace);
                    if (incremental && lsLastSeq > 0) {
                        p.set('afterSeq', String(lsLastSeq));
                        p.set('order', 'asc');
                        p.set('limit', '200');
                    } else {
                        p.set('limit', '200');
                        p.set('order', 'desc');
                    }
                    return p.toString();
                }

                function lsFormatBytes(b) {
                    if (b < 1024) return b + ' B';
                    if (b < 1024 * 1024) return (b / 1024).toFixed(1) + ' KB';
                    return (b / (1024 * 1024)).toFixed(2) + ' MB';
                }

                function lsPulseKpi(id, nextText) {
                    const el = document.getElementById(id);
                    if (!el || el.innerText === nextText) return;
                    el.innerText = nextText;
                    el.classList.remove('kpi-tick');
                    void el.offsetWidth;
                    el.classList.add('kpi-tick');
                }

                function updateLogStatsDom(data) {
                    if (!data) return;
                    const s = data.stats;
                    if (s) {
                        lsPulseKpi('ls-kpi-records', Number(s.totalRecords || 0).toLocaleString());
                        document.getElementById('ls-kpi-subrecords').innerText = `${s.activeHotRecords || 0} hot • ${s.droppedRecords || 0} dropped • seq #${s.latestSeq || 0}`;
                        document.getElementById('ls-kpi-disk').innerHTML = `${lsFormatBytes(s.compressedBytes || 0)} <span class="text-sm text-tertiary-container">(${Number(s.compressionRatio || 1).toFixed(2)}x)</span>`;
                        document.getElementById('ls-kpi-raw').innerText = `${lsFormatBytes(s.rawBytes || 0)} raw across ${s.segmentCount || 0} seg / ${s.blockCount || 0} blk`;
                    }
                    const touched = (data.scannedBlocks || 0) + (data.skippedBlocks || 0);
                    const pct = touched > 0 ? ((data.skippedBlocks || 0) * 100 / touched).toFixed(0) : '0';
                    lsPulseKpi('ls-kpi-latency', `${Number(data.queryDurationMs || 0).toFixed(2)} ms`);
                    document.getElementById('ls-kpi-blocks').innerText = `${data.scannedBlocks || 0} read / ${data.skippedBlocks || 0} skipped (${pct}% pruned)`;
                    document.getElementById('ls-match-summary').innerText = `Showing ${lsRecords.length} record(s) • Cursor seq #${lsLastSeq}`;
                }

                async function refreshLogQuery(fullReset) {
                    if (lsInFlight) return;
                    lsInFlight = true;
                    try {
                        const qs = buildLogQueryParams(!fullReset);
                        const resp = await fetch('/api/logs/query?' + qs);
                        if (!resp.ok) return;
                        const data = await resp.json();
                        let animateNewCount = 0;
                        if (fullReset) {
                            lsRecords = data.records || [];
                            if (data.nextAfterSeq > 0) lsLastSeq = data.nextAfterSeq;
                            animateNewCount = Math.min(lsRecords.length, 15);
                        } else {
                            const incoming = data.records || [];
                            if (incoming.length > 0) {
                                for (let i = 0; i < incoming.length; i++) {
                                    lsRecords.unshift(incoming[i]);
                                    if (incoming[i].seq > lsLastSeq) lsLastSeq = incoming[i].seq;
                                }
                                if (lsRecords.length > 500) lsRecords.length = 500;
                                animateNewCount = incoming.length;
                            }
                        }
                        if (fullReset || animateNewCount > 0) {
                            renderLogRows(animateNewCount);
                        }
                        updateLogStatsDom(data);
                    } catch {
                    } finally {
                        lsInFlight = false;
                    }
                }

                function toggleLogsTail() {
                    lsTailEnabled = !lsTailEnabled;
                    document.getElementById('ls-tail-text').innerText = lsTailEnabled ? 'Live Tail: ON' : 'Live Tail: PAUSED';
                    const dot = document.getElementById('ls-tail-dot');
                    dot.className = lsTailEnabled ? 'dot-emerald animate-pulse' : 'dot-crimson';
                }

                renderLogRows(12);
                setInterval(() => { if (lsTailEnabled) refreshLogQuery(false); }, 1000);
            </script>
            """);
    }
}
