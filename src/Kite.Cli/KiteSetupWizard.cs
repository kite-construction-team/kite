using System.Text;
using Kite.Core.Models;
using Kite.Core.Routing;
using Kite.Core.Storage;
using Kite.Management.Core;
using Spectre.Console;

namespace Kite.Cli;

/// <summary>
/// Interactive <c>Spectre.Console</c> guided setup wizard (<c>kite wizard</c> / <c>kite init --wizard</c>)
/// for scaffolding workspaces, multi-binding sites (<c>*.site.json</c>), pools (<c>*.pool.json</c>),
/// Headless Web Studio authentication, and OS service definitions.
/// </summary>
public static class KiteSetupWizard
{
    public static async Task<int> RunAsync(
        IAnsiConsole console,
        KiteHomeLayout defaultLayout,
        TextWriter rawOutput,
        TextWriter rawError,
        CancellationToken ct = default)
    {
        if (!console.Profile.Capabilities.Interactive || !console.Profile.Capabilities.Ansi)
        {
            KiteConsole.WriteError(console, "Interactive wizard requires a TTY terminal with ANSI support. Use flags like 'kite init --home <path> --host <name.localhost>' in non-interactive shells.");
            return 1;
        }

        KiteConsole.WriteBanner(
            console,
            $"Kite Setup Wizard v{KiteCliRunner.GetVersionString()}",
            "Guided configuration for workspaces, *.site.json sites, *.pool.json pools, Headless Studio, and OS services.");
        console.WriteLine();

        const string modeWorkspace = "New Workspace & Site Setup (recommended)";
        const string modeAddSite = "Add a Site (*.site.json) to Existing Workspace";
        const string modeAdminUi = "Configure Headless Web Studio (Admin UI)";
        const string modeGrid = "Opt Into Kite Grid (Sandboxed Wasm HTTP Compute)";
        const string modeService = "Install or Preview OS Service (Windows / systemd / launchd)";

        string mode = console.Prompt(
            new SelectionPrompt<string>()
                .Title("[bold cyan1]What would you like to configure?[/]")
                .HighlightStyle(new Style(Color.DeepSkyBlue1, decoration: Decoration.Bold))
                .AddChoices(modeWorkspace, modeAddSite, modeAdminUi, modeGrid, modeService));

        string targetHome = console.Prompt(
            new TextPrompt<string>("[cyan1]KITE_HOME workspace directory[/]:")
                .DefaultValue(defaultLayout.RootDirectory)
                .Validate(static path => !string.IsNullOrWhiteSpace(path)
                    ? ValidationResult.Success()
                    : ValidationResult.Error("[red]Workspace path cannot be empty.[/]")));

        var layout = new KiteHomeLayout(Path.GetFullPath(targetHome.Trim()));
        layout.EnsureDirectoriesCreated();

        return mode switch
        {
            modeWorkspace => await RunSiteAndWorkspaceWizardAsync(console, layout, seedWorkspace: true, ct).ConfigureAwait(false),
            modeAddSite => await RunSiteAndWorkspaceWizardAsync(console, layout, seedWorkspace: false, ct).ConfigureAwait(false),
            modeAdminUi => await RunAdminUiWizardAsync(console, layout, ct).ConfigureAwait(false),
            modeGrid => await RunGridOptInWizardAsync(console, layout, ct).ConfigureAwait(false),
            modeService => await RunServiceWizardAsync(console, layout, rawOutput, rawError, ct).ConfigureAwait(false),
            _ => 0
        };
    }

