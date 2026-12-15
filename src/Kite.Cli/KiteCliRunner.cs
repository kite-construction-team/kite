using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Kite.Core.Logging;
using Kite.Core.Models;
using Kite.Core.Routing;
using Kite.Core.Serialization;
using Kite.Core.Storage;
using Kite.Management.Core;
using Kite.Management.Web;
using Kite.Server.Hosting;
using Kite.Server.LogStore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Spectre.Console;

namespace Kite.Cli;

/// <summary>
/// Entry logic for the <c>kite</c> CLI tool (<c>wizard</c>, <c>init</c>, <c>run</c>, <c>validate</c>,
/// <c>reload</c>, <c>route-test</c>, <c>certs status</c>, <c>logs</c>, <c>service</c>, and <c>schema</c>),
/// powered by <c>Spectre.Console</c> tables, panels, trees, charts, and interactive prompts.
/// </summary>
public static class KiteCliRunner
{
    public static async Task<int> ExecuteAsync(
        string[] args,
        TextWriter output,
        TextWriter error,
        CancellationToken ct = default)
    {
        IAnsiConsole outConsole = KiteConsole.Create(output, isErrorStream: false);
        IAnsiConsole errConsole = KiteConsole.Create(error, isErrorStream: true);

        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage(outConsole);
            return 0;
        }

        string command = args[0].Trim().ToLowerInvariant();
        if (command is "--version" or "-v" or "version")
        {
            return PrintVersion(outConsole, output);
        }

        string? homeArg = ReadOption(args, "--home");
        KiteHomeLayout layout = homeArg is not null
            ? new KiteHomeLayout(Path.GetFullPath(homeArg))
            : KiteHomeLayout.ResolveFromArgsAndEnv(args);

