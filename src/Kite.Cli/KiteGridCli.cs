using System.Text;
using System.Text.Json;
using Kite.Core.Models;
using Kite.Core.Storage;
using Kite.Grid;
using Kite.Management.Core;
using Spectre.Console;

namespace Kite.Cli;

/// <summary>
/// <c>kite grid</c> CLI subcommands powered by <c>Spectre.Console</c> for opting into Kite Grid,
/// running a self-hosted Coordinator, deploying/signing Wasm HTTP workers, inspecting live nodes,
/// and locally testing Wasm workers in the sandbox.
/// </summary>
public static class KiteGridCli
{
    public static async Task<int> ExecuteAsync(
        string[] args,
        KiteHomeLayout layout,
        IAnsiConsole outConsole,
        IAnsiConsole errConsole,
        CancellationToken ct)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage(outConsole);
            return 0;
        }

        string action = args[0].Trim().ToLowerInvariant();
        return action switch
        {
            "enable" => await EnableAsync(args, layout, outConsole, errConsole, ct).ConfigureAwait(false),
            "disable" => await DisableAsync(layout, outConsole, ct).ConfigureAwait(false),
            "status" => await StatusAsync(layout, outConsole, ct).ConfigureAwait(false),
            "coordinator" => await RunCoordinatorAsync(args, layout, outConsole, ct).ConfigureAwait(false),
            "deploy" => await DeployAsync(args, outConsole, errConsole, ct).ConfigureAwait(false),
            "map" => await MapBatchAsync(args, layout, outConsole, errConsole, ct).ConfigureAwait(false),
            "new" => await ScaffoldWorkerAsync(args, outConsole, errConsole, ct).ConfigureAwait(false),
            "nodes" => await ListNodesAsync(args, layout, outConsole, errConsole, ct).ConfigureAwait(false),
            "test" => await TestLocalWorkerAsync(args, outConsole, errConsole, ct).ConfigureAwait(false),
            "keygen" => await KeygenAsync(args, outConsole, ct).ConfigureAwait(false),
            _ => UnknownAction(args[0], outConsole, errConsole)
        };
    }

    private static int UnknownAction(string action, IAnsiConsole outConsole, IAnsiConsole errConsole)
    {
        KiteConsole.WriteError(errConsole, $"Unknown grid subcommand '{action}'.");
        PrintUsage(outConsole);
        return 1;
    }

    internal static void PrintUsage(IAnsiConsole console)
    {
        KiteConsole.WriteBanner(
            console,
            "Kite Grid — Distributed Sandboxed Wasm HTTP Compute",
            "Usage: kite grid <subcommand> [options]");

        static string Cmd(string name, string? opt = null) =>
            string.IsNullOrWhiteSpace(opt)
                ? $"[bold cyan1]{KiteConsole.Esc(name)}[/]"
                : $"[bold cyan1]{KiteConsole.Esc(name)}[/] [grey]{KiteConsole.Esc(opt)}[/]";

        Table tbl = KiteConsole.CreateTable("Subcommand", "Description");
        tbl.AddRow(Cmd("enable", "--coordinator <url> [--fallback <url>] [--region <r>] [--max-jobs 4] [--max-mem-mb 16] [--timeout-ms 250] [--token <t>] [--trust-key <pub>] [--identity-key <pem>] [--allow-kv] [--allow-unsigned]"),
            "Opt in this Kite instance to contribute sandboxed Wasm HTTP compute");
        tbl.AddRow(Cmd("disable", "[--home <path>]"),
            "Opt out and disconnect this Kite instance from the Grid");
        tbl.AddRow(Cmd("status", "[--home <path>]"),
            "Show local Grid contributor config and live telemetry");
        tbl.AddRow(Cmd("coordinator", "[--port 8480] [--host 127.0.0.1] [--token <secret>] [--job-timeout-ms 5000] [--pin-node <pub>] [--home <path>]"),
            "Run a self-hosted Kite Grid Coordinator (HTTP ingress + WebSocket broker)");
        tbl.AddRow(Cmd("deploy", "<worker.wasm> --name <slug> --coordinator <url> [--token <t>] [--sign-key <pem>]"),
            "Upload (and sign with ECDSA-P384 + ML-DSA-87) a Wasm HTTP worker to a Coordinator");
        tbl.AddRow(Cmd("map", "<slug> --inputs <batch.json> [--coordinator <url>] [--token <t>] [--region <r>] [--parallel 16]"),
            "Fan out a batch of HTTP compute jobs across all healthy Grid nodes");
        tbl.AddRow(Cmd("new", "<name> [--lang rust|go|ts] [--out <dir>]"),
            "Scaffold a new Wasm HTTP worker project using Kite's zero-dependency SDK");
        tbl.AddRow(Cmd("nodes", "[--coordinator <url>] [--token <t>]"),
            "List live connected contributor nodes on a Coordinator");
        tbl.AddRow(Cmd("test", "<worker.wasm> [METHOD] [PATH] [--body <text>] [--max-fuel <n>] [--max-mem-mb <n>] [--timeout-ms <n>]"),
            "Execute a .wasm HTTP worker locally inside the exact Wasmtime sandbox");
        tbl.AddRow(Cmd("keygen", "[--out <dir>] [--kem]"),
            "Generate a post-quantum ECDSA-P384 + ML-DSA-87 signing (or --kem P-384 + ML-KEM-1024) keypair");
        console.Write(tbl);
    }

    private static async Task<int> EnableAsync(
        string[] args,
        KiteHomeLayout layout,
        IAnsiConsole outConsole,
        IAnsiConsole errConsole,
        CancellationToken ct)
    {
        string? coordinator = KiteCliRunner.ReadOption(args, "--coordinator");
        if (string.IsNullOrWhiteSpace(coordinator))
        {
            KiteConsole.WriteError(errConsole, "Missing required option '--coordinator <ws(s)://host:port/__kite/grid/ws>'.");
            return 1;
        }

        string? token = KiteCliRunner.ReadOption(args, "--token");
        string? region = KiteCliRunner.ReadOption(args, "--region");
        string? nodeId = KiteCliRunner.ReadOption(args, "--node-id");
        string? trustKey = KiteCliRunner.ReadOption(args, "--trust-key");
        string? fallbackCoordinator = KiteCliRunner.ReadOption(args, "--fallback");
        string? identityKeyPath = KiteCliRunner.ReadOption(args, "--identity-key");
        bool allowUnsigned = args.Any(static a => a.Equals("--allow-unsigned", StringComparison.OrdinalIgnoreCase));
        bool allowKv = args.Any(static a => a.Equals("--allow-kv", StringComparison.OrdinalIgnoreCase));

        int? maxJobs = int.TryParse(KiteCliRunner.ReadOption(args, "--max-jobs"), out int mj) ? mj : null;
        int? maxMem = int.TryParse(KiteCliRunner.ReadOption(args, "--max-mem-mb"), out int mm) ? mm : null;
        ulong? maxFuel = ulong.TryParse(KiteCliRunner.ReadOption(args, "--max-fuel"), out ulong mf) ? mf : null;
        int? timeoutMs = int.TryParse(KiteCliRunner.ReadOption(args, "--timeout-ms"), out int tm) ? tm : null;
        double? pauseRps = double.TryParse(KiteCliRunner.ReadOption(args, "--pause-rps"), out double pr) ? pr : null;

        string normalizedWs = KiteGridNodeAgent.NormalizeWebSocketUri(coordinator).ToString();
        string? identityPem = null;
        if (!string.IsNullOrWhiteSpace(identityKeyPath))
        {
            if (!File.Exists(identityKeyPath))
            {
                KiteConsole.WriteError(errConsole, $"Identity key file not found: '{identityKeyPath}'.");
                return 1;
            }
            identityPem = await File.ReadAllTextAsync(identityKeyPath, ct).ConfigureAwait(false);
        }

        string? resolvedTrustKey = null;
        if (!string.IsNullOrWhiteSpace(trustKey))
        {
            resolvedTrustKey = File.Exists(trustKey.Trim())
                ? (await File.ReadAllTextAsync(trustKey.Trim(), ct).ConfigureAwait(false)).Trim()
                : trustKey.Trim();
        }

        var svc = new KiteManagementService(layout);
        await svc.EnsureDefaultWorkspaceSeededAsync(ct).ConfigureAwait(false);
        await svc.MutateServerConfigAsync(srv =>
        {
            srv.Grid.Enabled = true;
            srv.Grid.CoordinatorUrl = normalizedWs;
            if (!string.IsNullOrWhiteSpace(fallbackCoordinator))
            {
                string fbWs = KiteGridNodeAgent.NormalizeWebSocketUri(fallbackCoordinator).ToString();
                if (!srv.Grid.FallbackCoordinatorUrls.Contains(fbWs, StringComparer.OrdinalIgnoreCase))
                {
                    srv.Grid.FallbackCoordinatorUrls.Add(fbWs);
                }
            }
            if (token is not null) srv.Grid.JoinToken = string.IsNullOrWhiteSpace(token) ? null : token.Trim();
            if (!string.IsNullOrWhiteSpace(region)) srv.Grid.Region = region.Trim();
            if (!string.IsNullOrWhiteSpace(nodeId)) srv.Grid.NodeId = nodeId.Trim();
            if (identityPem is not null) srv.Grid.NodeIdentityPrivateKeyPem = identityPem;
            if (maxJobs.HasValue) srv.Grid.MaxConcurrentJobs = Math.Clamp(maxJobs.Value, 1, 64);
            if (maxMem.HasValue) srv.Grid.MaxMemoryMbPerJob = Math.Clamp(maxMem.Value, 1, 256);
            if (maxFuel.HasValue) srv.Grid.MaxFuelPerJob = Math.Max(10_000UL, maxFuel.Value);
            if (timeoutMs.HasValue) srv.Grid.MaxExecutionMs = Math.Clamp(timeoutMs.Value, 20, 300_000);
            if (pauseRps.HasValue) srv.Grid.PauseAboveLocalRps = Math.Max(0, pauseRps.Value);
            if (allowUnsigned) srv.Grid.RequireSignedModules = false;
            if (allowKv) srv.Grid.Capabilities.AllowEphemeralKv = true;
            if (!string.IsNullOrWhiteSpace(resolvedTrustKey))
            {
                srv.Grid.RequireSignedModules = true;
                if (!srv.Grid.TrustedSigningPublicKeys.Contains(resolvedTrustKey, StringComparer.Ordinal))
                {
                    srv.Grid.TrustedSigningPublicKeys.Add(resolvedTrustKey);
                }
            }
        }, ct).ConfigureAwait(false);

        ManagementWorkspaceSnapshot snap = await svc.GetWorkspaceSnapshotAsync(ct).ConfigureAwait(false);
        GridConfig g = snap.ServerConfig.Grid;

        Table tbl = KiteConsole.CreateKeyValueTable("Setting", "Configured Value");
        tbl.AddRow("[bold]Status[/]", "[bold springgreen2]Enabled (Opt-In)[/]");
        tbl.AddRow("[bold]Coordinator[/]", $"[cyan1]{KiteConsole.Esc(g.CoordinatorUrl)}[/]");
        tbl.AddRow("[bold]Region[/]", KiteConsole.Esc(g.Region));
        tbl.AddRow("[bold]Sandbox Limits[/]", $"{g.MaxConcurrentJobs} jobs | {g.MaxMemoryMbPerJob} MB RAM | {g.MaxFuelPerJob:N0} fuel | {g.MaxExecutionMs} ms");
        tbl.AddRow("[bold]Auto-Yield[/]", $"Pause Grid jobs above {g.PauseAboveLocalRps:F0} local req/s");
        tbl.AddRow("[bold]Module Trust[/]", g.RequireSignedModules
            ? $"[springgreen2]Signed modules required[/] ({g.TrustedSigningPublicKeys.Count} trusted key(s))"
            : "[gold1]Unsigned modules allowed[/]");
        KiteConsole.WritePanel(outConsole, "Kite Grid Contributor Enabled", tbl, KiteConsole.BrandSuccess);
        return 0;
    }

    private static async Task<int> DisableAsync(KiteHomeLayout layout, IAnsiConsole outConsole, CancellationToken ct)
    {
        var svc = new KiteManagementService(layout);
        await svc.EnsureDefaultWorkspaceSeededAsync(ct).ConfigureAwait(false);
        await svc.MutateServerConfigAsync(srv => srv.Grid.Enabled = false, ct).ConfigureAwait(false);
        KiteConsole.WriteSuccess(outConsole, $"Kite Grid contributor disabled in {layout.ServerConfigPath}.");
        return 0;
    }

    private static async Task<int> StatusAsync(KiteHomeLayout layout, IAnsiConsole outConsole, CancellationToken ct)
    {
        var svc = new KiteManagementService(layout);
        ManagementWorkspaceSnapshot snap = await svc.GetWorkspaceSnapshotAsync(ct).ConfigureAwait(false);
        GridConfig cfg = snap.ServerConfig.Grid;

        var (live, _) = await AtomicJsonStore.ReadWithHashAsync(
            layout.GridStatusPath,
            GridJsonContext.Default.GridNodeLocalStatus,
            ct).ConfigureAwait(false);

        bool connected = live is not null && live.Connected && snap.IsServerOnline;
        Table tbl = KiteConsole.CreateKeyValueTable("Grid Property", "Value");
        tbl.AddRow("[bold]Opt-In Enabled[/]", cfg.Enabled ? "[springgreen2]Yes[/]" : "[grey]No (disabled by default)[/]");
        tbl.AddRow("[bold]Connection[/]", KiteConsole.StateBadge(connected, "CONNECTED", "DISCONNECTED"));
        tbl.AddRow("[bold]Coordinator[/]", KiteConsole.Esc(cfg.CoordinatorUrl ?? "(not configured)"));
        tbl.AddRow("[bold]Region[/]", KiteConsole.Esc(cfg.Region));
        tbl.AddRow("[bold]Sandbox Caps[/]", $"{cfg.MaxConcurrentJobs} jobs | {cfg.MaxMemoryMbPerJob} MB | {cfg.MaxFuelPerJob:N0} fuel | {cfg.MaxExecutionMs} ms");
        tbl.AddRow("[bold]Signing Policy[/]", cfg.RequireSignedModules ? $"[springgreen2]Signed Only ({GridCrypto.SigningAlgorithmSuite})[/]" : "[gold1]Allow Unsigned[/]");
        tbl.AddRow("[bold]Transport Crypto[/]", $"[cyan1]{GridCrypto.KemAlgorithmSuite}[/]");

        if (live is not null)
        {
            tbl.AddRow("[bold]Node ID[/]", $"[cyan1]{KiteConsole.Esc(live.NodeId)}[/]");
            tbl.AddRow("[bold]Jobs Served / Failed[/]", $"[springgreen2]{live.TotalJobsServed:N0}[/] / {(live.TotalJobsFailed > 0 ? $"[red1]{live.TotalJobsFailed:N0}[/]" : "0")}");
            tbl.AddRow("[bold]Total Fuel Consumed[/]", $"{live.TotalFuelConsumed:N0}");
            tbl.AddRow("[bold]Cached Wasm Modules[/]", live.CachedModuleCount.ToString());
            if (live.PausedForLocalLoad)
            {
                tbl.AddRow("[bold gold1]Local Load Pause[/]", "[yellow]Paused (yielding to local site traffic)[/]");
            }
            if (!string.IsNullOrWhiteSpace(live.LastError))
            {
                tbl.AddRow("[bold red1]Last Error[/]", $"[red]{KiteConsole.Esc(live.LastError)}[/]");
            }
        }

        KiteConsole.WritePanel(outConsole, "Kite Grid Node Status", tbl, connected ? KiteConsole.BrandSuccess : KiteConsole.BrandPrimary);
        return 0;
    }

    private static async Task<int> RunCoordinatorAsync(string[] args, KiteHomeLayout layout, IAnsiConsole outConsole, CancellationToken ct)
    {
        int port = int.TryParse(KiteCliRunner.ReadOption(args, "--port"), out int p) ? Math.Clamp(p, 0, 65535) : 8480;
        string host = KiteCliRunner.ReadOption(args, "--host")?.Trim() is { Length: > 0 } h ? h : "127.0.0.1";
        string? token = KiteCliRunner.ReadOption(args, "--token");
        int jobTimeoutMs = int.TryParse(KiteCliRunner.ReadOption(args, "--job-timeout-ms"), out int jt) ? Math.Clamp(jt, 250, 600_000) : 5_000;
        string? pinNodeOpt = KiteCliRunner.ReadOption(args, "--pin-node");
        List<string>? pinnedKeys = null;
        if (!string.IsNullOrWhiteSpace(pinNodeOpt))
        {
            string val = File.Exists(pinNodeOpt.Trim())
                ? (await File.ReadAllTextAsync(pinNodeOpt.Trim(), ct).ConfigureAwait(false)).Trim()
                : pinNodeOpt.Trim();
            pinnedKeys = [val];
        }

        var opts = new KiteGridCoordinatorOptions(
            Port: port,
            ListenHost: host,
            JoinToken: string.IsNullOrWhiteSpace(token) ? null : token.Trim(),
            StorageDirectory: layout.GridModulesDirectory,
            JobTimeoutMs: jobTimeoutMs,
            PinnedNodePublicKeys: pinnedKeys);

        await using var coordinator = new KiteGridCoordinator(opts);
        await coordinator.StartAsync(ct).ConfigureAwait(false);

        Table tbl = KiteConsole.CreateKeyValueTable("Endpoint", "Value");
        tbl.AddRow("[bold]HTTP Ingress / UI[/]", $"[bold springgreen2]{KiteConsole.Esc(coordinator.ListeningUrl)}[/]");
        tbl.AddRow("[bold]Node WebSocket[/]", $"[cyan1]{KiteConsole.Esc(coordinator.WebSocketUrl)}[/]");
        tbl.AddRow("[bold]Module Storage[/]", KiteConsole.Esc(layout.GridModulesDirectory));
        tbl.AddRow("[bold]Join Token Auth[/]", string.IsNullOrWhiteSpace(opts.JoinToken) ? "[gold1]Open (no token)[/]" : "[springgreen2]Required (X-Kite-Grid-Token)[/]");
        tbl.AddRow("[bold]Transport Crypto[/]", $"[cyan1]{GridCrypto.KemAlgorithmSuite}[/]");
        tbl.AddRow("[bold]Plugin Signing[/]", $"[cyan1]{GridCrypto.SigningAlgorithmSuite}[/]");
        KiteConsole.WritePanel(outConsole, "Kite Grid Coordinator Online", tbl, KiteConsole.BrandSuccess);
        outConsole.MarkupLine("[grey]Press Ctrl+C or SIGTERM to stop.[/]");

        try
        {
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        return 0;
    }

    private static async Task<int> DeployAsync(string[] args, IAnsiConsole outConsole, IAnsiConsole errConsole, CancellationToken ct)
    {
        string? wasmPath = args.Skip(1).FirstOrDefault(static a => !a.StartsWith('-'));
        string? slug = KiteCliRunner.ReadOption(args, "--name") ?? KiteCliRunner.ReadOption(args, "--slug");
        string? coordinator = KiteCliRunner.ReadOption(args, "--coordinator");
        string? token = KiteCliRunner.ReadOption(args, "--token");
        string? signKeyPath = KiteCliRunner.ReadOption(args, "--sign-key");

        if (string.IsNullOrWhiteSpace(wasmPath) || !File.Exists(wasmPath) ||
            string.IsNullOrWhiteSpace(slug) || string.IsNullOrWhiteSpace(coordinator))
        {
            KiteConsole.WriteError(errConsole, "Usage: kite grid deploy <worker.wasm> --name <slug> --coordinator <url> [--token <t>] [--sign-key <key.pem>]");
            return 1;
        }

        byte[] wasmBytes = await File.ReadAllBytesAsync(wasmPath, ct).ConfigureAwait(false);
        string? sigB64 = null;
        string? pubB64 = null;
        if (!string.IsNullOrWhiteSpace(signKeyPath))
        {
            if (!File.Exists(signKeyPath))
            {
                KiteConsole.WriteError(errConsole, $"Signing key file not found: '{signKeyPath}'.");
                return 1;
            }
            string pem = await File.ReadAllTextAsync(signKeyPath, ct).ConfigureAwait(false);
            (sigB64, pubB64) = GridCrypto.SignModule(wasmBytes, pem);
        }

        Uri baseHttp = ToCoordinatorHttpBase(coordinator);
        string uploadUrl = $"{baseHttp.ToString().TrimEnd('/')}/__kite/grid/modules?name={Uri.EscapeDataString(slug.Trim())}";

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        using var req = new HttpRequestMessage(HttpMethod.Post, uploadUrl)
        {
            Content = new ByteArrayContent(wasmBytes)
        };
        req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/wasm");
        if (!string.IsNullOrWhiteSpace(token))
        {
            req.Headers.Add("X-Kite-Grid-Token", token.Trim());
        }
        if (sigB64 is not null && pubB64 is not null)
        {
            req.Headers.Add("X-Kite-Grid-Signature", sigB64);
            req.Headers.Add("X-Kite-Grid-PublicKey", pubB64);
        }

        using HttpResponseMessage resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            KiteConsole.WriteError(errConsole, $"Deploy failed ({(int)resp.StatusCode}): {body}");
            return 1;
        }

        GridModuleInfo? info = JsonSerializer.Deserialize(body, GridJsonContext.Default.GridModuleInfo);
        Table tbl = KiteConsole.CreateKeyValueTable("Deployed Worker", "Value");
        tbl.AddRow("[bold]Slug URL[/]", $"[bold springgreen2]{KiteConsole.Esc($"{baseHttp.ToString().TrimEnd('/')}/{info?.Slug ?? slug}")}[/]");
        tbl.AddRow("[bold]SHA-256[/]", $"[cyan1]{KiteConsole.Esc(info?.Sha256)}[/]");
        tbl.AddRow("[bold]Size[/]", $"{(info?.SizeBytes ?? wasmBytes.Length):N0} bytes");
        tbl.AddRow("[bold]Signature[/]", sigB64 is not null ? $"[springgreen2]Signed ({GridCrypto.SigningAlgorithmSuite})[/]" : "[grey]Unsigned[/]");
        KiteConsole.WritePanel(outConsole, "Deployed Kite Grid Wasm Worker", tbl, KiteConsole.BrandSuccess);
        return 0;
    }

    private static async Task<int> ListNodesAsync(
        string[] args,
        KiteHomeLayout layout,
        IAnsiConsole outConsole,
        IAnsiConsole errConsole,
        CancellationToken ct)
    {
        string? coordinator = KiteCliRunner.ReadOption(args, "--coordinator");
        string? token = KiteCliRunner.ReadOption(args, "--token");
        if (string.IsNullOrWhiteSpace(coordinator))
        {
            var svc = new KiteManagementService(layout);
            ManagementWorkspaceSnapshot snap = await svc.GetWorkspaceSnapshotAsync(ct).ConfigureAwait(false);
            coordinator = snap.ServerConfig.Grid.CoordinatorUrl;
            token ??= snap.ServerConfig.Grid.JoinToken;
        }

        if (string.IsNullOrWhiteSpace(coordinator))
        {
            KiteConsole.WriteError(errConsole, "Specify '--coordinator <url>' or enable Kite Grid in server.json first.");
            return 1;
        }

        Uri baseHttp = ToCoordinatorHttpBase(coordinator);
        string nodesUrl = $"{baseHttp.ToString().TrimEnd('/')}/__kite/grid/nodes";
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        using var req = new HttpRequestMessage(HttpMethod.Get, nodesUrl);
        if (!string.IsNullOrWhiteSpace(token))
        {
            req.Headers.Add("X-Kite-Grid-Token", token.Trim());
        }

        using HttpResponseMessage resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            KiteConsole.WriteError(errConsole, $"Failed to query coordinator ({(int)resp.StatusCode}): {body}");
            return 1;
        }

        List<GridNodeInfo> nodes = JsonSerializer.Deserialize(body, GridJsonContext.Default.ListGridNodeInfo) ?? [];
        KiteConsole.WriteBanner(outConsole, $"Kite Grid Contributor Nodes ({nodes.Count})", baseHttp.ToString().TrimEnd('/'));

        if (nodes.Count == 0)
        {
            KiteConsole.WriteInfo(outConsole, "No contributor nodes connected.");
            return 0;
        }

        Table tbl = KiteConsole.CreateTable("Node ID", "Region", "State", "Crypto", "Active / Max", "Served", "Cached Wasm");
        foreach (GridNodeInfo n in nodes)
        {
            string stateBadge = n.PausedForLocalLoad
                ? "[bold gold1]⏸ PAUSED[/]"
                : "[bold springgreen2]● READY[/]";
            tbl.AddRow(
                $"[bold cyan1]{KiteConsole.Esc(n.NodeId)}[/]",
                KiteConsole.Esc(n.Region),
                stateBadge,
                $"[grey]{KiteConsole.Esc(n.CryptoSuite)}[/]",
                $"{n.ActiveJobs}/{n.MaxConcurrentJobs}",
                $"{n.TotalJobsServed:N0}",
                n.CachedModules.Count.ToString());
        }
        outConsole.Write(tbl);
        return 0;
    }

    private static async Task<int> TestLocalWorkerAsync(
        string[] args,
        IAnsiConsole outConsole,
        IAnsiConsole errConsole,
        CancellationToken ct)
    {
        List<string> positional = [];
        for (int i = 1; i < args.Length; i++)
        {
            if (args[i].StartsWith('-'))
            {
                i++; // skip option value
                continue;
            }
            positional.Add(args[i]);
        }

        if (positional.Count == 0 || !File.Exists(positional[0]))
        {
            KiteConsole.WriteError(errConsole, "Usage: kite grid test <worker.wasm> [METHOD] [PATH] [--body <text>] [--max-fuel <n>] [--max-mem-mb <n>] [--timeout-ms <n>]");
            return 1;
        }

        string wasmPath = positional[0];
        string method = positional.Count >= 2 ? positional[1].ToUpperInvariant() : "GET";
        string rawPath = positional.Count >= 3 ? positional[2] : "/";
        string pathOnly = rawPath;
        string query = "";
        int qIdx = rawPath.IndexOf('?');
        if (qIdx >= 0)
        {
            pathOnly = rawPath[..qIdx];
            query = rawPath[qIdx..];
        }

        string? bodyText = KiteCliRunner.ReadOption(args, "--body");
        int maxMem = int.TryParse(KiteCliRunner.ReadOption(args, "--max-mem-mb"), out int mm) ? mm : 16;
        ulong maxFuel = ulong.TryParse(KiteCliRunner.ReadOption(args, "--max-fuel"), out ulong mf) ? mf : 10_000_000UL;
        int timeoutMs = int.TryParse(KiteCliRunner.ReadOption(args, "--timeout-ms"), out int tm) ? tm : 250;

        byte[] wasmBytes = await File.ReadAllBytesAsync(wasmPath, ct).ConfigureAwait(false);
        using var runtime = new GridWasmRuntime();
        string sha = runtime.LoadAndCacheModule(wasmBytes);

        var req = new GridHttpRequest
        {
            Method = method,
            Path = pathOnly,
            Query = query,
            BodyBase64 = string.IsNullOrEmpty(bodyText) ? null : Convert.ToBase64String(Encoding.UTF8.GetBytes(bodyText))
        };

        GridExecutionResult result = runtime.ExecuteHttp(sha, req, new GridSandboxLimits(maxMem, maxFuel, timeoutMs));

        Table tbl = KiteConsole.CreateKeyValueTable("Sandbox Telemetry", "Result");
        tbl.AddRow("[bold]Module SHA-256[/]", $"[cyan1]{sha[..16]}...[/]");
        tbl.AddRow("[bold]ABI[/]", KiteConsole.Esc(result.AbiUsed));
        tbl.AddRow("[bold]HTTP Status[/]", result.Succeeded ? $"[bold springgreen2]{result.Response.Status}[/]" : $"[bold red1]{result.Response.Status}[/]");
        tbl.AddRow("[bold]Duration / Fuel[/]", $"{result.DurationMs:F2} ms | {result.FuelConsumed:N0} fuel");
        if (!result.Succeeded)
        {
            tbl.AddRow("[bold red1]Sandbox Error[/]", $"[red]{KiteConsole.Esc(result.Error)}[/]");
        }
        else
        {
            string respText = Encoding.UTF8.GetString(result.Response.GetBodyBytes());
            tbl.AddRow("[bold]Response Body[/]", KiteConsole.Esc(respText.Length > 500 ? respText[..500] + "..." : respText));
        }

        KiteConsole.WritePanel(outConsole, $"Local Wasm Sandbox Test ({method} {rawPath})", tbl, result.Succeeded ? KiteConsole.BrandSuccess : KiteConsole.BrandError);
        return result.Succeeded ? 0 : 1;
    }

    private static async Task<int> KeygenAsync(string[] args, IAnsiConsole outConsole, CancellationToken ct)
    {
        string? outDir = KiteCliRunner.ReadOption(args, "--out");
        bool isKem = args.Any(static a => a.Equals("--kem", StringComparison.OrdinalIgnoreCase));
        (string privPem, string pubB64) = isKem
            ? GridCrypto.GenerateKemKeyPair()
            : GridCrypto.GenerateSigningKeyPair();

        string suite = isKem ? GridCrypto.KemAlgorithmSuite : GridCrypto.SigningAlgorithmSuite;
        string prefix = isKem ? "kite-grid-kem" : "kite-grid-signing";

        if (!string.IsNullOrWhiteSpace(outDir))
        {
            Directory.CreateDirectory(outDir);
            string privPath = Path.Combine(outDir, $"{prefix}.key.pem");
            string pubPath = Path.Combine(outDir, $"{prefix}.pub");
            await File.WriteAllTextAsync(privPath, privPem, ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(pubPath, pubB64, ct).ConfigureAwait(false);

            Table tbl = KiteConsole.CreateKeyValueTable("Artifact", "Path / Value");
            tbl.AddRow("[bold]Algorithm Suite[/]", $"[springgreen2]{KiteConsole.Esc(suite)}[/]");
            tbl.AddRow("[bold]Private Key (keep secret)[/]", KiteConsole.Esc(privPath));
            tbl.AddRow("[bold]Public Key File[/]", KiteConsole.Esc(pubPath));
            tbl.AddRow("[bold]Public Key (Base64)[/]", $"[cyan1]{KiteConsole.Esc(pubB64.Length > 96 ? pubB64[..96] + "..." : pubB64)}[/]");
            KiteConsole.WritePanel(outConsole, $"Generated Post-Quantum Hybrid Grid Keypair ({suite})", tbl, KiteConsole.BrandSuccess);
        }
        else
        {
            Table tbl = KiteConsole.CreateKeyValueTable("Key", "Value");
            tbl.AddRow("[bold]Algorithm Suite[/]", $"[springgreen2]{KiteConsole.Esc(suite)}[/]");
            tbl.AddRow("[bold]Public Key[/]", $"[cyan1]{KiteConsole.Esc(pubB64)}[/]");
            tbl.AddRow("[bold]Private Key PEM[/]", KiteConsole.Esc(privPem.Trim()));
            KiteConsole.WritePanel(outConsole, $"Generated Post-Quantum Hybrid Grid Keypair ({suite})", tbl, KiteConsole.BrandSuccess);
        }

        return 0;
    }

    private static async Task<int> MapBatchAsync(
        string[] args,
        KiteHomeLayout layout,
        IAnsiConsole outConsole,
        IAnsiConsole errConsole,
        CancellationToken ct)
    {
        string? slug = args.Skip(1).FirstOrDefault(static a => !a.StartsWith('-'));
        string? inputsFile = KiteCliRunner.ReadOption(args, "--inputs");
        string? coordinator = KiteCliRunner.ReadOption(args, "--coordinator");
        string? token = KiteCliRunner.ReadOption(args, "--token");
        string? region = KiteCliRunner.ReadOption(args, "--region");
        int parallel = int.TryParse(KiteCliRunner.ReadOption(args, "--parallel"), out int p) ? Math.Clamp(p, 1, 64) : 16;

        if (string.IsNullOrWhiteSpace(coordinator))
        {
            var svc = new KiteManagementService(layout);
            ManagementWorkspaceSnapshot snap = await svc.GetWorkspaceSnapshotAsync(ct).ConfigureAwait(false);
            coordinator = snap.ServerConfig.Grid.CoordinatorUrl;
            token ??= snap.ServerConfig.Grid.JoinToken;
        }

        if (string.IsNullOrWhiteSpace(slug) || string.IsNullOrWhiteSpace(inputsFile) || !File.Exists(inputsFile) || string.IsNullOrWhiteSpace(coordinator))
        {
            KiteConsole.WriteError(errConsole, "Usage: kite grid map <slug> --inputs <batch.json> --coordinator <url> [--token <t>] [--region <r>] [--parallel 16]");
            return 1;
        }

        string rawJson = await File.ReadAllTextAsync(inputsFile, ct).ConfigureAwait(false);
        GridMapRequest? parsed = JsonSerializer.Deserialize(rawJson, GridJsonContext.Default.GridMapRequest);
        if (parsed is null || parsed.Items.Count == 0)
        {
            KiteConsole.WriteError(errConsole, "Input JSON must contain an 'items' array of GridHttpRequest objects.");
            return 1;
        }

        using var client = new KiteGridClient(coordinator, token);
        GridMapResponse result = await client.MapAsync(slug, parsed.Items, region ?? parsed.PreferredRegion, parallel, ct).ConfigureAwait(false);

        Table tbl = KiteConsole.CreateTable("#", "Node", "Region", "Status", "Duration", "Fuel");
        foreach (GridMapItemResult item in result.Results)
        {
            string statusText = item.Succeeded
                ? $"[springgreen2]{item.Response?.Status ?? 200}[/]"
                : $"[red1]ERR: {KiteConsole.Esc(item.Error)}[/]";
            tbl.AddRow(
                item.Index.ToString(),
                KiteConsole.Esc(item.NodeId ?? "-"),
                KiteConsole.Esc(item.Region ?? "-"),
                statusText,
                $"{item.DurationMs:F2} ms",
                $"{item.FuelConsumed:N0}");
        }
        outConsole.Write(tbl);
        KiteConsole.WriteSuccess(outConsole, $"Map '{slug}' completed: {result.SucceededCount}/{result.TotalItems} succeeded in {result.TotalDurationMs:F2} ms ({result.TotalFuelConsumed:N0} total fuel).");
        return result.FailedCount == 0 ? 0 : 1;
    }

    private static async Task<int> ScaffoldWorkerAsync(
        string[] args,
        IAnsiConsole outConsole,
        IAnsiConsole errConsole,
        CancellationToken ct)
    {
        string? name = args.Skip(1).FirstOrDefault(static a => !a.StartsWith('-'));
        if (string.IsNullOrWhiteSpace(name))
        {
            KiteConsole.WriteError(errConsole, "Usage: kite grid new <name> [--lang rust|go|ts] [--out <dir>]");
            return 1;
        }

        string lang = (KiteCliRunner.ReadOption(args, "--lang") ?? "rust").Trim().ToLowerInvariant();
        string targetDir = Path.GetFullPath(KiteCliRunner.ReadOption(args, "--out") ?? Path.Combine(Environment.CurrentDirectory, name.Trim()));
        Directory.CreateDirectory(targetDir);

        switch (lang)
        {
            case "rust" or "rs":
            {
                Directory.CreateDirectory(Path.Combine(targetDir, "src"));
                await File.WriteAllTextAsync(Path.Combine(targetDir, "Cargo.toml"), $$"""
                    [package]
                    name = "{{name.Trim().ToLowerInvariant()}}"
                    version = "0.1.0"
                    edition = "2021"

                    [dependencies]
                    # Point to Kite's zero-dependency SDK (adjust path as needed):
                    # kite-grid-worker = { path = "../sdk/rust/kite-grid-worker" }
                    """, ct).ConfigureAwait(false);
                await File.WriteAllTextAsync(Path.Combine(targetDir, "src", "main.rs"), """
                    use std::io::{self, Read, Write};

                    fn main() {
                        let mut input = String::new();
                        let _ = io::stdin().read_to_string(&mut input);
                        let body = format!(r#"{{"status":200,"headers":{"Content-Type":"application/json"},"bodyText":"{\"ok\":true}"}}"#);
                        let _ = io::stdout().write_all(body.as_bytes());
                    }
                    """, ct).ConfigureAwait(false);
                break;
            }
            case "go" or "golang":
            {
                await File.WriteAllTextAsync(Path.Combine(targetDir, "go.mod"), $"module {name.Trim().ToLowerInvariant()}\n\ngo 1.22\n", ct).ConfigureAwait(false);
                await File.WriteAllTextAsync(Path.Combine(targetDir, "main.go"), """
                    package main

                    import (
                    	"encoding/json"
                    	"os"
                    )

                    func main() {
                    	_ = json.NewEncoder(os.Stdout).Encode(map[string]any{
                    		"status":   200,
                    		"headers":  map[string]string{"Content-Type": "application/json"},
                    		"bodyText": `{"ok":true,"worker":"go-wasi"}`,
                    	})
                    }
                    """, ct).ConfigureAwait(false);
                break;
            }
            case "ts" or "js" or "typescript" or "javascript":
            {
                await File.WriteAllTextAsync(Path.Combine(targetDir, "package.json"), $$"""
                    {
                      "name": "{{name.Trim().ToLowerInvariant()}}",
                      "version": "0.1.0",
                      "type": "module"
                    }
                    """, ct).ConfigureAwait(false);
                await File.WriteAllTextAsync(Path.Combine(targetDir, "index.mjs"), """
                    import { json, run } from "@kite/grid-worker";

                    run((req) => {
                      const who = req.queryParam("name") ?? "world";
                      return json(200, { greeting: `Hello, ${who}!`, method: req.method, path: req.path })
                        .header("X-Worker", "ts-sdk");
                    });
                    """, ct).ConfigureAwait(false);
                break;
            }
            default:
                KiteConsole.WriteError(errConsole, $"Unsupported language '{lang}'. Supported: rust, go, ts.");
                return 1;
        }

        KiteConsole.WriteSuccess(outConsole, $"Scaffolded Kite Grid '{lang}' Wasm worker '{name}' in {targetDir}.");
        return 0;
    }

    private static Uri ToCoordinatorHttpBase(string coordinatorUrl)
    {
        string trimmed = coordinatorUrl.Trim().TrimEnd('/');
        if (trimmed.EndsWith("/__kite/grid/ws", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^"/__kite/grid/ws".Length];
        }
        if (trimmed.StartsWith("ws://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "http://" + trimmed["ws://".Length..];
        }
        else if (trimmed.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = "https://" + trimmed["wss://".Length..];
        }
        return new Uri(trimmed, UriKind.Absolute);
    }
}