    private static async Task<int> RunSiteAndWorkspaceWizardAsync(
        IAnsiConsole console,
        KiteHomeLayout layout,
        bool seedWorkspace,
        CancellationToken ct)
    {
        var mgmt = new KiteManagementService(layout);
        if (seedWorkspace)
        {
            await mgmt.EnsureDefaultWorkspaceSeededAsync(ct).ConfigureAwait(false);
        }

        string defaultSiteId = seedWorkspace ? "default-site" : "my-app";
        string siteId = SanitizeId(console.Prompt(
            new TextPrompt<string>("[cyan1]Site ID[/] [grey](saved as config/sites/<id>.site.json)[/]:")
                .DefaultValue(defaultSiteId)
                .Validate(static v => !string.IsNullOrWhiteSpace(v)
                    ? ValidationResult.Success()
                    : ValidationResult.Error("[red]Site ID is required.[/]"))));

        string siteName = console.Prompt(
            new TextPrompt<string>("[cyan1]Site display name[/]:")
                .DefaultValue($"{siteId} Web Site"));

        WorkloadHostingMode hostingMode = console.Prompt(
            new SelectionPrompt<WorkloadHostingMode>()
                .Title("[bold cyan1]Select workload hosting mode[/]:")
                .HighlightStyle(new Style(Color.DeepSkyBlue1, decoration: Decoration.Bold))
                .UseConverter(static m => m switch
                {
                    WorkloadHostingMode.StaticOnly => "StaticOnly             — Zero-alloc static files & SPA hosting",
                    WorkloadHostingMode.OutOfProcessProxy => "OutOfProcessProxy      — Supervise Node.js, Python, Go, Java, or .NET",
                    WorkloadHostingMode.ExternalReverseProxy => "ExternalReverseProxy   — L7 reverse proxy to an existing HTTP backend",
                    WorkloadHostingMode.KiteWorkerIpc => "KiteWorkerIpc          — High-speed .NET Named Pipe / UDS worker IPC",
                    _ => m.ToString()
                })
                .AddChoices(
                    WorkloadHostingMode.StaticOnly,
                    WorkloadHostingMode.OutOfProcessProxy,
                    WorkloadHostingMode.ExternalReverseProxy,
                    WorkloadHostingMode.KiteWorkerIpc));

        string defaultPhysicalPath = Path.Combine(layout.RootDirectory, "wwwroot", siteId);
        string physicalPath = console.Prompt(
            new TextPrompt<string>("[cyan1]Physical root directory[/]:")
                .DefaultValue(defaultPhysicalPath));

        string? executable = null;
        string? arguments = null;
        string? entryPoint = null;
        string? upstreamUrl = null;

        if (hostingMode == WorkloadHostingMode.OutOfProcessProxy)
        {
            executable = console.Prompt(
                new TextPrompt<string>("[cyan1]Process executable[/] [grey](e.g. node, python, dotnet)[/]:")
                    .DefaultValue("node"));
            arguments = console.Prompt(
                new TextPrompt<string>("[cyan1]Process arguments[/] [grey](supports {port} / {url})[/]:")
                    .DefaultValue("server.js"));
        }
        else if (hostingMode == WorkloadHostingMode.ExternalReverseProxy)
        {
            upstreamUrl = console.Prompt(
                new TextPrompt<string>("[cyan1]Upstream backend URL[/]:")
                    .DefaultValue("http://127.0.0.1:5000")
                    .Validate(static u => Uri.TryCreate(u, UriKind.Absolute, out _)
                        ? ValidationResult.Success()
                        : ValidationResult.Error("[red]Enter a valid absolute URL (e.g. http://127.0.0.1:5000).[/]")));
        }
        else if (hostingMode == WorkloadHostingMode.KiteWorkerIpc)
        {
            entryPoint = console.Prompt(
                new TextPrompt<string>("[cyan1]Worker entry-point DLL[/]:")
                    .DefaultValue("App.dll"));
        }

        // Bindings collection (supports adding multiple localhost or domain bindings cleanly)
        var bindings = new List<SiteBindingConfig>();
        int primaryPort = console.Prompt(
            new TextPrompt<int>("[cyan1]Primary HTTP listen port[/]:")
                .DefaultValue(8080)
                .Validate(static p => p is >= 1 and <= 65535
                    ? ValidationResult.Success()
                    : ValidationResult.Error("[red]Port must be between 1 and 65535.[/]")));

        string slug = KiteInstanceRegistry.ComputeAutoDomainSlug(layout.RootDirectory);
        string primaryHostRaw = console.Prompt(
            new TextPrompt<string>("[cyan1]Primary Host header[/] [grey](* for any, localhost, or name.localhost)[/]:")
                .DefaultValue($"{slug}.localhost"));
        string primaryHost = HostRouteTable.NormalizeConfiguredHost(primaryHostRaw);
        bindings.Add(new SiteBindingConfig
        {
            Protocol = "http",
            IpAddress = "*",
            Port = primaryPort,
            Host = string.IsNullOrWhiteSpace(primaryHost) ? "*" : primaryHost
        });

        while (console.Confirm("[cyan1]Add another HTTP binding[/] [grey](e.g. additional localhost port or hostname)[/]?", defaultValue: false))
        {
            int extraPort = console.Prompt(
                new TextPrompt<int>("  [cyan1]Additional HTTP port[/]:")
                    .DefaultValue(primaryPort == 8080 ? 8081 : primaryPort + 1)
                    .Validate(static p => p is >= 1 and <= 65535
                        ? ValidationResult.Success()
                        : ValidationResult.Error("[red]Port must be between 1 and 65535.[/]")));

            string extraHostRaw = console.Prompt(
                new TextPrompt<string>("  [cyan1]Additional Host header[/]:")
                    .DefaultValue("localhost"));
            string extraHost = HostRouteTable.NormalizeConfiguredHost(extraHostRaw);

            bindings.Add(new SiteBindingConfig
            {
                Protocol = "http",
                IpAddress = "*",
                Port = extraPort,
                Host = string.IsNullOrWhiteSpace(extraHost) ? "*" : extraHost
            });
        }

        if (console.Confirm("[cyan1]Enable HTTPS binding (TLS 1.3 + optional HTTP/3)[/]?", defaultValue: false))
        {
            int httpsPort = console.Prompt(
                new TextPrompt<int>("  [cyan1]HTTPS listen port[/]:")
                    .DefaultValue(8443)
                    .Validate(static p => p is >= 1 and <= 65535
                        ? ValidationResult.Success()
                        : ValidationResult.Error("[red]Port must be between 1 and 65535.[/]")));
            bool enableH3 = console.Confirm("  [cyan1]Allow HTTP/3 (QUIC)?[/]", defaultValue: true);

            bindings.Add(new SiteBindingConfig
            {
                Protocol = "https",
                IpAddress = "*",
                Port = httpsPort,
                Host = string.IsNullOrWhiteSpace(primaryHost) || primaryHost == "*" ? "localhost" : primaryHost,
                Tls = new SiteTlsConfig
                {
                    UseSelfSignedDevelopmentCert = true,
                    AllowHttp2 = true,
                    AllowHttp3 = enableH3
                }
            });
        }

        // Application Pool
        string poolId = "default-pool";
        ApplicationPoolConfig? customPool = null;
        if (hostingMode is WorkloadHostingMode.OutOfProcessProxy or WorkloadHostingMode.KiteWorkerIpc ||
            console.Confirm("[cyan1]Create a dedicated Application Pool (*.pool.json) for this site?[/]", defaultValue: false))
        {
            poolId = SanitizeId(console.Prompt(
                new TextPrompt<string>("[cyan1]Application Pool ID[/] [grey](saved as config/pools/<id>.pool.json)[/]:")
                    .DefaultValue($"{siteId}-pool")));

            int workers = console.Prompt(
                new TextPrompt<int>("[cyan1]Worker process count[/]:")
                    .DefaultValue(1)
                    .Validate(static w => w is >= 0 and <= 64
                        ? ValidationResult.Success()
                        : ValidationResult.Error("[red]Worker count must be between 0 and 64.[/]")));

            PoolGcMode gcMode = console.Prompt(
                new SelectionPrompt<PoolGcMode>()
                    .Title("[bold cyan1]Select .NET GC mode[/]:")
                    .AddChoices(PoolGcMode.DatasServer, PoolGcMode.Server, PoolGcMode.Workstation));

            customPool = new ApplicationPoolConfig
            {
                Id = poolId,
                Name = $"{siteName} Pool",
                DesiredState = DesiredResourceState.Started,
                ProcessModel = new PoolProcessModelConfig
                {
                    WorkerCount = workers,
                    MinWorkers = workers,
                    MaxWorkers = Math.Max(workers, 4),
                    GcMode = gcMode
                }
            };
        }

        // Features multi-select
        const string featCompression = "Compression (Brotli / Zstd / Gzip)";
        const string featSpa = "SPA Fallback (/index.html)";
        const string featHttpsRedirect = "Automatic HTTP -> HTTPS Redirect";
        const string featRateLimit = "Rate Limiting (100 req / 60s)";
        const string featWaf = "Edge WAF Protection";
        const string featCaching = "In-Memory Output Caching";

        List<string> selectedFeatures = console.Prompt(
            new MultiSelectionPrompt<string>()
                .Title("[bold cyan1]Select site-level features to enable[/] [grey](space to toggle, enter to confirm)[/]:")
                .NotRequired()
                .InstructionsText("[grey](Press [deepskyblue1]<space>[/] to toggle, [springgreen2]<enter>[/] to continue)[/]")
                .AddChoices(featCompression, featSpa, featHttpsRedirect, featRateLimit, featWaf, featCaching)
                .Select(featCompression)
                .Select(featCaching));

        bool configureAdmin = seedWorkspace &&
            console.Confirm("[cyan1]Enable Headless Web Studio (Admin UI) in server.json?[/]", defaultValue: false);
        AdminUiConfig? adminUiUpdate = null;
        if (configureAdmin)
        {
            adminUiUpdate = PromptAdminUiConfig(console, new AdminUiConfig());
        }

        var siteConfig = new SiteConfig
        {
            Id = siteId,
            Name = siteName.Trim(),
            DesiredState = DesiredResourceState.Started,
            Bindings = bindings,
            RootApplication = new SiteApplicationConfig
            {
                Path = "/",
                PoolId = poolId,
                PhysicalPath = Path.GetFullPath(physicalPath.Trim()),
                HostingMode = hostingMode,
                Executable = executable,
                Arguments = arguments,
                EntryPoint = entryPoint,
                UpstreamUrl = upstreamUrl
            },
            Features = new SiteFeaturesConfig
            {
                InheritServerDefaults = false,
                Compression = new SiteCompressionConfig { Enabled = selectedFeatures.Contains(featCompression) },
                SpaFallback = new SpaFallbackConfig { Enabled = selectedFeatures.Contains(featSpa) },
                Caching = new SiteCachingConfig { Enabled = selectedFeatures.Contains(featCaching) },
                RateLimiting = new RateLimitingConfig { Enabled = selectedFeatures.Contains(featRateLimit) },
                EdgeWaf = new EdgeWafConfig { Enabled = selectedFeatures.Contains(featWaf) },
                TlsPolicy = new TlsPolicyConfig { RedirectHttpToHttps = selectedFeatures.Contains(featHttpsRedirect) }
            }
        };

        // Summary Review Table
        console.WriteLine();
        Table review = KiteConsole.CreateKeyValueTable("Setting", "Configured Value");
        review.AddRow("[bold]KITE_HOME[/]", KiteConsole.Esc(layout.RootDirectory));
        review.AddRow("[bold]Site File[/]", $"[cyan1]config/sites/{KiteConsole.Esc(siteConfig.Id)}.site.json[/]");
        review.AddRow("[bold]Pool File[/]", $"[cyan1]config/pools/{KiteConsole.Esc(poolId)}.pool.json[/]");
        review.AddRow("[bold]Hosting Mode[/]", $"[deepskyblue1]{siteConfig.RootApplication.HostingMode}[/]");
        review.AddRow("[bold]Physical Path[/]", KiteConsole.Esc(siteConfig.RootApplication.PhysicalPath));
        review.AddRow("[bold]Bindings[/]", KiteConsole.Esc(string.Join(", ", siteConfig.Bindings.Select(static b => b.ToDisplayEndpoint()))));
        review.AddRow("[bold]Features[/]", selectedFeatures.Count > 0 ? KiteConsole.Esc(string.Join(", ", selectedFeatures)) : "[grey]None[/]");
        if (adminUiUpdate is not null)
        {
            review.AddRow("[bold]Headless Studio[/]", $"[springgreen2]http://{KiteConsole.Esc(adminUiUpdate.ListenHost)}:{adminUiUpdate.Port}[/] (user={KiteConsole.Esc(adminUiUpdate.BasicAuthUsername)})");
        }

        KiteConsole.WritePanel(console, "Configuration Summary", review, KiteConsole.BrandAccent);

        if (!console.Confirm("[bold springgreen2]Write configuration files to disk now?[/]", defaultValue: true))
        {
            KiteConsole.WriteWarning(console, "Wizard cancelled. No files were modified.");
            return 0;
        }

        if (customPool is not null)
        {
            await mgmt.SavePoolConfigAsync(customPool, ct).ConfigureAwait(false);
        }

        if (siteConfig.RootApplication.HostingMode == WorkloadHostingMode.StaticOnly)
        {
            Directory.CreateDirectory(siteConfig.RootApplication.PhysicalPath);
            string indexFile = Path.Combine(siteConfig.RootApplication.PhysicalPath, "index.html");
            if (!File.Exists(indexFile))
            {
                await File.WriteAllTextAsync(
                    indexFile,
                    $"<!DOCTYPE html><html><head><meta charset=\"utf-8\"/><title>{siteConfig.Name}</title></head><body><h1>{siteConfig.Name}</h1><p>Served by Kite Edge Server.</p></body></html>",
                    ct).ConfigureAwait(false);
            }
        }

        await mgmt.SaveSiteConfigAsync(siteConfig, ct).ConfigureAwait(false);

        if (adminUiUpdate is not null)
        {
            await mgmt.MutateServerConfigAsync(srv => srv.AdminUi = adminUiUpdate, ct).ConfigureAwait(false);
        }

        var tree = new Tree($"[bold deepskyblue1]{KiteConsole.Esc(layout.RootDirectory)}[/]");
        TreeNode cfgNode = tree.AddNode("[cyan1]config/[/]");
        cfgNode.AddNode("server.json");
        cfgNode.AddNode($"[cyan1]pools/[/]{KiteConsole.Esc(poolId)}.pool.json");
        cfgNode.AddNode($"[cyan1]sites/[/]{KiteConsole.Esc(siteConfig.Id)}.site.json");

        console.WriteLine();
        console.Write(tree);
        console.WriteLine();
        KiteConsole.WriteSuccess(console, $"Workspace configured successfully at '{layout.RootDirectory}'.");
        KiteConsole.WriteInfo(console, $"Validate : kite validate --home \"{layout.RootDirectory}\"");
        KiteConsole.WriteInfo(console, $"Run      : kite run --home \"{layout.RootDirectory}\"");
        return 0;
    }

