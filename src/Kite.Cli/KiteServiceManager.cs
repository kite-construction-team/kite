using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using Kite.Core.Storage;
using Kite.Management.Core;
using Spectre.Console;

namespace Kite.Cli;

/// <summary>
/// Cross-platform OS service lifecycle manager for Kite:
/// <list type="bullet">
/// <item><description>Windows: Service Control Manager (<c>sc.exe</c>) backed by <c>AddWindowsService()</c>.</description></item>
/// <item><description>Linux: <c>systemd</c> unit (<c>Type=notify</c>) with <c>CAP_NET_BIND_SERVICE</c> and <c>systemctl</c>.</description></item>
/// <item><description>macOS: <c>launchd</c> plist (<c>/Library/LaunchDaemons</c> or <c>~/Library/LaunchAgents</c>).</description></item>
/// </list>
/// </summary>
public static class KiteServiceManager
{
    public static async Task<int> ExecuteAsync(
        string[] args,
        KiteHomeLayout layout,
        TextWriter output,
        TextWriter error,
        CancellationToken ct)
    {
        if (args.Length == 0 || args[0] is "--help" or "-h" or "help")
        {
            PrintServiceUsage(output);
            return 0;
        }

        string action = args[0].Trim().ToLowerInvariant();
        string serviceName = SanitizeServiceName(KiteCliRunner.ReadOption(args, "--name") ?? "Kite");
        bool dryRun = args.Any(static a => string.Equals(a, "--dry-run", StringComparison.OrdinalIgnoreCase));
        bool engineOnly = args.Any(static a => string.Equals(a, "--engine-only", StringComparison.OrdinalIgnoreCase));
        int? adminPort = int.TryParse(KiteCliRunner.ReadOption(args, "--admin-port"), out int ap) ? ap : null;
        string? adminBasic = KiteCliRunner.ReadOption(args, "--admin-basic") ?? KiteCliRunner.ReadOption(args, "--admin-auth");
        string? adminToken = KiteCliRunner.ReadOption(args, "--admin-token");
        string? userOverride = KiteCliRunner.ReadOption(args, "--user");

        OSPlatform os = ResolveTargetPlatform(KiteCliRunner.ReadOption(args, "--platform"));

        switch (action)
        {
            case "install":
                return await InstallAsync(
                    os, serviceName, layout.RootDirectory, engineOnly, adminPort, adminBasic, adminToken, userOverride, dryRun, output, error, ct).ConfigureAwait(false);

            case "uninstall":
            case "remove":
                return await UninstallAsync(os, serviceName, dryRun, output, error, ct).ConfigureAwait(false);

            case "start":
                return await RunLifecycleCommandAsync(os, serviceName, "start", output, error, ct).ConfigureAwait(false);

            case "stop":
                return await RunLifecycleCommandAsync(os, serviceName, "stop", output, error, ct).ConfigureAwait(false);

            case "restart":
                return await RunLifecycleCommandAsync(os, serviceName, "restart", output, error, ct).ConfigureAwait(false);

            case "status":
                return await StatusAsync(os, serviceName, layout, output, error, ct).ConfigureAwait(false);

            default:
                await error.WriteLineAsync($"Unknown service action '{args[0]}'.").ConfigureAwait(false);
                PrintServiceUsage(output);
                return 1;
        }
    }