        switch (command)
        {
            case "wizard":
                return await KiteSetupWizard.RunAsync(outConsole, layout, output, error, ct).ConfigureAwait(false);

            case "run":
                return await RunServerAsync(args, layout, outConsole, ct).ConfigureAwait(false);

            case "start":
                return await StartDaemonAsync(layout, outConsole, errConsole, ct).ConfigureAwait(false);

            case "stop":
                return await StopDaemonAsync(layout, outConsole, ct).ConfigureAwait(false);

            case "status":
                return await StatusAsync(layout, outConsole, ct).ConfigureAwait(false);

            case "paths":
            case "info":
                return PrintPaths(layout, outConsole);

            case "validate":
                return await ValidateConfigAsync(layout, outConsole, errConsole, ct).ConfigureAwait(false);

            case "reload":
                return await ReloadConfigAsync(layout, outConsole, ct).ConfigureAwait(false);

            case "route-test":
                return await RouteTestAsync(args, layout, outConsole, errConsole, ct).ConfigureAwait(false);

            case "certs":
                return await CertsStatusAsync(args, layout, outConsole, errConsole, ct).ConfigureAwait(false);

            case "logs":
                return await TailLogsAsync(args, layout, outConsole, output, ct).ConfigureAwait(false);

            case "logstore":
                return await RunLogStoreDaemonAsync(args, layout, outConsole, ct).ConfigureAwait(false);

            case "admin":
                return await RunStandaloneAdminAsync(args, layout, outConsole, ct).ConfigureAwait(false);

            case "service":
                return await KiteServiceManager.ExecuteAsync(args[1..], layout, output, error, ct).ConfigureAwait(false);

            case "grid":
                return await KiteGridCli.ExecuteAsync(args[1..], layout, outConsole, errConsole, ct).ConfigureAwait(false);

            case "schema":
                return await ExportSchemaAsync(args, outConsole, output, errConsole, ct).ConfigureAwait(false);

            case "history":
                return await HistoryListAsync(layout, outConsole, ct).ConfigureAwait(false);

            case "rollback":
                return await HistoryRollbackAsync(args, layout, outConsole, errConsole, ct).ConfigureAwait(false);

            case "deploy":
                return await DeployBlueGreenAsync(args, layout, outConsole, errConsole, ct).ConfigureAwait(false);

            case "import":
                return await ImportLegacyCliAsync(args, layout, outConsole, errConsole, ct).ConfigureAwait(false);

            case "init":
                return await InitWorkspaceAsync(args, outConsole, output, error, ct).ConfigureAwait(false);

            case "ps":
            case "instances":
                return await ListInstancesAsync(outConsole, ct).ConfigureAwait(false);

            case "upgrade":
                return await KiteSelfUpdater.ExecuteAsync(args[1..], layout, outConsole, errConsole, output, error, ct).ConfigureAwait(false);

            case "sign-url":
                return await SignUrlCliAsync(args[1..], outConsole, errConsole, ct).ConfigureAwait(false);

            case "fleet":
                return await FleetCliAsync(args[1..], layout, outConsole, errConsole, ct).ConfigureAwait(false);

            default:
                KiteConsole.WriteError(errConsole, $"Unknown command '{args[0]}'.");
                PrintUsage(outConsole);
                return 1;
        }
    }

    private static async Task<int> RunServerAsync(string[] args, KiteHomeLayout layout, IAnsiConsole console, CancellationToken ct)
    {
        MeshMode? meshOverride = ReadOption(args, "--mesh")?.Trim().ToLowerInvariant() switch
        {
            "auto" => MeshMode.Auto,
            "leader" or "leaderonly" => MeshMode.LeaderOnly,
            "peer" or "peeronly" => MeshMode.PeerOnly,
            "off" or "disabled" => MeshMode.Disabled,
            _ => null
        };

        bool runAsWindowsService = OperatingSystem.IsWindows() &&
            (WindowsServiceHelpers.IsWindowsService() || args.Any(static a => string.Equals(a, "--service", StringComparison.OrdinalIgnoreCase)));

        if (runAsWindowsService)
        {
            string serviceName = ReadOption(args, "--service-name")?.Trim() is { Length: > 0 } sn ? sn : "Kite";
            HostApplicationBuilder builder = Host.CreateApplicationBuilder(args);
            builder.Services.AddWindowsService(options => options.ServiceName = serviceName);
            using IHost host = builder.Build();
            IHostApplicationLifetime lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.ApplicationStopping);

            await host.StartAsync(ct).ConfigureAwait(false);
            try
            {
                await RunServerCoreAsync(args, layout, meshOverride, console, () => lifetime.StopApplication(), linkedCts.Token).ConfigureAwait(false);
            }
            finally
            {
                await host.StopAsync(CancellationToken.None).ConfigureAwait(false);
            }
            return 0;
        }

        using var localCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await RunServerCoreAsync(args, layout, meshOverride, console, () => localCts.Cancel(), localCts.Token).ConfigureAwait(false);
        return 0;
    }

    private static async Task RunServerCoreAsync(
        string[] args,
        KiteHomeLayout layout,
        MeshMode? meshOverride,
        IAnsiConsole console,
        Action requestShutdown,
        CancellationToken ct)
    {
        await using var engine = new KiteServerEngine(layout, meshModeOverride: meshOverride);
        engine.StopRequested += requestShutdown;
        await engine.StartAsync(seedDefaultsIfEmpty: true, ct).ConfigureAwait(false);

        HeadlessAdminHost? adminHost = null;
        HeadlessAdminOptions? adminOpts = ResolveHeadlessAdminOptions(args, engine.ConfigMonitor.CurrentSnapshot.Server.AdminUi, forceEnable: false);
        if (adminOpts is not null)
        {
            adminHost = new HeadlessAdminHost(layout, adminOpts);
            await adminHost.StartAsync(ct).ConfigureAwait(false);
        }

        SystemdNotifier.NotifyReady();

        string domainsLabel = engine.MeshHostedDomains.Count > 0 ? string.Join(", ", engine.MeshHostedDomains) : "*";
        Table summary = KiteConsole.CreateKeyValueTable("Runtime", "Active Value");
        summary.AddRow("[bold]Instance ID[/]", $"[cyan1]{KiteConsole.Esc(engine.InstanceId)}[/]");
        summary.AddRow("[bold]Mesh Role[/]", $"[deepskyblue1]{engine.MeshRole}[/]");
        summary.AddRow("[bold]KITE_HOME[/]", KiteConsole.Esc(layout.RootDirectory));
        summary.AddRow("[bold]Hosted Domains[/]", $"[springgreen2]{KiteConsole.Esc(domainsLabel)}[/]");
        if (adminHost is not null && adminOpts is not null)
        {
            summary.AddRow("[bold]Headless Admin[/]", $"[bold cyan1]{KiteConsole.Esc(adminHost.ListenSummary)}[/] [grey](cookieSession={(adminOpts.EnableSessionCookie ? "HttpOnly" : "off")})[/]");
        }
        if (engine.ActivePortRemaps.Count > 0)
        {
            string remapSummary = string.Join(", ", engine.ActivePortRemaps.OrderBy(static kv => kv.Key).Select(static kv => $"{kv.Key}->{kv.Value}"));
            summary.AddRow("[bold gold1]Port Fallback[/]", $"[yellow]{KiteConsole.Esc(remapSummary)}[/] [grey](privileged port busy/blocked)[/]");
        }
        if (engine.MeshRole == InstanceRole.MeshPeer && !string.IsNullOrWhiteSpace(engine.MeshDirectHttpUrl))
        {
            summary.AddRow("[bold]Mesh Peer URL[/]", $"[cyan1]{KiteConsole.Esc(engine.MeshDirectHttpUrl)}[/] [grey](routed by leader)[/]");
        }

        KiteConsole.WritePanel(console, $"Kite.Server v{GetVersionString()} Online", summary, KiteConsole.BrandSuccess);
        console.MarkupLine("[grey]Press Ctrl+C or SIGTERM to drain and exit.[/]");

        try
        {
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        SystemdNotifier.NotifyStopping();
        engine.StopRequested -= requestShutdown;

        if (adminHost is not null)
        {
            await adminHost.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static HeadlessAdminOptions? ResolveHeadlessAdminOptions(string[] args, AdminUiConfig cfg, bool forceEnable)
    {
        int? cliPort = int.TryParse(ReadOption(args, "--admin-port") ?? (forceEnable ? ReadOption(args, "--port") : null), out int ap) ? ap : null;
        string? cliHost = ReadOption(args, "--admin-host") ?? (forceEnable ? ReadOption(args, "--host") : null);
        string? cliUnix = ReadOption(args, "--admin-unix") ?? (forceEnable ? ReadOption(args, "--unix-socket") : null);
        string? cliBasic = ReadOption(args, "--admin-basic") ?? ReadOption(args, "--admin-auth") ?? (forceEnable ? ReadOption(args, "--basic") : null);
        string? cliToken = ReadOption(args, "--admin-token") ?? (forceEnable ? ReadOption(args, "--token") : null);
        bool disableCookie = args.Any(static a => string.Equals(a, "--no-admin-cookie", StringComparison.OrdinalIgnoreCase));

        bool shouldStart = forceEnable || cfg.Enabled || cliPort is > 0 || !string.IsNullOrWhiteSpace(cliUnix);
        if (!shouldStart)
        {
            return null;
        }

        HeadlessAdminOptions baseOpts = HeadlessAdminOptions.FromConfig(cfg);
        return baseOpts with
        {
            Port = cliPort ?? baseOpts.Port,
            ListenHost = !string.IsNullOrWhiteSpace(cliHost) ? cliHost.Trim() : baseOpts.ListenHost,
            UnixSocketPath = !string.IsNullOrWhiteSpace(cliUnix) ? cliUnix.Trim() : baseOpts.UnixSocketPath,
            BasicAuthCredentials = !string.IsNullOrWhiteSpace(cliBasic) ? cliBasic.Trim() : baseOpts.BasicAuthCredentials,
            BearerToken = !string.IsNullOrWhiteSpace(cliToken) ? cliToken.Trim() : baseOpts.BearerToken,
            EnableSessionCookie = disableCookie ? false : baseOpts.EnableSessionCookie
        };
    }

    private static async Task<int> RunStandaloneAdminAsync(string[] args, KiteHomeLayout layout, IAnsiConsole console, CancellationToken ct)
    {
        ConfigSnapshot snap = await LoadSnapshotOnceAsync(layout, ct).ConfigureAwait(false);
        HeadlessAdminOptions opts = ResolveHeadlessAdminOptions(args, snap.Server.AdminUi, forceEnable: true)!;
        await using var adminHost = new HeadlessAdminHost(layout, opts);
        await adminHost.StartAsync(ct).ConfigureAwait(false);

        Table tbl = KiteConsole.CreateKeyValueTable("Setting", "Value");
        tbl.AddRow("[bold]Listening[/]", $"[bold springgreen2]{KiteConsole.Esc(adminHost.ListenSummary)}[/]");
        tbl.AddRow("[bold]KITE_HOME[/]", KiteConsole.Esc(layout.RootDirectory));
        tbl.AddRow("[bold]Cookie Session[/]", opts.EnableSessionCookie ? "[springgreen2]HttpOnly (HMAC-SHA256)[/]" : "[grey]Off[/]");
        KiteConsole.WritePanel(console, "Kite Headless Admin Studio", tbl, KiteConsole.BrandPrimary);
        console.MarkupLine("[grey]Press Ctrl+C or SIGTERM to stop.[/]");

        try
        {
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        return 0;
    }

    private static async Task<ConfigSnapshot> LoadSnapshotOnceAsync(KiteHomeLayout layout, CancellationToken ct)
    {
        layout.EnsureDirectoriesCreated();
        await using var monitor = new FileSystemConfigMonitor(layout);
        await monitor.ReloadIfChangedAsync(cancellationToken: ct).ConfigureAwait(false);
        return monitor.CurrentSnapshot;
    }

    private static async Task<int> ValidateConfigAsync(KiteHomeLayout layout, IAnsiConsole outConsole, IAnsiConsole errConsole, CancellationToken ct)
    {
        var versionErrors = new List<string>();
        await ValidateJsonVersionOnDiskAsync(layout.ServerConfigPath, "config/server.json", versionErrors, ct).ConfigureAwait(false);
        if (Directory.Exists(layout.PoolsConfigDirectory))
        {
            foreach (string file in Directory.EnumerateFiles(layout.PoolsConfigDirectory, "*.json"))
            {
                if (file.Contains(".tmp.", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                string fileName = Path.GetFileName(file);
                if (!KiteHomeLayout.IsPoolConfigFile(file))
                {
                    versionErrors.Add($"config/pools/{fileName}: pool config files must end with '{KiteHomeLayout.PoolConfigExtension}'.");
                    continue;
                }
                await ValidateJsonVersionOnDiskAsync(file, $"config/pools/{fileName}", versionErrors, ct).ConfigureAwait(false);
            }
        }
        if (Directory.Exists(layout.SitesConfigDirectory))
        {
            foreach (string file in Directory.EnumerateFiles(layout.SitesConfigDirectory, "*.json"))
            {
                if (file.Contains(".tmp.", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                string fileName = Path.GetFileName(file);
                if (!KiteHomeLayout.IsSiteConfigFile(file))
                {
                    versionErrors.Add($"config/sites/{fileName}: site config files must end with '{KiteHomeLayout.SiteConfigExtension}'.");
                    continue;
                }
                await ValidateJsonVersionOnDiskAsync(file, $"config/sites/{fileName}", versionErrors, ct).ConfigureAwait(false);
            }
        }

        ConfigSnapshot snapshot = await LoadSnapshotOnceAsync(layout, ct).ConfigureAwait(false);
        var table = new HostRouteTable(snapshot.Sites.Values, snapshot.Server);

        Table summary = KiteConsole.CreateTable("Server", "Config Version", "Pools", "Sites", "Upstreams");
        summary.AddRow(
            $"[bold deepskyblue1]{KiteConsole.Esc(snapshot.Server.ServerName)}[/]",
            $"[cyan1]{KiteConfigVersion.Current}[/]",
            snapshot.Pools.Count.ToString(),
            snapshot.Sites.Count.ToString(),
            snapshot.Server.Upstreams.Count.ToString());
        outConsole.Write(summary);

        if (versionErrors.Count > 0 || table.BindingConflicts.Count > 0)
        {
            Table errTable = KiteConsole.CreateTable("Severity", "Diagnostic");
            errTable.BorderColor(KiteConsole.BrandError);
            foreach (string err in versionErrors)
            {
                errTable.AddRow("[bold red1]Version Error[/]", KiteConsole.Esc(err));
            }
            foreach (string conflict in table.BindingConflicts)
            {
                errTable.AddRow("[bold gold1]Conflict[/]", KiteConsole.Esc(conflict));
            }
            errConsole.Write(errTable);
            return 2;
        }

        KiteConsole.WritePanel(
            outConsole,
            "Validation Passed",
            $"[bold springgreen2]✓[/] Configuration is VALID (0 conflicts) [grey][[{KiteConsole.Esc($"configVersion={KiteConfigVersion.Current}")}]][/]",
            KiteConsole.BrandSuccess);
        return 0;
    }

    private static async Task ValidateJsonVersionOnDiskAsync(string path, string label, List<string> errors, CancellationToken ct)
    {
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using JsonDocument doc = await JsonDocument.ParseAsync(fs, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            }, ct).ConfigureAwait(false);

            if (!doc.RootElement.TryGetProperty("configVersion", out JsonElement verEl) ||
                verEl.ValueKind != JsonValueKind.String ||
                !KiteConfigVersion.IsSupported(verEl.GetString()))
            {
                string actual = verEl.ValueKind == JsonValueKind.Undefined
                    ? "<missing>"
                    : verEl.ToString();
                errors.Add($"{label}: expected 'configVersion': \"{KiteConfigVersion.Current}\", found '{actual}'.");
            }
        }
        catch (Exception ex)
        {
            errors.Add($"{label}: invalid JSON ({ex.Message}).");
        }
    }

    private static async Task<int> ReloadConfigAsync(KiteHomeLayout layout, IAnsiConsole console, CancellationToken ct)
    {
        layout.EnsureDirectoriesCreated();
        if (!File.Exists(layout.ServerConfigPath))
        {
            await AtomicJsonStore.WriteAtomicAsync(layout.ServerConfigPath, new ServerConfig(), KiteJsonContext.Default.ServerConfig, ct).ConfigureAwait(false);
        }
        else
        {
            var (srv, _) = await AtomicJsonStore.ReadWithHashAsync(layout.ServerConfigPath, KiteJsonContext.Default.ServerConfig, ct).ConfigureAwait(false);
            await AtomicJsonStore.WriteAtomicAsync(layout.ServerConfigPath, srv ?? new ServerConfig(), KiteJsonContext.Default.ServerConfig, ct).ConfigureAwait(false);
        }

        KiteConsole.WriteSuccess(console, $"Triggered atomic reload stamp on {layout.ServerConfigPath}.");
        return 0;
    }

    private static async Task<int> RouteTestAsync(string[] args, KiteHomeLayout layout, IAnsiConsole outConsole, IAnsiConsole errConsole, CancellationToken ct)
    {
        string? rawUrl = args.Skip(1).FirstOrDefault(a => !a.StartsWith('-'));
        if (string.IsNullOrWhiteSpace(rawUrl) || !Uri.TryCreate(rawUrl, UriKind.Absolute, out Uri? uri))
        {
            KiteConsole.WriteError(errConsole, "Usage: kite route-test <absolute-url> [--home <path>]");
            return 1;
        }

        ConfigSnapshot snapshot = await LoadSnapshotOnceAsync(layout, ct).ConfigureAwait(false);
        var table = new HostRouteTable(snapshot.Sites.Values, snapshot.Server);

        int port = uri.Port;
        if (!table.TryMatchSite(port, uri.Host.AsSpan(), out CompiledSiteRoute? siteRoute) || siteRoute is null)
        {
            KiteConsole.WriteError(errConsole, $"NO MATCH for {uri.Scheme}://{uri.Host}:{port}{uri.AbsolutePath}");
            return 1;
        }

        VirtualRouteMatch routeMatch = siteRoute.PathTree.Match(uri.AbsolutePath.AsSpan());
        SiteApplicationConfig matchedApp = routeMatch.Application;
        string subPath = routeMatch.GetSubPath(uri.AbsolutePath.AsSpan()).ToString();
        SiteFeaturesConfig eff = siteRoute.Features.EffectiveConfig;

        Table tbl = KiteConsole.CreateKeyValueTable("Stage", "Resolved Target");
        tbl.AddRow("[bold]Matched Site[/]", $"[bold springgreen2]{KiteConsole.Esc(siteRoute.Site.Id)}[/] [grey]({KiteConsole.Esc(siteRoute.Site.Name)})[/]");
        tbl.AddRow("[bold]Matched Binding[/]", $"[cyan1]{KiteConsole.Esc(siteRoute.Binding.ToDisplayEndpoint())}[/]");
        tbl.AddRow("[bold]Hosting Mode[/]", $"[deepskyblue1]{matchedApp.HostingMode}[/]");
        tbl.AddRow("[bold]SubPath[/]", KiteConsole.Esc(subPath));
        tbl.AddRow("[bold]Upstream / Pool[/]", KiteConsole.Esc(string.IsNullOrWhiteSpace(matchedApp.UpstreamClusterId) ? matchedApp.PoolId : $"cluster:{matchedApp.UpstreamClusterId}"));
        tbl.AddRow("[bold]Rate Limiting[/]", eff.RateLimiting.Enabled
            ? $"[gold1]{eff.RateLimiting.Algorithm} ({eff.RateLimiting.PermitLimit}/{eff.RateLimiting.WindowSeconds}s)[/]"
            : "[grey]Off[/]");
        tbl.AddRow("[bold]Edge WAF / SPA[/]", $"WAF={(eff.EdgeWaf.Enabled ? "[springgreen2]On[/]" : "[grey]Off[/]")}, SPA={(eff.SpaFallback.Enabled ? KiteConsole.Esc(eff.SpaFallback.FallbackDocument) : "[grey]Off[/]")}");

        KiteConsole.WritePanel(outConsole, $"Route Match: {uri}", tbl, KiteConsole.BrandAccent);
        return 0;
    }

    private static async Task<int> CertsStatusAsync(string[] args, KiteHomeLayout layout, IAnsiConsole outConsole, IAnsiConsole errConsole, CancellationToken ct)
    {
        if (args.Length > 1 && !args[1].Equals("status", StringComparison.OrdinalIgnoreCase) && !args[1].StartsWith('-'))
        {
            KiteConsole.WriteError(errConsole, "Usage: kite certs status [--home <path>]");
            return 1;
        }

        var svc = new KiteManagementService(layout);
        ManagementWorkspaceSnapshot snap = await svc.GetWorkspaceSnapshotAsync(ct).ConfigureAwait(false);

        KiteConsole.WriteBanner(outConsole, "TLS & Certificate Status", $"Certificate Store: {layout.CertsConfigDirectory}");

        if (Directory.Exists(layout.CertsConfigDirectory))
        {
            string[] pfxFiles = Directory.GetFiles(layout.CertsConfigDirectory, "*.pfx");
            if (pfxFiles.Length > 0)
            {
                Table certTable = KiteConsole.CreateTable("PFX File", "Subject", "Expires (UTC)", "Thumbprint");
                foreach (string pfx in pfxFiles)
                {
                    try
                    {
                        using X509Certificate2 cert = X509CertificateLoader.LoadPkcs12FromFile(pfx, "");
                        DateTime expUtc = cert.NotAfter.ToUniversalTime();
                        string expColor = expUtc < DateTime.UtcNow ? "red1" : (expUtc < DateTime.UtcNow.AddDays(30) ? "gold1" : "springgreen2");
                        certTable.AddRow(
                            $"[cyan1]{KiteConsole.Esc(Path.GetFileName(pfx))}[/]",
                            KiteConsole.Esc(cert.Subject),
                            $"[{expColor}]{expUtc:yyyy-MM-dd}[/]",
                            $"[grey]{KiteConsole.Esc(cert.Thumbprint)}[/]");
                    }
                    catch (Exception ex)
                    {
                        certTable.AddRow(
                            $"[cyan1]{KiteConsole.Esc(Path.GetFileName(pfx))}[/]",
                            $"[red]Error reading cert: {KiteConsole.Esc(ex.Message)}[/]",
                            "[grey]-[/]",
                            "[grey]-[/]");
                    }
                }
                outConsole.Write(certTable);
            }
        }

        Table policyTable = KiteConsole.CreateTable("Site ID", "ACME Policy", "mTLS Mode");
        foreach (SiteCompositeView site in snap.Sites)
        {
            var acme = site.Config.Features.TlsPolicy.Acme;
            var mtls = site.Config.Features.TlsPolicy.Mtls;
            string acmeCell = acme.Enabled
                ? $"[springgreen2]On[/] [grey]({acme.ChallengeType}, {KiteConsole.Esc(string.Join(',', acme.Domains))})[/]"
                : "[grey]Off[/]";
            policyTable.AddRow(
                $"[bold deepskyblue1]{KiteConsole.Esc(site.Config.Id)}[/]",
                acmeCell,
                mtls.ClientCertificateMode == MtlsClientCertificateMode.None ? "[grey]None[/]" : $"[gold1]{mtls.ClientCertificateMode}[/]");
        }
        outConsole.Write(policyTable);

        return 0;
    }

    private static async Task<int> RunLogStoreDaemonAsync(string[] args, KiteHomeLayout layout, IAnsiConsole console, CancellationToken ct)
    {
        layout.EnsureDirectoriesCreated();
        string? portStr = ReadOption(args, "--port");
        string? host = ReadOption(args, "--host");
        string? unix = ReadOption(args, "--unix-socket");
        string? token = ReadOption(args, "--token");

        var cfg = new LogStoreConfig
        {
            Enabled = true,
            HttpPort = int.TryParse(portStr, out int p) ? Math.Clamp(p, 0, 65535) : 4319,
            ListenHost = string.IsNullOrWhiteSpace(host) ? "127.0.0.1" : host.Trim(),
            UnixSocketPath = string.IsNullOrWhiteSpace(unix) ? null : unix.Trim(),
            BearerToken = string.IsNullOrWhiteSpace(token) ? null : token
        };

        await using var service = new KiteLogStoreService(layout, cfg, writeStatusDescriptor: true);
        await service.StartAsync(ct).ConfigureAwait(false);

        LogStoreEndpointDescriptor? d = service.EndpointDescriptor;
        Table tbl = KiteConsole.CreateKeyValueTable("Endpoint", "URL / Path");
        tbl.AddRow("[bold]KITE_HOME[/]", KiteConsole.Esc(layout.RootDirectory));
        tbl.AddRow("[bold]HTTP Query / API[/]", $"[cyan1]{KiteConsole.Esc(d?.HttpUrl)}[/]");
        tbl.AddRow("[bold]NDJSON Ingest[/]", $"[springgreen2]{KiteConsole.Esc(d?.IngestUrl)}[/]");
        tbl.AddRow("[bold]OTLP/HTTP Logs[/]", $"[deepskyblue1]{KiteConsole.Esc(d?.OtlpLogsUrl)}[/]");
        tbl.AddRow("[bold]SSE Live Tail[/]", $"[cyan1]{KiteConsole.Esc(d?.TailUrl)}[/]");
        if (!string.IsNullOrWhiteSpace(d?.UnixSocketPath))
        {
            tbl.AddRow("[bold]Unix Socket[/]", KiteConsole.Esc(d.UnixSocketPath));
        }

        KiteConsole.WritePanel(console, "Kite Log Store Running", tbl, KiteConsole.BrandPrimary);
        console.MarkupLine("[grey]Press Ctrl+C or SIGTERM to flush segments and exit.[/]");

        try
        {
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }

        return 0;
    }

    private static async Task<int> TailLogsAsync(string[] args, KiteHomeLayout layout, IAnsiConsole outConsole, TextWriter rawOutput, CancellationToken ct)
    {
        bool showStats = args.Any(a => a.Equals("--stats", StringComparison.OrdinalIgnoreCase));
        bool jsonOutput = args.Any(a => a.Equals("--json", StringComparison.OrdinalIgnoreCase));
        bool follow = args.Any(a => a.Equals("--tail", StringComparison.OrdinalIgnoreCase) || a.Equals("-f", StringComparison.OrdinalIgnoreCase));

        string? appFilter = ReadOption(args, "--app") ?? ReadOption(args, "--site");
        string? poolFilter = ReadOption(args, "--pool");
        string? workerFilter = ReadOption(args, "--worker");
        string? streamRaw = ReadOption(args, "--stream");
        string? levelRaw = ReadOption(args, "--level") ?? ReadOption(args, "--min-level");
        string? queryText = ReadOption(args, "--q") ?? ReadOption(args, "--query");
        string? traceId = ReadOption(args, "--trace") ?? ReadOption(args, "--trace-id");
        string? sinceRaw = ReadOption(args, "--since");
        int maxLines = int.TryParse(ReadOption(args, "--lines") ?? ReadOption(args, "--limit"), out int n)
            ? Math.Clamp(n, 1, 5000)
            : 25;

        KiteLogLevel? minLevel = string.IsNullOrWhiteSpace(levelRaw)
            ? null
            : LogLineParser.ParseLevel(levelRaw, KiteLogLevel.Info);

        KiteLogStreamKind? streamKind = !string.IsNullOrWhiteSpace(streamRaw) &&
                                        Enum.TryParse<KiteLogStreamKind>(streamRaw, ignoreCase: true, out KiteLogStreamKind sk)
            ? sk
            : null;

        DateTimeOffset? fromUtc = LogQueryUrlParser.ParseRelativeOrAbsoluteTime(sinceRaw, DateTimeOffset.UtcNow);

        using var client = new KiteLogStoreClient(layout);
        if (showStats)
        {
            LogStoreStats stats = await client.GetStatsAsync(ct).ConfigureAwait(false);
            if (jsonOutput)
            {
                await rawOutput.WriteLineAsync(JsonSerializer.Serialize(stats, LogStoreJsonContext.Default.LogStoreStats)).ConfigureAwait(false);
            }
            else
            {
                Table tbl = KiteConsole.CreateKeyValueTable("Metric", "Value");
                tbl.AddRow("[bold]Store Directory[/]", KiteConsole.Esc(layout.LogStoreDirectory));
                tbl.AddRow("[bold]Service Endpoint[/]", stats.EndpointHttpUrl is not null
                    ? $"[springgreen2]{KiteConsole.Esc(stats.EndpointHttpUrl)}[/]"
                    : "[grey](offline — direct disk mode)[/]");
                tbl.AddRow("[bold]Total Records[/]", $"[bold cyan1]{stats.TotalRecords:N0}[/] [grey](hot={stats.ActiveHotRecords}, dropped={stats.DroppedRecords}, latestSeq={stats.LatestSeq})[/]");
                tbl.AddRow("[bold]Disk Footprint[/]", $"{stats.CompressedBytes:N0} B compressed / {stats.RawBytes:N0} B raw ([springgreen2]{stats.CompressionRatio:F2}x[/] ratio)");
                tbl.AddRow("[bold]Segments / Blocks[/]", $"{stats.SegmentCount} segments ({stats.SealedSegmentCount} sealed), {stats.BlockCount} blocks");
                KiteConsole.WritePanel(outConsole, "Kite Log Store Telemetry", tbl, KiteConsole.BrandPrimary);

                if (stats.PerAppCounts.Count > 0)
                {
                    var chart = new BarChart()
                        .Width(64)
                        .Label("[bold cyan1]Records per Application[/]");
                    Color[] palette = [Color.DeepSkyBlue1, Color.SpringGreen2, Color.Cyan1, Color.Gold1, Color.MediumPurple2];
                    int idx = 0;
                    foreach (AppLogCount app in stats.PerAppCounts)
                    {
                        string label = app.ErrorCount > 0
                            ? $"{app.App} ({app.ErrorCount:N0} err)"
                            : app.App;
                        chart.AddItem(label, app.TotalCount, palette[idx++ % palette.Length]);
                    }
                    outConsole.Write(chart);
                }
            }
            return 0;
        }

        var filter = new LogQueryRequest
        {
            App = appFilter,
            Pool = poolFilter,
            Worker = workerFilter,
            Stream = streamKind,
            MinLevel = minLevel,
            Query = queryText,
            TraceId = traceId,
            FromUtc = fromUtc,
            Limit = maxLines,
            Descending = true
        };

        if (follow)
        {
            await client.StreamTailAsync(filter, maxLines, async rec =>
            {
                await WriteFormattedLogRecordAsync(outConsole, rawOutput, rec, jsonOutput).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
            return 0;
        }

        LogQueryResponse resp = await client.QueryAsync(filter, ct).ConfigureAwait(false);
        if (resp.Records.Count > 0)
        {
            for (int i = resp.Records.Count - 1; i >= 0; i--)
            {
                await WriteFormattedLogRecordAsync(outConsole, rawOutput, resp.Records[i], jsonOutput).ConfigureAwait(false);
            }
            return 0;
        }

        bool hasStructuredFilters = appFilter is null && poolFilter is null && workerFilter is null &&
                                    streamKind is null && minLevel is null && queryText is null &&
                                    traceId is null && fromUtc is null;
        if (hasStructuredFilters || !string.IsNullOrWhiteSpace(appFilter))
        {
            var svc = new KiteManagementService(layout);
            ManagementWorkspaceSnapshot snap = await svc.GetWorkspaceSnapshotAsync(ct).ConfigureAwait(false);
            string targetSite = appFilter ?? snap.Sites.FirstOrDefault()?.Config.Id ?? "default-site";
            IReadOnlyList<string> lines = await svc.ReadRecentSiteLogsAsync(targetSite, maxLines, ct).ConfigureAwait(false);
            foreach (string line in lines)
            {
                await rawOutput.WriteLineAsync(line).ConfigureAwait(false);
            }
        }

        return 0;
    }

    private static ValueTask WriteFormattedLogRecordAsync(IAnsiConsole outConsole, TextWriter rawOutput, LogRecordView rec, bool jsonOutput)
    {
        if (jsonOutput)
        {
            return new ValueTask(rawOutput.WriteLineAsync(JsonSerializer.Serialize(rec, LogStoreJsonContext.Default.LogRecordView)));
        }

        (string lvlTag, string lvlStyle) = rec.Level switch
        {
            KiteLogLevel.Trace => ("TRC", "grey"),
            KiteLogLevel.Debug => ("DBG", "blue"),
            KiteLogLevel.Info => ("INF", "deepskyblue1"),
            KiteLogLevel.Warning => ("WRN", "bold gold1"),
            KiteLogLevel.Error => ("ERR", "bold red1"),
            KiteLogLevel.Fatal => ("FTL", "bold white on red1"),
            _ => ("INF", "deepskyblue1")
        };

        string tracePart = string.IsNullOrEmpty(rec.TraceId) ? string.Empty : $" [magenta]trace={KiteConsole.Esc(rec.TraceId)}[/]";
        string attrPart = rec.Attributes is { Count: > 0 }
            ? " [grey]{" + KiteConsole.Esc(string.Join(", ", rec.Attributes.Select(kv => $"{kv.Key}={kv.Value}"))) + "}[/]"
            : string.Empty;

        outConsole.MarkupLine(
            $"[grey]{rec.TimestampUtc:yyyy-MM-dd HH:mm:ss.fff}[/] [[[{lvlStyle}]{lvlTag}[/]]] [[[cyan1]{KiteConsole.Esc(rec.App)}/{KiteConsole.Esc(rec.Worker)}[/]]]{tracePart} {KiteConsole.Esc(rec.Message)}{attrPart}");
        return ValueTask.CompletedTask;
    }

    private static async Task<int> ExportSchemaAsync(string[] args, IAnsiConsole outConsole, TextWriter rawOutput, IAnsiConsole errConsole, CancellationToken ct)
    {
        string target = args.Skip(1).FirstOrDefault(a => !a.StartsWith('-')) ?? "all";
        string? outDir = ReadOption(args, "--out");

        string[] kinds = target.Equals("all", StringComparison.OrdinalIgnoreCase)
            ? ["server", "pool", "site"]
            : [target];

        foreach (string kind in kinds)
        {
            string schemaJson;
            try
            {
                schemaJson = KiteSchemaGenerator.GenerateSchema(kind);
            }
            catch (ArgumentException ex)
            {
                KiteConsole.WriteError(errConsole, ex.Message);
                return 1;
            }

            if (!string.IsNullOrWhiteSpace(outDir))
            {
                Directory.CreateDirectory(outDir);
                string filePath = Path.Combine(outDir, $"{kind.ToLowerInvariant()}.v1.schema.json");
                await File.WriteAllTextAsync(filePath, schemaJson, ct).ConfigureAwait(false);
                KiteConsole.WriteSuccess(outConsole, $"Wrote {filePath}");
            }
            else
            {
                await rawOutput.WriteLineAsync(schemaJson).ConfigureAwait(false);
            }
        }

        return 0;
    }

    internal static string? ReadOption(string[] args, string flag)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals(flag, StringComparison.OrdinalIgnoreCase))
            {
                return args[i + 1];
            }
        }
        return null;
    }

    private static void PrintUsage(IAnsiConsole console)
    {
        KiteConsole.WriteBanner(
            console,
            $"Kite Edge Server CLI v{GetVersionString()} (.NET 10)",
            "Usage: kite <command> [options]");

        static string Cmd(string name, string? opt = null, string nameStyle = "bold cyan1") =>
            string.IsNullOrWhiteSpace(opt)
                ? $"[{nameStyle}]{KiteConsole.Esc(name)}[/]"
                : $"[{nameStyle}]{KiteConsole.Esc(name)}[/] [grey]{KiteConsole.Esc(opt)}[/]";

        Table cmds = KiteConsole.CreateTable("Command", "Description");
        cmds.AddRow(Cmd("wizard", "[--home <path>]", "bold springgreen2"), "Interactive Spectre.Console setup wizard (workspace, *.site.json, *.pool.json, Admin UI, OS service)");
        cmds.AddRow(Cmd("init", "[--home <path>] [--host <name.localhost>] [--wizard]"), "Scaffold a .kite/ workspace (or launch interactive setup wizard)");
        cmds.AddRow(Cmd("paths | info", "[--home <path>]"), "Show resolved KITE_HOME, binaries, and config directory tree");
        cmds.AddRow(Cmd("ps | instances"), "List live Kite Edge Mesh instances on this host");
        cmds.AddRow(Cmd("run", "[--home <path>] [--mesh auto|leader|peer|off] [--admin-port <n>] [--admin-basic <u:p>]"), "Run Kite.Server in the foreground with optional Headless Studio");
        cmds.AddRow(Cmd("admin", "[--port <n>] [--host <ip>] [--basic <u:p>] [--token <secret>]"), "Run the Headless Web Studio standalone against a KITE_HOME");
        cmds.AddRow(Cmd("service", "<install|uninstall|start|stop|restart|status> [--dry-run]"), "Manage Kite as a Windows Service, Linux systemd unit, or macOS launchd agent");
        cmds.AddRow(Cmd("grid", "<enable|disable|status|coordinator|deploy|nodes|test|keygen>"), "Opt-in distributed sandboxed Wasm HTTP compute grid");
        cmds.AddRow(Cmd("start | stop | status", "[--home <path>]"), "Control or inspect the background Kite.Server daemon");
        cmds.AddRow(Cmd("validate | reload", "[--home <path>]"), "Validate *.site.json / *.pool.json configs or trigger atomic reload");
        cmds.AddRow(Cmd("route-test", "<url> [--home <path>]"), "Dry-run Host/SNI, virtual path, gateway, and rewrite resolution");
        cmds.AddRow(Cmd("certs status", "[--home <path>]"), "Inspect TLS PFX certificates, ACME, and mTLS policies");
        cmds.AddRow(Cmd("logs", "[--app <id>] [--level <lvl>] [--q <query>] [--tail] [--stats] [--json]"), "Query, live-tail, or inspect Log Store metrics (online or offline)");
        cmds.AddRow(Cmd("logstore", "[--port <n>] [--host <ip>] [--unix-socket <path>] [--token <secret>]"), "Run the Log Store ingestion and query server standalone");
        cmds.AddRow(Cmd("schema", "<server|pool|site|all> [--out <dir>]"), "Export v1 JSON Schemas for editor autocomplete");
        cmds.AddRow(Cmd("history | rollback", "<snapshotId> [--home <path>]"), "List automatic backups or atomically restore a previous snapshot");
        cmds.AddRow(Cmd("deploy", "--site <id> [--path <dir>] [--swap]"), "Stage and swap Blue/Green deployment slots");
        cmds.AddRow(Cmd("import", "--format <nginx|caddy|iis> --file <path> [--apply]"), "Convert Nginx, Caddy, or IIS configs into KITE_HOME");
        cmds.AddRow(Cmd("upgrade", "[--version <latest|x.y.z>] [--check] [--from-archive <zip>] [--verify-key <pub>]"), "Verify (SHA-256 + ECDSA-P384/ML-DSA-87) and swap Kite binaries cleanly");
        cmds.AddRow(Cmd("sign-url", "<path> --secret <hmac> [--expires 3600] [--method GET] [--ip <ip>]"), "Generate an expiring HMAC-SHA384 or ECDSA-P384 signed URL");
        cmds.AddRow(Cmd("fleet push", "--target <url> --sign-key <pem> [--token <secret>] [--home <path>]"), "Push a post-quantum signed config bundle to a follower Kite node");
        cmds.AddRow(Cmd("version | --version"), "Print Kite CLI version and target RID");
        console.Write(cmds);
    }

    internal static string GetVersionString()
    {
        Assembly asm = typeof(KiteCliRunner).Assembly;
        string? info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            int plusIdx = info.IndexOf('+');
            return plusIdx > 0 ? info[..plusIdx] : info;
        }

        return asm.GetName().Version?.ToString(3) ?? "1.6.0";
    }

    private static int PrintVersion(IAnsiConsole outConsole, TextWriter rawOutput)
    {
        if (outConsole.Profile.Capabilities.Ansi)
        {
            outConsole.MarkupLine($"[bold deepskyblue1]kite[/] [bold springgreen2]{KiteConsole.Esc(GetVersionString())}[/] [grey]({KiteConsole.Esc(RuntimeInformation.RuntimeIdentifier)})[/]");
        }
        else
        {
            rawOutput.WriteLine($"kite {GetVersionString()} ({RuntimeInformation.RuntimeIdentifier})");
        }
        return 0;
    }

    private static int PrintPaths(KiteHomeLayout layout, IAnsiConsole console)
    {
        KiteManagementService.KiteServerLaunchTarget? serverTarget = KiteManagementService.LocateKiteServerLaunchTarget();
        string registryDir = KiteInstanceRegistry.ResolveRegistryDirectory();
        string? processPath = Environment.ProcessPath;

        KiteConsole.WriteBanner(console, $"Kite Paths & Environment (v{GetVersionString()})");

        Table tbl = KiteConsole.CreateKeyValueTable("Component", "Resolved Path / Info");
        tbl.AddRow("[bold]Kite Version[/]", $"[springgreen2]{KiteConsole.Esc(GetVersionString())}[/] [grey]({KiteConsole.Esc(RuntimeInformation.RuntimeIdentifier)})[/]");
        tbl.AddRow("[bold]OS / Arch[/]", $"{KiteConsole.Esc(RuntimeInformation.OSDescription.Trim())} ({RuntimeInformation.ProcessArchitecture})");
        tbl.AddRow("[bold]CLI Binary[/]", KiteConsole.Esc(processPath ?? AppContext.BaseDirectory));
        tbl.AddRow("[bold]Server Target[/]", serverTarget is null
            ? "[gold1]<not found>[/]"
            : $"{KiteConsole.Esc(serverTarget.ResolvedBinaryPath)} [grey]({(serverTarget.IsNativeExecutable ? "native" : "dotnet")})[/]");
        tbl.AddRow("[bold]KITE_HOME[/]", $"[bold cyan1]{KiteConsole.Esc(layout.RootDirectory)}[/]");
        tbl.AddRow("[bold]KITE_REGISTRY_DIR[/]", KiteConsole.Esc(registryDir));
        console.Write(tbl);

        var tree = new Tree($"[bold deepskyblue1]{KiteConsole.Esc(layout.RootDirectory)}[/]");
        TreeNode cfg = tree.AddNode($"[cyan1]config[/] [grey]({KiteConsole.Esc(layout.ConfigDirectory)})[/]");
        cfg.AddNode("server.json");
        cfg.AddNode($"pools/*{KiteHomeLayout.PoolConfigExtension}");
        cfg.AddNode($"sites/*{KiteHomeLayout.SiteConfigExtension}");
        cfg.AddNode($"certs [grey]({KiteConsole.Esc(layout.CertsConfigDirectory)})[/]");
        tree.AddNode($"[cyan1]plugins[/] [grey]({KiteConsole.Esc(layout.PluginsDirectory)})[/]");
        tree.AddNode($"[cyan1]state[/] [grey]({KiteConsole.Esc(layout.StateDirectory)})[/]");
        tree.AddNode($"[cyan1]logs[/] [grey]({KiteConsole.Esc(layout.LogsDirectory)})[/]");
        console.Write(tree);

        if (OperatingSystem.IsLinux())
        {
            KiteConsole.WriteWarning(console, "Linux Privileged Ports Note: grant cap_net_bind_service=+ep on Kite.Server/kite (or run via systemd) to bind :80/:443 without fallback to :8080/:8443.");
        }

        return 0;
    }

    private static async Task<int> StartDaemonAsync(KiteHomeLayout layout, IAnsiConsole outConsole, IAnsiConsole errConsole, CancellationToken ct)
    {
        layout.EnsureDirectoriesCreated();
        var svc = new KiteManagementService(layout);
        await svc.EnsureDefaultWorkspaceSeededAsync(ct).ConfigureAwait(false);
        bool started = await svc.EnsureServerDaemonRunningAsync(ct).ConfigureAwait(false);
        if (!started)
        {
            KiteConsole.WriteError(errConsole, $"Failed to start Kite.Server background daemon for KITE_HOME '{layout.RootDirectory}'.");
            return 1;
        }

        ManagementWorkspaceSnapshot snap = await svc.GetWorkspaceSnapshotAsync(ct).ConfigureAwait(false);
        int pid = snap.ServerStatus?.ServerPid ?? 0;
        string bindings = snap.ServerStatus is { ActiveBindings.Count: > 0 }
            ? string.Join(", ", snap.ServerStatus.ActiveBindings)
            : "(initializing)";
        KiteConsole.WriteSuccess(outConsole, $"Kite.Server running in background (PID={pid}, KITE_HOME={layout.RootDirectory}, bindings=[{bindings}]).");
        return 0;
    }

    private static async Task<int> StopDaemonAsync(KiteHomeLayout layout, IAnsiConsole console, CancellationToken ct)
    {
        var svc = new KiteManagementService(layout);
        ManagementWorkspaceSnapshot snap = await svc.GetWorkspaceSnapshotAsync(ct).ConfigureAwait(false);
        if (!snap.IsServerOnline)
        {
            KiteConsole.WriteInfo(console, $"Kite.Server is not running for KITE_HOME '{layout.RootDirectory}'.");
            return 0;
        }

        int oldPid = snap.ServerStatus?.ServerPid ?? 0;
        await svc.StopServerDaemonAsync(ct).ConfigureAwait(false);
        KiteConsole.WriteSuccess(console, $"Stopped Kite.Server (PID={oldPid}) for KITE_HOME '{layout.RootDirectory}'.");
        return 0;
    }

    private static async Task<int> StatusAsync(KiteHomeLayout layout, IAnsiConsole console, CancellationToken ct)
    {
        var svc = new KiteManagementService(layout);
        ManagementWorkspaceSnapshot snap = await svc.GetWorkspaceSnapshotAsync(ct).ConfigureAwait(false);

        Table summary = KiteConsole.CreateKeyValueTable("Metric", "State");
        if (!snap.IsServerOnline || snap.ServerStatus is null)
        {
            summary.AddRow("[bold]Status[/]", KiteConsole.StateBadge(running: false, stoppedText: "Stopped"));
            summary.AddRow("[bold]KITE_HOME[/]", KiteConsole.Esc(layout.RootDirectory));
            summary.AddRow("[bold]Configured[/]", $"{snap.Sites.Count} site(s), {snap.Pools.Count} pool(s)");
            KiteConsole.WritePanel(console, "Kite Server Status", summary, KiteConsole.BrandWarn);
        }
        else
        {
            ServerStatus s = snap.ServerStatus;
            summary.AddRow("[bold]Status[/]", $"{KiteConsole.StateBadge(running: true, runningText: "Running")} [grey](PID={s.ServerPid}, role={s.MeshRole}, id={KiteConsole.Esc(s.InstanceId)})[/]");
            summary.AddRow("[bold]KITE_HOME[/]", KiteConsole.Esc(layout.RootDirectory));
            summary.AddRow("[bold]Started (UTC)[/]", $"{s.StartedAtUtc:O}");
            summary.AddRow("[bold]Bindings[/]", s.ActiveBindings.Count > 0 ? $"[cyan1]{KiteConsole.Esc(string.Join(", ", s.ActiveBindings))}[/]" : "[grey]-[/]");
            summary.AddRow("[bold]Traffic[/]", $"[springgreen2]{s.TotalRequestsProcessed:N0}[/] total requests | {snap.Sites.Count} site(s) | {snap.Pools.Count} pool(s)");
            KiteConsole.WritePanel(console, "Kite Server Status", summary, KiteConsole.BrandSuccess);
        }

        if (snap.Sites.Count > 0)
        {
            Table sitesTable = KiteConsole.CreateTable("Site", "State", "Mode", "Pool", "Bindings");
            foreach (SiteCompositeView site in snap.Sites)
            {
                bool running = site.EffectiveState == RuntimeResourceState.Started;
                string bindings = string.Join(", ", site.Config.Bindings.Select(static b => b.ToDisplayEndpoint()));
                sitesTable.AddRow(
                    $"[bold deepskyblue1]{KiteConsole.Esc(site.Config.Id)}[/]",
                    KiteConsole.StateBadge(running),
                    site.Config.RootApplication.HostingMode.ToString(),
                    $"[cyan1]{KiteConsole.Esc(site.Config.RootApplication.PoolId)}[/]",
                    KiteConsole.Esc(bindings));
            }
            console.Write(sitesTable);
        }

        return 0;
    }

    private static async Task<int> InitWorkspaceAsync(string[] args, IAnsiConsole outConsole, TextWriter rawOutput, TextWriter rawError, CancellationToken ct)
    {
        bool runWizard = args.Any(static a => a.Equals("--wizard", StringComparison.OrdinalIgnoreCase) || a.Equals("-w", StringComparison.OrdinalIgnoreCase));
        string? homeOpt = ReadOption(args, "--home");
        string targetHome = !string.IsNullOrWhiteSpace(homeOpt)
            ? Path.GetFullPath(homeOpt)
            : Path.Combine(Environment.CurrentDirectory, ".kite");

        var layout = new KiteHomeLayout(targetHome);
        if (runWizard)
        {
            return await KiteSetupWizard.RunAsync(outConsole, layout, rawOutput, rawError, ct).ConfigureAwait(false);
        }

        layout.EnsureDirectoriesCreated();

        string slug = KiteInstanceRegistry.ComputeAutoDomainSlug(targetHome);
        string? explicitHost = ReadOption(args, "--host");
        string siteHost = !string.IsNullOrWhiteSpace(explicitHost) ? explicitHost.Trim() : $"{slug}.localhost";

        var mgmt = new KiteManagementService(layout);
        await mgmt.EnsureDefaultWorkspaceSeededAsync(ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(explicitHost))
        {
            await mgmt.MutateSiteConfigAsync("default-site", site =>
            {
                site.Name = $"{slug} Local Site";
                foreach (SiteBindingConfig binding in site.Bindings)
                {
                    binding.Host = siteHost;
                }
            }, ct).ConfigureAwait(false);
        }

        var tree = new Tree($"[bold deepskyblue1]{KiteConsole.Esc(layout.RootDirectory)}[/]");
        TreeNode cfg = tree.AddNode("[cyan1]config/[/]");
        cfg.AddNode("server.json");
        cfg.AddNode($"pools/default-pool{KiteHomeLayout.PoolConfigExtension}");
        cfg.AddNode($"sites/default-site{KiteHomeLayout.SiteConfigExtension}");

        KiteConsole.WritePanel(outConsole, "Initialized Kite Workspace", tree, KiteConsole.BrandSuccess);
        KiteConsole.WriteInfo(outConsole, $"Suggested mesh host : {siteHost} (configVersion={KiteConfigVersion.Current})");
        KiteConsole.WriteInfo(outConsole, "Start server        : kite run");
        KiteConsole.WriteInfo(outConsole, "Guided setup        : kite wizard");
        return 0;
    }

    private static async Task<int> ListInstancesAsync(IAnsiConsole console, CancellationToken ct)
    {
        var registry = new KiteInstanceRegistry();
        IReadOnlyList<InstanceDescriptor> instances = await registry.ListLiveInstancesAsync(ct).ConfigureAwait(false);
        if (instances.Count == 0)
        {
            KiteConsole.WriteInfo(console, $"No live Kite instances registered in '{registry.RootDirectory}'.");
            return 0;
        }

        KiteConsole.WriteBanner(console, $"Live Kite Instances ({instances.Count})", $"Registry: {registry.RootDirectory}");

        Table tbl = KiteConsole.CreateTable("Instance ID", "Role", "PID", "Direct URL", "Hosted Domains", "Ports", "KITE_HOME");
        foreach (InstanceDescriptor inst in instances)
        {
            string roleStyle = inst.Role switch
            {
                InstanceRole.MeshLeader => "bold springgreen2",
                InstanceRole.MeshPeer => "bold cyan1",
                _ => "deepskyblue1"
            };
            string hosts = inst.HostedDomains.Count > 0 ? string.Join(", ", inst.HostedDomains) : "*";
            string ports = inst.FrontDoorPorts.Count > 0 ? string.Join(",", inst.FrontDoorPorts) : "-";
            tbl.AddRow(
                $"[bold]{KiteConsole.Esc(inst.InstanceId)}[/]",
                $"[{roleStyle}]{inst.Role}[/]",
                inst.Pid.ToString(),
                KiteConsole.Esc(inst.DirectHttpUrl ?? "-"),
                $"[cyan1]{KiteConsole.Esc(hosts)}[/]",
                KiteConsole.Esc(ports),
                $"[grey]{KiteConsole.Esc(inst.KiteHomePath)}[/]");
        }
        console.Write(tbl);

        var routes = instances.SelectMany(static i => i.PeerRoutesSummary).ToList();
        if (routes.Count > 0)
        {
            var routeTree = new Tree("[bold cyan1]Active Edge Mesh Peer Routes[/]");
            foreach (string route in routes)
            {
                routeTree.AddNode($"[springgreen2]→[/] {KiteConsole.Esc(route)}");
            }
            console.Write(routeTree);
        }

        return 0;
    }

    private static async Task<int> HistoryListAsync(KiteHomeLayout layout, IAnsiConsole console, CancellationToken ct)
    {
        var svc = new KiteManagementService(layout);
        IReadOnlyList<ConfigSnapshotSummary> snaps = await svc.History.ListSnapshotsAsync(ct).ConfigureAwait(false);

        KiteConsole.WriteBanner(console, $"Configuration History ({snaps.Count} snapshot(s))");
        if (snaps.Count == 0)
        {
            KiteConsole.WriteInfo(console, "No snapshots recorded yet.");
            return 0;
        }

        Table tbl = KiteConsole.CreateTable("Snapshot ID", "Created (UTC)", "Resource", "Reason", "SHA-256");
        foreach (ConfigSnapshotSummary s in snaps)
        {
            tbl.AddRow(
                $"[bold cyan1]{KiteConsole.Esc(s.SnapshotId)}[/]",
                $"[grey]{s.CreatedAtUtc:O}[/]",
                $"[deepskyblue1]{KiteConsole.Esc($"{s.ResourceKind}:{s.ResourceId}")}[/]",
                KiteConsole.Esc(s.Reason),
                $"[grey]{KiteConsole.Esc(s.Sha256)}[/]");
        }
        console.Write(tbl);
        return 0;
    }

    private static async Task<int> HistoryRollbackAsync(string[] args, KiteHomeLayout layout, IAnsiConsole outConsole, IAnsiConsole errConsole, CancellationToken ct)
    {
        string? snapshotId = args.Skip(1).FirstOrDefault(a => !a.StartsWith('-'));
        if (string.IsNullOrWhiteSpace(snapshotId))
        {
            KiteConsole.WriteError(errConsole, "Usage: kite rollback <snapshotId> [--home <path>]");
            return 1;
        }

        var svc = new KiteManagementService(layout);
        bool ok = await svc.RollbackSnapshotAsync(snapshotId, ct).ConfigureAwait(false);
        if (!ok)
        {
            KiteConsole.WriteError(errConsole, $"Snapshot '{snapshotId}' not found.");
            return 1;
        }

        KiteConsole.WriteSuccess(outConsole, $"Rolled back configuration to snapshot '{snapshotId}'.");
        return 0;
    }

    private static async Task<int> DeployBlueGreenAsync(string[] args, KiteHomeLayout layout, IAnsiConsole outConsole, IAnsiConsole errConsole, CancellationToken ct)
    {
        string? siteId = ReadOption(args, "--site");
        if (string.IsNullOrWhiteSpace(siteId))
        {
            KiteConsole.WriteError(errConsole, "Usage: kite deploy --site <id> [--path <dir>] [--swap]");
            return 1;
        }

        string? stagePath = ReadOption(args, "--path");
        bool doSwap = args.Any(a => a.Equals("--swap", StringComparison.OrdinalIgnoreCase));
        var svc = new KiteManagementService(layout);

        if (!string.IsNullOrWhiteSpace(stagePath))
        {
            SiteConfig? staged = await svc.StageSiteSlotAsync(siteId, Path.GetFullPath(stagePath), ct).ConfigureAwait(false);
            if (staged is null)
            {
                KiteConsole.WriteError(errConsole, $"Site '{siteId}' not found.");
                return 1;
            }
            KiteConsole.WriteInfo(outConsole, $"Staged path '{staged.RootApplication.StagingPhysicalPath}' onto standby slot for site '{siteId}' (active={staged.RootApplication.ActiveSlot}).");
        }

        if (doSwap)
        {
            SiteConfig? swapped = await svc.SwapSiteSlotAsync(siteId, ct).ConfigureAwait(false);
            if (swapped is null)
            {
                KiteConsole.WriteError(errConsole, $"Cannot swap slot for '{siteId}': no staging path configured.");
                return 1;
            }
            KiteConsole.WriteSuccess(outConsole, $"Swapped active slot for '{siteId}' -> {swapped.RootApplication.ActiveSlot} ({swapped.RootApplication.PhysicalPath}).");
        }

        return 0;
    }

    private static async Task<int> ImportLegacyCliAsync(string[] args, KiteHomeLayout layout, IAnsiConsole outConsole, IAnsiConsole errConsole, CancellationToken ct)
    {
        string? format = ReadOption(args, "--format");
        string? file = ReadOption(args, "--file");
        bool apply = args.Any(a => a.Equals("--apply", StringComparison.OrdinalIgnoreCase));

        if (string.IsNullOrWhiteSpace(format) || string.IsNullOrWhiteSpace(file) || !File.Exists(file))
        {
            KiteConsole.WriteError(errConsole, "Usage: kite import --format <nginx|caddy|iis> --file <path> [--apply]");
            return 1;
        }

        string content = await File.ReadAllTextAsync(file, ct).ConfigureAwait(false);
        var svc = new KiteManagementService(layout);
        var result = await svc.ImportLegacyConfigAsync(format, content, apply, ct).ConfigureAwait(false);

        if (result.Sites.Count > 0)
        {
            Table tbl = KiteConsole.CreateTable("Imported Site", "Pool", "Hosting Mode", "Bindings");
            foreach (SiteConfig s in result.Sites)
            {
                tbl.AddRow(
                    $"[bold cyan1]{KiteConsole.Esc(s.Id)}[/]",
                    KiteConsole.Esc(s.RootApplication.PoolId),
                    s.RootApplication.HostingMode.ToString(),
                    KiteConsole.Esc(string.Join(", ", s.Bindings.Select(static b => b.ToDisplayEndpoint()))));
            }
            outConsole.Write(tbl);
        }

        foreach (string note in result.Notes)
        {
            KiteConsole.WriteInfo(outConsole, note);
        }

        if (apply)
        {
            KiteConsole.WriteSuccess(outConsole, "Applied imported configuration to KITE_HOME.");
        }
        else
        {
            KiteConsole.WriteWarning(outConsole, "Dry-run complete. Re-run with --apply to write config files.");
        }
        return 0;
    }

    private static async Task<int> SignUrlCliAsync(string[] args, IAnsiConsole outConsole, IAnsiConsole errConsole, CancellationToken ct)
    {
        string? path = args.FirstOrDefault(static a => !a.StartsWith('-'));
        string? secret = ReadOption(args, "--secret");
        string? keyFile = ReadOption(args, "--ecdsa-key");
        string method = ReadOption(args, "--method") ?? "GET";
        string? ip = ReadOption(args, "--ip");
        int ttlSec = int.TryParse(ReadOption(args, "--expires"), out int s) ? Math.Max(1, s) : 3600;

        if (string.IsNullOrWhiteSpace(path) || (string.IsNullOrWhiteSpace(secret) && string.IsNullOrWhiteSpace(keyFile)))
        {
            KiteConsole.WriteError(errConsole, "Usage: kite sign-url <path> --secret <hmac> [--ecdsa-key <p384.pem>] [--expires 3600] [--method GET] [--ip <clientIp>]");
            return 1;
        }

        DateTimeOffset exp = DateTimeOffset.UtcNow.AddSeconds(ttlSec);
        string signed;
        if (!string.IsNullOrWhiteSpace(keyFile))
        {
            if (!File.Exists(keyFile))
            {
                KiteConsole.WriteError(errConsole, $"ECDSA P-384 private key not found: '{keyFile}'.");
                return 1;
            }
            string pem = await File.ReadAllTextAsync(keyFile, ct).ConfigureAwait(false);
            signed = Kite.Server.HttpModules.SignedUrlValidator.SignPathEcdsaP384(path, exp, pem, method, ip);
        }
        else
        {
            signed = Kite.Server.HttpModules.SignedUrlValidator.SignPathHmacSha384(path, exp, secret!, method, ip);
        }

        outConsole.MarkupLine($"[bold springgreen2]{KiteConsole.Esc(signed)}[/]");
        return 0;
    }

    private static async Task<int> FleetCliAsync(string[] args, KiteHomeLayout layout, IAnsiConsole outConsole, IAnsiConsole errConsole, CancellationToken ct)
    {
        string sub = args.Length > 0 ? args[0].Trim().ToLowerInvariant() : "help";
        if (sub != "push")
        {
            KiteConsole.WriteError(errConsole, "Usage: kite fleet push --target <http://node:port> --sign-key <key.pem> [--token <secret>] [--kem-key <pub>] [--home <path>]");
            return 1;
        }

        string? target = ReadOption(args, "--target");
        string? signKeyPath = ReadOption(args, "--sign-key");
        string? token = ReadOption(args, "--token");
        string? kemPubOpt = ReadOption(args, "--kem-key");

        if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(signKeyPath) || !File.Exists(signKeyPath))
        {
            KiteConsole.WriteError(errConsole, "Usage: kite fleet push --target <http://node:port> --sign-key <key.pem> [--token <secret>] [--kem-key <pub>] [--home <path>]");
            return 1;
        }

        string privPem = await File.ReadAllTextAsync(signKeyPath, ct).ConfigureAwait(false);
        string? kemPub = null;
        if (!string.IsNullOrWhiteSpace(kemPubOpt))
        {
            kemPub = File.Exists(kemPubOpt.Trim()) ? (await File.ReadAllTextAsync(kemPubOpt.Trim(), ct).ConfigureAwait(false)).Trim() : kemPubOpt.Trim();
        }

        SignedFleetBundleEnvelope env = await FleetConfigSyncService.CreateSignedBundleAsync(layout, privPem, kemPub, ct).ConfigureAwait(false);
        string syncUrl = $"{target.Trim().TrimEnd('/')}/__kite/fleet/sync";
        byte[] jsonBytes = JsonSerializer.SerializeToUtf8Bytes(env, FleetJsonContext.Default.SignedFleetBundleEnvelope);

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        using var req = new HttpRequestMessage(HttpMethod.Post, syncUrl)
        {
            Content = new ByteArrayContent(jsonBytes)
        };
        req.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        if (!string.IsNullOrWhiteSpace(token))
        {
            req.Headers.Add("X-Kite-Fleet-Token", token.Trim());
        }

        using HttpResponseMessage resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            KiteConsole.WriteError(errConsole, $"Fleet sync rejected ({(int)resp.StatusCode}): {body}");
            return 1;
        }

        KiteConsole.WriteSuccess(outConsole, $"Fleet bundle signed ({env.SigningSuite}) and applied to {syncUrl}: {body}");
        return 0;
    }
}