    private static async Task<int> RunAdminUiWizardAsync(
        IAnsiConsole console,
        KiteHomeLayout layout,
        CancellationToken ct)
    {
        var mgmt = new KiteManagementService(layout);
        await mgmt.EnsureDefaultWorkspaceSeededAsync(ct).ConfigureAwait(false);
        ManagementWorkspaceSnapshot snap = await mgmt.GetWorkspaceSnapshotAsync(ct).ConfigureAwait(false);

        AdminUiConfig updated = PromptAdminUiConfig(console, snap.ServerConfig.AdminUi);
        await mgmt.MutateServerConfigAsync(srv => srv.AdminUi = updated, ct).ConfigureAwait(false);

        KiteConsole.WriteSuccess(console, $"Saved Headless Web Studio config to {layout.ServerConfigPath}.");
        KiteConsole.WriteInfo(console, $"URL: http://{updated.ListenHost}:{updated.Port} (Basic Auth user='{updated.BasicAuthUsername}', HttpOnly cookie={(updated.EnableSessionCookie ? "on" : "off")})");
        return 0;
    }

    private static AdminUiConfig PromptAdminUiConfig(IAnsiConsole console, AdminUiConfig current)
    {
        int port = console.Prompt(
            new TextPrompt<int>("[cyan1]Admin UI port[/]:")
                .DefaultValue(current.Port > 0 ? current.Port : 9090)
                .Validate(static p => p is >= 1 and <= 65535
                    ? ValidationResult.Success()
                    : ValidationResult.Error("[red]Port must be between 1 and 65535.[/]")));

        string host = console.Prompt(
            new TextPrompt<string>("[cyan1]Listen host[/] [grey](loopback 127.0.0.1 recommended)[/]:")
                .DefaultValue(string.IsNullOrWhiteSpace(current.ListenHost) ? "127.0.0.1" : current.ListenHost));

        string username = console.Prompt(
            new TextPrompt<string>("[cyan1]Basic Auth username[/]:")
                .DefaultValue(string.IsNullOrWhiteSpace(current.BasicAuthUsername) ? "admin" : current.BasicAuthUsername));

        string password = console.Prompt(
            new TextPrompt<string>("[cyan1]Basic Auth password[/]:")
                .PromptStyle("red")
                .Secret()
                .Validate(static p => p.Length >= 4
                    ? ValidationResult.Success()
                    : ValidationResult.Error("[red]Password must be at least 4 characters.[/]")));

        bool enableCookie = console.Confirm("[cyan1]Issue HMAC-signed HttpOnly session cookie after login?[/]", defaultValue: true);

        return new AdminUiConfig
        {
            Enabled = true,
            Port = port,
            ListenHost = host.Trim(),
            BasicAuthUsername = username.Trim(),
            BasicAuthPassword = password,
            EnableSessionCookie = enableCookie,
            SessionCookieMaxAgeSeconds = current.SessionCookieMaxAgeSeconds > 0 ? current.SessionCookieMaxAgeSeconds : 28_800,
            SessionCookieName = string.IsNullOrWhiteSpace(current.SessionCookieName) ? "kite_admin_session" : current.SessionCookieName
        };
    }