    internal static void PrintServiceUsage(TextWriter output)
    {
        IAnsiConsole console = KiteConsole.Create(output);
        KiteConsole.WriteBanner(console, "Kite OS Service Manager", "Usage: kite service <install|uninstall|start|stop|restart|status> [options]");
        Table tbl = KiteConsole.CreateTable("Option", "Description");
        tbl.AddRow("[bold cyan1]--name <serviceName>[/]", "Service / unit identifier (default: Kite / kite)");
        tbl.AddRow("[bold cyan1]--home <path>[/]", "Explicit KITE_HOME directory");
        tbl.AddRow("[bold cyan1]--engine-only[/]", "Run Kite.Server directly instead of 'kite run'");
        tbl.AddRow("[bold cyan1]--admin-port <port>[/]", "Enable Headless Web Studio inside service");
        tbl.AddRow("[bold cyan1]--admin-basic <u:p>[/]", "Protect Headless Web Studio with Basic Auth + HttpOnly cookie");
        tbl.AddRow("[bold cyan1]--admin-token <secret>[/]", "Protect Headless Web Studio with Bearer token");
        tbl.AddRow("[bold cyan1]--dry-run[/]", "Print raw service definition / commands without modifying the host");
        console.Write(tbl);
    }

    internal static string SanitizeServiceName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "Kite";
        }

        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw.Trim())
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '_' or '.')
            {
                sb.Append(c);
            }
        }
        return sb.Length > 0 ? sb.ToString() : "Kite";
    }

    internal static (string ExecutablePath, string FixedArgs) ResolveServiceTarget(bool engineOnly)
    {
        if (engineOnly)
        {
            KiteManagementService.KiteServerLaunchTarget? target = KiteManagementService.LocateKiteServerLaunchTarget();
            if (target is not null)
            {
                return target.IsNativeExecutable
                    ? (target.ResolvedBinaryPath, string.Empty)
                    : (target.FileName, target.ArgumentsPrefix.Trim());
            }
        }

        string? procPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(procPath) &&
            !Path.GetFileNameWithoutExtension(procPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            return (Path.GetFullPath(procPath), "run");
        }

        string cliAsm = typeof(KiteCliRunner).Assembly.Location;
        string cliDir = !string.IsNullOrWhiteSpace(cliAsm) ? Path.GetDirectoryName(cliAsm) ?? AppContext.BaseDirectory : AppContext.BaseDirectory;
        string nativeCliName = OperatingSystem.IsWindows() ? "kite.exe" : "kite";
        string siblingNativeCli = Path.Combine(cliDir, nativeCliName);
        if (File.Exists(siblingNativeCli))
        {
            return (Path.GetFullPath(siblingNativeCli), "run");
        }

        if (!string.IsNullOrWhiteSpace(cliAsm) && File.Exists(cliAsm))
        {
            return (procPath ?? "dotnet", $"\"{cliAsm}\" run");
        }

        return ("kite", "run");
    }

    internal static string BuildWindowsBinPath(
        string executablePath,
        string fixedArgs,
        string homeDirectory,
        int? adminPort = null,
        string? adminBasic = null,
        string? adminToken = null)
    {
        var sb = new StringBuilder();
        sb.Append('"').Append(executablePath).Append('"');
        if (!string.IsNullOrWhiteSpace(fixedArgs))
        {
            sb.Append(' ').Append(fixedArgs.Trim());
        }
        sb.Append(" --home \"").Append(homeDirectory).Append('"');
        if (adminPort is > 0 and <= 65535)
        {
            sb.Append(" --admin-port ").Append(adminPort.Value);
        }
        if (!string.IsNullOrWhiteSpace(adminBasic))
        {
            sb.Append(" --admin-basic \"").Append(adminBasic.Replace("\"", "\\\"", StringComparison.Ordinal)).Append('"');
        }
        if (!string.IsNullOrWhiteSpace(adminToken))
        {
            sb.Append(" --admin-token \"").Append(adminToken.Replace("\"", "\\\"", StringComparison.Ordinal)).Append('"');
        }
        return sb.ToString();
    }

    internal static string BuildWindowsScCreateArgs(
        string serviceName,
        string binPath,
        string displayName = "Kite Edge Server")
    {
        string escapedBinPath = binPath.Replace("\"", "\\\"", StringComparison.Ordinal);
        return $"create \"{serviceName}\" binPath= \"{escapedBinPath}\" start= auto DisplayName= \"{displayName}\"";
    }

    internal static string BuildSystemdUnitContent(
        string serviceName,
        string executablePath,
        string fixedArgs,
        string homeDirectory,
        string runAsUser = "kite",
        int? adminPort = null,
        string? adminBasic = null,
        string? adminToken = null)
    {
        string execStart = BuildWindowsBinPath(executablePath, fixedArgs, homeDirectory, adminPort, adminBasic, adminToken);
        return $"""
            [Unit]
            Description=Kite Edge Server ({serviceName})
            After=network-online.target
            Wants=network-online.target

            [Service]
            Type=notify
            TimeoutStartSec=30
            User={runAsUser}
            Group={runAsUser}
            Environment=KITE_HOME={homeDirectory}
            ExecStart={execStart}
            Restart=on-failure
            RestartSec=3
            LimitNOFILE=1048576
            AmbientCapabilities=CAP_NET_BIND_SERVICE
            CapabilityBoundingSet=CAP_NET_BIND_SERVICE

            [Install]
            WantedBy=multi-user.target
            """;
    }

    internal static string BuildLaunchdPlist(
        string serviceName,
        string executablePath,
        string fixedArgs,
        string homeDirectory,
        int? adminPort = null,
        string? adminBasic = null,
        string? adminToken = null)
    {
        string label = $"dev.kite.{serviceName.ToLowerInvariant()}";
        var progArgs = new List<string> { executablePath };
        if (!string.IsNullOrWhiteSpace(fixedArgs))
        {
            progArgs.AddRange(fixedArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        }
        progArgs.Add("--home");
        progArgs.Add(homeDirectory);
        if (adminPort is > 0 and <= 65535)
        {
            progArgs.Add("--admin-port");
            progArgs.Add(adminPort.Value.ToString());
        }
        if (!string.IsNullOrWhiteSpace(adminBasic))
        {
            progArgs.Add("--admin-basic");
            progArgs.Add(adminBasic);
        }
        if (!string.IsNullOrWhiteSpace(adminToken))
        {
            progArgs.Add("--admin-token");
            progArgs.Add(adminToken);
        }

        string argTags = string.Join("\n        ", progArgs.Select(a => $"<string>{SecurityElement.Escape(a)}</string>"));
        string logDir = Path.Combine(homeDirectory, "logs", "server");

        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
                <key>Label</key>
                <string>{SecurityElement.Escape(label)}</string>
                <key>ProgramArguments</key>
                <array>
                    {argTags}
                </array>
                <key>EnvironmentVariables</key>
                <dict>
                    <key>KITE_HOME</key>
                    <string>{SecurityElement.Escape(homeDirectory)}</string>
                </dict>
                <key>RunAtLoad</key>
                <true/>
                <key>KeepAlive</key>
                <true/>
                <key>StandardOutPath</key>
                <string>{SecurityElement.Escape(Path.Combine(logDir, "kite-service.out.log"))}</string>
                <key>StandardErrorPath</key>
                <string>{SecurityElement.Escape(Path.Combine(logDir, "kite-service.err.log"))}</string>
            </dict>
            </plist>
            """;
    }

    private static OSPlatform ResolveTargetPlatform(string? platformFlag)
    {
        return platformFlag?.Trim().ToLowerInvariant() switch
        {
            "windows" or "win" => OSPlatform.Windows,
            "linux" => OSPlatform.Linux,
            "macos" or "osx" or "darwin" => OSPlatform.OSX,
            _ when OperatingSystem.IsWindows() => OSPlatform.Windows,
            _ when OperatingSystem.IsMacOS() => OSPlatform.OSX,
            _ => OSPlatform.Linux
        };
    }

    private static async Task<int> InstallAsync(
        OSPlatform os,
        string serviceName,
        string homeDirectory,
        bool engineOnly,
        int? adminPort,
        string? adminBasic,
        string? adminToken,
        string? userOverride,
        bool dryRun,
        TextWriter output,
        TextWriter error,
        CancellationToken ct)
    {
        (string exePath, string fixedArgs) = ResolveServiceTarget(engineOnly);

        if (os == OSPlatform.Windows)
        {
            string binPath = BuildWindowsBinPath(exePath, fixedArgs, homeDirectory, adminPort, adminBasic, adminToken);
            string createArgs = BuildWindowsScCreateArgs(serviceName, binPath);
            string descArgs = $"description \"{serviceName}\" \"Kite Edge Web Server, Reverse Proxy & TLS/ACME Host (.NET 10)\"";
            string failureArgs = $"failure \"{serviceName}\" reset= 86400 actions= restart/5000/restart/5000/restart/5000";

            if (dryRun)
            {
                await output.WriteLineAsync($"sc.exe {createArgs}").ConfigureAwait(false);
                await output.WriteLineAsync($"sc.exe {descArgs}").ConfigureAwait(false);
                await output.WriteLineAsync($"sc.exe {failureArgs}").ConfigureAwait(false);
                return 0;
            }

            new KiteHomeLayout(homeDirectory).EnsureDirectoriesCreated();
            (int code, string stdOut, string stdErr) = await ExecAsync("sc.exe", createArgs, ct).ConfigureAwait(false);
            if (code != 0)
            {
                await error.WriteLineAsync($"Failed to install Windows Service '{serviceName}' (ensure Administrator privileges): {stdErr} {stdOut}".Trim()).ConfigureAwait(false);
                return code;
            }

            _ = await ExecAsync("sc.exe", descArgs, ct).ConfigureAwait(false);
            _ = await ExecAsync("sc.exe", failureArgs, ct).ConfigureAwait(false);
            await output.WriteLineAsync($"Installed Windows Service '{serviceName}' (KITE_HOME={homeDirectory}). Start with: kite service start --name {serviceName}").ConfigureAwait(false);
            return 0;
        }

        if (os == OSPlatform.Linux)
        {
            string unitName = serviceName.ToLowerInvariant();
            string unitPath = $"/etc/systemd/system/{unitName}.service";
            string unitBody = BuildSystemdUnitContent(unitName, exePath, fixedArgs, homeDirectory, userOverride ?? "kite", adminPort, adminBasic, adminToken) + "\n";

            if (dryRun)
            {
                await output.WriteLineAsync($"# Target: {unitPath}").ConfigureAwait(false);
                await output.WriteLineAsync(unitBody).ConfigureAwait(false);
                return 0;
            }

            try
            {
                await File.WriteAllTextAsync(unitPath, unitBody, new UTF8Encoding(false), ct).ConfigureAwait(false);
                new KiteHomeLayout(homeDirectory).EnsureDirectoriesCreated();
                await ExecAsync("systemctl", "daemon-reload", ct).ConfigureAwait(false);
                await ExecAsync("systemctl", $"enable {unitName}", ct).ConfigureAwait(false);
                await output.WriteLineAsync($"Installed systemd unit {unitPath}. Start with: sudo systemctl start {unitName}").ConfigureAwait(false);
                return 0;
            }
            catch (UnauthorizedAccessException)
            {
                await error.WriteLineAsync($"Permission denied writing {unitPath}. Re-run with sudo (or pass --dry-run to inspect).").ConfigureAwait(false);
                return 1;
            }
        }

        string plistLabel = $"dev.kite.{serviceName.ToLowerInvariant()}";
        string plistDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } homeDir
            ? Path.Combine(homeDir, "Library", "LaunchAgents")
            : "/Library/LaunchDaemons";
        string plistPath = Path.Combine(plistDir, $"{plistLabel}.plist");
        string plistBody = BuildLaunchdPlist(serviceName, exePath, fixedArgs, homeDirectory, adminPort, adminBasic, adminToken) + "\n";

        if (dryRun)
        {
            await output.WriteLineAsync($"# Target: {plistPath}").ConfigureAwait(false);
            await output.WriteLineAsync(plistBody).ConfigureAwait(false);
            return 0;
        }

        Directory.CreateDirectory(plistDir);
        new KiteHomeLayout(homeDirectory).EnsureDirectoriesCreated();
        await File.WriteAllTextAsync(plistPath, plistBody, new UTF8Encoding(false), ct).ConfigureAwait(false);
        await ExecAsync("launchctl", $"load -w \"{plistPath}\"", ct).ConfigureAwait(false);
        await output.WriteLineAsync($"Installed launchd service '{plistLabel}' at {plistPath}.").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> UninstallAsync(
        OSPlatform os,
        string serviceName,
        bool dryRun,
        TextWriter output,
        TextWriter error,
        CancellationToken ct)
    {
        if (os == OSPlatform.Windows)
        {
            if (dryRun)
            {
                await output.WriteLineAsync($"sc.exe stop \"{serviceName}\"").ConfigureAwait(false);
                await output.WriteLineAsync($"sc.exe delete \"{serviceName}\"").ConfigureAwait(false);
                return 0;
            }

            _ = await ExecAsync("sc.exe", $"stop \"{serviceName}\"", ct).ConfigureAwait(false);
            (int code, string stdOut, string stdErr) = await ExecAsync("sc.exe", $"delete \"{serviceName}\"", ct).ConfigureAwait(false);
            if (code != 0)
            {
                await error.WriteLineAsync($"Failed to delete Windows Service '{serviceName}': {stdErr} {stdOut}".Trim()).ConfigureAwait(false);
                return code;
            }
            await output.WriteLineAsync($"Removed Windows Service '{serviceName}'.").ConfigureAwait(false);
            return 0;
        }

        if (os == OSPlatform.Linux)
        {
            string unitName = serviceName.ToLowerInvariant();
            string unitPath = $"/etc/systemd/system/{unitName}.service";
            if (dryRun)
            {
                await output.WriteLineAsync($"systemctl disable --now {unitName} && rm -f {unitPath} && systemctl daemon-reload").ConfigureAwait(false);
                return 0;
            }

            _ = await ExecAsync("systemctl", $"disable --now {unitName}", ct).ConfigureAwait(false);
            if (File.Exists(unitPath))
            {
                File.Delete(unitPath);
            }
            await ExecAsync("systemctl", "daemon-reload", ct).ConfigureAwait(false);
            await output.WriteLineAsync($"Removed systemd unit '{unitName}'.").ConfigureAwait(false);
            return 0;
        }

        string plistLabel = $"dev.kite.{serviceName.ToLowerInvariant()}";
        string plistPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "LaunchAgents", $"{plistLabel}.plist");
        if (dryRun)
        {
            await output.WriteLineAsync($"launchctl unload -w \"{plistPath}\" && rm -f \"{plistPath}\"").ConfigureAwait(false);
            return 0;
        }

        _ = await ExecAsync("launchctl", $"unload -w \"{plistPath}\"", ct).ConfigureAwait(false);
        if (File.Exists(plistPath))
        {
            File.Delete(plistPath);
        }
        await output.WriteLineAsync($"Removed launchd service '{plistLabel}'.").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> RunLifecycleCommandAsync(
        OSPlatform os,
        string serviceName,
        string verb,
        TextWriter output,
        TextWriter error,
        CancellationToken ct)
    {
        if (os == OSPlatform.Windows)
        {
            if (verb == "restart")
            {
                _ = await ExecAsync("sc.exe", $"stop \"{serviceName}\"", ct).ConfigureAwait(false);
                await Task.Delay(500, ct).ConfigureAwait(false);
                return await RunLifecycleCommandAsync(os, serviceName, "start", output, error, ct).ConfigureAwait(false);
            }

            (int code, string stdOut, string stdErr) = await ExecAsync("sc.exe", $"{verb} \"{serviceName}\"", ct).ConfigureAwait(false);
            if (code != 0)
            {
                await error.WriteLineAsync($"sc.exe {verb} failed: {stdErr} {stdOut}".Trim()).ConfigureAwait(false);
                return code;
            }
            await output.WriteLineAsync(stdOut.Trim()).ConfigureAwait(false);
            return 0;
        }

        if (os == OSPlatform.Linux)
        {
            (int code, string stdOut, string stdErr) = await ExecAsync("systemctl", $"{verb} {serviceName.ToLowerInvariant()}", ct).ConfigureAwait(false);
            if (code != 0)
            {
                await error.WriteLineAsync($"systemctl {verb} failed: {stdErr} {stdOut}".Trim()).ConfigureAwait(false);
                return code;
            }
            await output.WriteLineAsync($"Service '{serviceName.ToLowerInvariant()}': {verb} succeeded.").ConfigureAwait(false);
            return 0;
        }

        string label = $"dev.kite.{serviceName.ToLowerInvariant()}";
        string launchVerb = verb == "restart" ? "kickstart -k" : verb;
        (int mCode, string mOut, string mErr) = await ExecAsync("launchctl", $"{launchVerb} gui/{Environment.ProcessId}/{label}", ct).ConfigureAwait(false);
        if (mCode != 0 && verb is "start" or "stop")
        {
            (mCode, mOut, mErr) = await ExecAsync("launchctl", $"{verb} {label}", ct).ConfigureAwait(false);
        }
        if (mCode != 0)
        {
            await error.WriteLineAsync($"launchctl {verb} failed: {mErr} {mOut}".Trim()).ConfigureAwait(false);
            return mCode;
        }
        await output.WriteLineAsync($"launchd '{label}': {verb} succeeded.").ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> StatusAsync(
        OSPlatform os,
        string serviceName,
        KiteHomeLayout layout,
        TextWriter output,
        TextWriter error,
        CancellationToken ct)
    {
        if (os == OSPlatform.Windows)
        {
            (int code, string stdOut, string stdErr) = await ExecAsync("sc.exe", $"query \"{serviceName}\"", ct).ConfigureAwait(false);
            await output.WriteLineAsync(string.IsNullOrWhiteSpace(stdOut) ? stdErr.Trim() : stdOut.Trim()).ConfigureAwait(false);
            return code;
        }

        if (os == OSPlatform.Linux)
        {
            (int code, string stdOut, string stdErr) = await ExecAsync("systemctl", $"status {serviceName.ToLowerInvariant()} --no-pager", ct).ConfigureAwait(false);
            await output.WriteLineAsync(string.IsNullOrWhiteSpace(stdOut) ? stdErr.Trim() : stdOut.Trim()).ConfigureAwait(false);
            return code;
        }

        string label = $"dev.kite.{serviceName.ToLowerInvariant()}";
        (int mCode, string mOut, string mErr) = await ExecAsync("launchctl", $"list {label}", ct).ConfigureAwait(false);
        await output.WriteLineAsync(string.IsNullOrWhiteSpace(mOut) ? mErr.Trim() : mOut.Trim()).ConfigureAwait(false);
        if (mCode != 0)
        {
            await error.WriteLineAsync($"KITE_HOME fallback status directory: {layout.StateDirectory}").ConfigureAwait(false);
        }
        return mCode;
    }

    private static async Task<(int ExitCode, string StdOut, string StdErr)> ExecAsync(string fileName, string arguments, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using Process? proc = Process.Start(psi);
        if (proc is null)
        {
            return (-1, string.Empty, $"Could not start '{fileName}'.");
        }

        Task<string> outTask = proc.StandardOutput.ReadToEndAsync(ct);
        Task<string> errTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        return (proc.ExitCode, await outTask.ConfigureAwait(false), await errTask.ConfigureAwait(false));
    }
}