    private static async Task<int> RunGridOptInWizardAsync(
        IAnsiConsole console,
        KiteHomeLayout layout,
        CancellationToken ct)
    {
        KiteConsole.WritePanel(
            console,
            "Kite Grid Opt-In Consent",
            "Enabling Kite Grid lets this node execute [bold]sandboxed WebAssembly HTTP edge workers[/] dispatched by your chosen Coordinator.\n" +
            "[grey]• Hard limits: CPU fuel cap, wall-clock timeout, linear memory cap, zero disk/network access.\n• Auto-yields whenever your own hosted sites receive heavy traffic.[/]",
            KiteConsole.BrandAccent);

        if (!console.Confirm("[bold cyan1]Contribute spare sandboxed CPU capacity to a Kite Grid Coordinator?[/]", defaultValue: false))
        {
            KiteConsole.WriteInfo(console, "Kite Grid remains disabled.");
            return 0;
        }

        string coordinatorUrl = console.Prompt(
            new TextPrompt<string>("[cyan1]Coordinator WebSocket or HTTP URL[/]:")
                .DefaultValue("ws://127.0.0.1:8480/__kite/grid/ws")
                .Validate(static u => Uri.TryCreate(u, UriKind.Absolute, out _)
                    ? ValidationResult.Success()
                    : ValidationResult.Error("[red]Enter a valid ws://, wss://, http://, or https:// URL.[/]")));

        string region = console.Prompt(
            new TextPrompt<string>("[cyan1]Node region label[/] [grey](e.g. eu-central, us-east)[/]:")
                .DefaultValue("default"));

        int maxJobs = console.Prompt(
            new TextPrompt<int>("[cyan1]Max concurrent Wasm jobs[/]:")
                .DefaultValue(4)
                .Validate(static n => n is >= 1 and <= 64
                    ? ValidationResult.Success()
                    : ValidationResult.Error("[red]Must be between 1 and 64.[/]")));

        int maxMemMb = console.Prompt(
            new TextPrompt<int>("[cyan1]Max linear memory per job (MB)[/]:")
                .DefaultValue(16)
                .Validate(static n => n is >= 1 and <= 256
                    ? ValidationResult.Success()
                    : ValidationResult.Error("[red]Must be between 1 and 256 MB.[/]")));

        bool requireSigned = console.Confirm("[cyan1]Require ECDSA-signed Wasm modules?[/]", defaultValue: true);

        var svc = new KiteManagementService(layout);
        await svc.EnsureDefaultWorkspaceSeededAsync(ct).ConfigureAwait(false);
        await svc.MutateServerConfigAsync(srv =>
        {
            srv.Grid.Enabled = true;
            srv.Grid.CoordinatorUrl = Kite.Grid.KiteGridNodeAgent.NormalizeWebSocketUri(coordinatorUrl).ToString();
            srv.Grid.Region = region.Trim();
            srv.Grid.MaxConcurrentJobs = maxJobs;
            srv.Grid.MaxMemoryMbPerJob = maxMemMb;
            srv.Grid.RequireSignedModules = requireSigned;
        }, ct).ConfigureAwait(false);

        KiteConsole.WriteSuccess(console, $"Kite Grid contributor enabled in {layout.ServerConfigPath}.");
        KiteConsole.WriteInfo(console, $"Start with: kite run --home \"{layout.RootDirectory}\"");
        return 0;
    }

    private static async Task<int> RunServiceWizardAsync(
        IAnsiConsole console,
        KiteHomeLayout layout,
        TextWriter rawOutput,
        TextWriter rawError,
        CancellationToken ct)
    {
        string serviceName = console.Prompt(
            new TextPrompt<string>("[cyan1]OS service name[/]:")
                .DefaultValue("Kite"));

        string platform = console.Prompt(
            new SelectionPrompt<string>()
                .Title("[bold cyan1]Target OS service manager[/]:")
                .AddChoices("auto", "windows", "linux", "macos"));

        bool engineOnly = console.Confirm("[cyan1]Use --engine-only (invoke Kite.Server directly instead of 'kite run')?[/]", defaultValue: false);
        bool dryRun = console.Confirm("[cyan1]Preview only (--dry-run without modifying the host)?[/]", defaultValue: true);

        var serviceArgs = new List<string> { "install", "--name", serviceName, "--home", layout.RootDirectory };
        if (platform != "auto")
        {
            serviceArgs.Add("--platform");
            serviceArgs.Add(platform);
        }
        if (engineOnly)
        {
            serviceArgs.Add("--engine-only");
        }
        if (dryRun)
        {
            serviceArgs.Add("--dry-run");
        }

        return await KiteServiceManager.ExecuteAsync([.. serviceArgs], layout, rawOutput, rawError, ct).ConfigureAwait(false);
    }

    private static string SanitizeId(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw.Trim())
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '_' or '.')
            {
                sb.Append(char.ToLowerInvariant(c));
            }
            else if (c == ' ')
            {
                sb.Append('-');
            }
        }
        return sb.Length > 0 ? sb.ToString() : "site";
    }
}
