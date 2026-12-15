using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Kite.Core.Memory;
using Kite.Core.Models;
using Kite.Core.Routing;
using Kite.Core.Serialization;
using Kite.Core.Storage;
using Kite.Management.Core.Importers;
using Microsoft.AspNetCore.Http;

namespace Kite.Management.Core;

public sealed record PoolCompositeView(
    ApplicationPoolConfig Config,
    ApplicationPoolStatus? Status,
    bool IsServerOnline = true)
{
    public RuntimeResourceState EffectiveState =>
        IsServerOnline && Status is not null
            ? Status.ActualState
            : RuntimeResourceState.Stopped;
}

public sealed record SiteCompositeView(
    SiteConfig Config,
    SiteStatus? Status,
    bool IsServerOnline = true)
{
    public RuntimeResourceState EffectiveState =>
        IsServerOnline && Status is not null
            ? Status.ActualState
            : RuntimeResourceState.Stopped;
}

public sealed record ManagementWorkspaceSnapshot(
    string KiteHomePath,
    ServerConfig ServerConfig,
    ServerStatus? ServerStatus,
    IReadOnlyList<PoolCompositeView> Pools,
    IReadOnlyList<SiteCompositeView> Sites,
    bool IsServerOnline = false);

/// <summary>
/// Platform-agnostic management service for reading <c>state/*.status.json</c> and atomically mutating
/// <c>config/*.json</c> without opening any control socket to <c>Kite.Server</c>.
/// </summary>
public sealed class KiteManagementService
{
    private readonly KiteHomeLayout _layout;
    private ManagementWorkspaceSnapshot? _cachedSnapshot;
    private long _cachedAtTick;
    private long _cachedFingerprint;
    private long _cachedConfigFingerprint;
    private ServerConfig? _cachedServerConfig;
    private IReadOnlyList<ApplicationPoolConfig>? _cachedPoolConfigs;
    private IReadOnlyList<SiteConfig>? _cachedSiteConfigs;

    public KiteManagementService(KiteHomeLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        _layout = layout;
        _layout.EnsureDirectoriesCreated();
        History = new ConfigSnapshotHistoryService(layout);
    }

    public KiteHomeLayout Layout => _layout;
    public ConfigSnapshotHistoryService History { get; }

    public void InvalidateCache()
    {
        Interlocked.Exchange(ref _cachedAtTick, 0);
        Interlocked.Exchange(ref _cachedConfigFingerprint, 0);
    }

    public async ValueTask EnsureDefaultWorkspaceSeededAsync(CancellationToken ct = default)
    {
        _layout.EnsureDirectoriesCreated();

        if (!File.Exists(_layout.ServerConfigPath))
        {
            await AtomicJsonStore.WriteAtomicAsync(
                _layout.ServerConfigPath,
                new ServerConfig(),
                KiteJsonContext.Default.ServerConfig,
                ct).ConfigureAwait(false);
        }

        if (!Directory.EnumerateFiles(_layout.PoolsConfigDirectory, KiteHomeLayout.PoolConfigSearchPattern).Any())
        {
            var defaultPool = new ApplicationPoolConfig
            {
                Id = "default-pool",
                Name = "Default Application Pool",
                DesiredState = DesiredResourceState.Started,
                RecycleVersion = 1,
                ProcessModel = new PoolProcessModelConfig
                {
                    WorkerCount = 2,
                    IdleTimeoutMinutes = 20,
                    GcMode = PoolGcMode.DatasServer
                }
            };

            await AtomicJsonStore.WriteAtomicAsync(
                _layout.GetPoolConfigPath(defaultPool.Id),
                defaultPool,
                KiteJsonContext.Default.ApplicationPoolConfig,
                ct).ConfigureAwait(false);
        }

        if (!Directory.EnumerateFiles(_layout.SitesConfigDirectory, KiteHomeLayout.SiteConfigSearchPattern).Any())
        {
            string defaultStaticRoot = Path.Combine(_layout.RootDirectory, "wwwroot", "default-site");
            Directory.CreateDirectory(defaultStaticRoot);
            string indexPath = Path.Combine(defaultStaticRoot, "index.html");
            if (!File.Exists(indexPath))
            {
                await File.WriteAllTextAsync(
                    indexPath,
                    "<!DOCTYPE html><html><head><title>Kite Default Site</title></head><body><h1>Welcome to Kite Web Server</h1></body></html>",
                    ct).ConfigureAwait(false);
            }

            var defaultSite = new SiteConfig
            {
                Id = "default-site",
                Name = "Default Web Site",
                DesiredState = DesiredResourceState.Started,
                Bindings =
                [
                    new SiteBindingConfig { Protocol = "http", IpAddress = "*", Port = 80, Host = "*" },
                    new SiteBindingConfig
                    {
                        Protocol = "https",
                        IpAddress = "*",
                        Port = 443,
                        Host = "localhost",
                        Tls = new SiteTlsConfig { UseSelfSignedDevelopmentCert = true, AllowHttp2 = true }
                    }
                ],
                RootApplication = new SiteApplicationConfig
                {
                    Path = "/",
                    PoolId = "default-pool",
                    PhysicalPath = defaultStaticRoot,
                    HostingMode = WorkloadHostingMode.StaticOnly
                }
            };

            await AtomicJsonStore.WriteAtomicAsync(
                _layout.GetSiteConfigPath(defaultSite.Id),
                defaultSite,
                KiteJsonContext.Default.SiteConfig,
                ct).ConfigureAwait(false);
        }
    }

    public async ValueTask<ManagementWorkspaceSnapshot> GetWorkspaceSnapshotAsync(CancellationToken ct = default)
    {
        long nowTick = Environment.TickCount64;
        long configFingerprint = ComputeConfigTimestampFingerprint();
        long currentFingerprint = (configFingerprint * 31) + File.GetLastWriteTimeUtc(_layout.ServerStatusPath).Ticks;
        if (_cachedSnapshot is { } cached &&
            (cached.IsServerOnline || !File.Exists(_layout.ServerStatusPath)) &&
            nowTick - Volatile.Read(ref _cachedAtTick) < 1000 &&
            currentFingerprint == Volatile.Read(ref _cachedFingerprint))
        {
            return cached;
        }

        ServerConfig serverCfg;
        IReadOnlyList<ApplicationPoolConfig> poolConfigs;
        IReadOnlyList<SiteConfig> siteConfigs;

        if (_cachedServerConfig is not null &&
            _cachedPoolConfigs is not null &&
            _cachedSiteConfigs is not null &&
            configFingerprint == Volatile.Read(ref _cachedConfigFingerprint))
        {
            serverCfg = _cachedServerConfig;
            poolConfigs = _cachedPoolConfigs;
            siteConfigs = _cachedSiteConfigs;
        }
        else
        {
            var (loadedServerCfg, _) = await AtomicJsonStore.ReadWithHashAsync(
                _layout.ServerConfigPath,
                KiteJsonContext.Default.ServerConfig,
                ct).ConfigureAwait(false);
            serverCfg = loadedServerCfg ?? new ServerConfig();

            var poolsById = new Dictionary<string, (ApplicationPoolConfig Config, string FilePath, DateTime LastWriteUtc)>(StringComparer.OrdinalIgnoreCase);
            if (Directory.Exists(_layout.PoolsConfigDirectory))
            {
                foreach (string file in Directory.EnumerateFiles(_layout.PoolsConfigDirectory, KiteHomeLayout.PoolConfigSearchPattern).OrderBy(f => f))
                {
                    if (!KiteHomeLayout.IsPoolConfigFile(file))
                    {
                        continue;
                    }

                    var (poolCfg, _) = await AtomicJsonStore.ReadWithHashAsync(
                        file,
                        KiteJsonContext.Default.ApplicationPoolConfig,
                        ct).ConfigureAwait(false);

                    if (poolCfg is not null)
                    {
                        DateTime writeUtc = File.GetLastWriteTimeUtc(file);
                        string canonicalPath = _layout.GetPoolConfigPath(poolCfg.Id);
                        if (!poolsById.TryGetValue(poolCfg.Id, out var prevPool) ||
                            KiteHomeLayout.ShouldPreferConfigFile(prevPool.FilePath, prevPool.LastWriteUtc, file, writeUtc, canonicalPath))
                        {
                            poolsById[poolCfg.Id] = (poolCfg, file, writeUtc);
                        }
                    }
                }
            }
            poolConfigs = poolsById.Values
                .OrderBy(static e => e.Config.Id, StringComparer.OrdinalIgnoreCase)
                .Select(static e => e.Config)
                .ToList();

            var sitesById = new Dictionary<string, (SiteConfig Config, string FilePath, DateTime LastWriteUtc)>(StringComparer.OrdinalIgnoreCase);
            if (Directory.Exists(_layout.SitesConfigDirectory))
            {
                foreach (string file in Directory.EnumerateFiles(_layout.SitesConfigDirectory, KiteHomeLayout.SiteConfigSearchPattern).OrderBy(f => f))
                {
                    if (!KiteHomeLayout.IsSiteConfigFile(file))
                    {
                        continue;
                    }

                    var (siteCfg, _) = await AtomicJsonStore.ReadWithHashAsync(
                        file,
                        KiteJsonContext.Default.SiteConfig,
                        ct).ConfigureAwait(false);

                    if (siteCfg is not null)
                    {
                        DateTime writeUtc = File.GetLastWriteTimeUtc(file);
                        string canonicalPath = _layout.GetSiteConfigPath(siteCfg.Id);
                        if (!sitesById.TryGetValue(siteCfg.Id, out var prevSite) ||
                            KiteHomeLayout.ShouldPreferConfigFile(prevSite.FilePath, prevSite.LastWriteUtc, file, writeUtc, canonicalPath))
                        {
                            sitesById[siteCfg.Id] = (siteCfg, file, writeUtc);
                        }
                    }
                }
            }
            siteConfigs = sitesById.Values
                .OrderBy(static e => e.Config.Id, StringComparer.OrdinalIgnoreCase)
                .Select(static e => e.Config)
                .ToList();

            _cachedServerConfig = serverCfg;
            _cachedPoolConfigs = poolConfigs;
            _cachedSiteConfigs = siteConfigs;
            Volatile.Write(ref _cachedConfigFingerprint, configFingerprint);
        }

        ServerStatus? serverStatus = await AtomicJsonStore.TryReadAsync(
            _layout.ServerStatusPath,
            KiteJsonContext.Default.ServerStatus,
            ct).ConfigureAwait(false);

        bool isServerOnline = IsServerProcessRunning(serverStatus);

        var pools = new List<PoolCompositeView>(poolConfigs.Count);
        foreach (ApplicationPoolConfig poolCfg in poolConfigs)
        {
            ApplicationPoolStatus? poolStatus = await AtomicJsonStore.TryReadAsync(
                _layout.GetPoolStatusPath(poolCfg.Id),
                KiteJsonContext.Default.ApplicationPoolStatus,
                ct).ConfigureAwait(false);
            pools.Add(new PoolCompositeView(poolCfg, poolStatus, isServerOnline));
        }

        var sites = new List<SiteCompositeView>(siteConfigs.Count);
        foreach (SiteConfig siteCfg in siteConfigs)
        {
            SiteStatus? siteStatus = await AtomicJsonStore.TryReadAsync(
                _layout.GetSiteStatusPath(siteCfg.Id),
                KiteJsonContext.Default.SiteStatus,
                ct).ConfigureAwait(false);
            sites.Add(new SiteCompositeView(siteCfg, siteStatus, isServerOnline));
        }

        var snapshot = new ManagementWorkspaceSnapshot(_layout.RootDirectory, serverCfg, serverStatus, pools, sites, isServerOnline);
        _cachedSnapshot = snapshot;
        Volatile.Write(ref _cachedFingerprint, currentFingerprint);
        Volatile.Write(ref _cachedAtTick, Environment.TickCount64);
        return snapshot;
    }

    private long ComputeConfigTimestampFingerprint()
    {
        long hash = 17;
        hash = (hash * 31) + File.GetLastWriteTimeUtc(_layout.ServerConfigPath).Ticks;
        hash = (hash * 31) + Directory.GetLastWriteTimeUtc(_layout.PoolsConfigDirectory).Ticks;
        if (Directory.Exists(_layout.PoolsConfigDirectory))
        {
            foreach (string file in Directory.EnumerateFiles(_layout.PoolsConfigDirectory, KiteHomeLayout.PoolConfigSearchPattern))
            {
                hash = (hash * 31) + File.GetLastWriteTimeUtc(file).Ticks;
            }
        }
        hash = (hash * 31) + Directory.GetLastWriteTimeUtc(_layout.SitesConfigDirectory).Ticks;
        if (Directory.Exists(_layout.SitesConfigDirectory))
        {
            foreach (string file in Directory.EnumerateFiles(_layout.SitesConfigDirectory, KiteHomeLayout.SiteConfigSearchPattern))
            {
                hash = (hash * 31) + File.GetLastWriteTimeUtc(file).Ticks;
            }
        }
        return hash;
    }

    public static bool IsServerProcessRunning(ServerStatus? status)
    {
        if (status is null || status.ServerPid <= 0)
        {
            return false;
        }

        if (status.ServerPid == Environment.ProcessId)
        {
            return true;
        }

        // Fast-path: if status heartbeat was updated within the last 3 seconds, avoid opening an OS process handle on every UI render
        if ((DateTimeOffset.UtcNow - status.UpdatedAtUtc).TotalSeconds < 3.0)
        {
            return true;
        }

        try
        {
            using Process proc = Process.GetProcessById(status.ServerPid);
            return !proc.HasExited;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Ensures the <c>Kite.Server</c> background daemon process is running for this <c>KITE_HOME</c>.
    /// If not already running, locates <c>Kite.Server.dll</c> and spawns it in the background.
    /// </summary>
    public async ValueTask<bool> EnsureServerDaemonRunningAsync(CancellationToken ct = default)
    {
        var (existingStatus, _) = await AtomicJsonStore.ReadWithHashAsync(
            _layout.ServerStatusPath,
            KiteJsonContext.Default.ServerStatus,
            ct).ConfigureAwait(false);

        if (IsServerProcessRunning(existingStatus))
        {
            return true;
        }

        KiteServerLaunchTarget? target = LocateKiteServerLaunchTarget();
        if (target is null)
        {
            return false;
        }

        var psi = new ProcessStartInfo
        {
            FileName = target.FileName,
            Arguments = $"{target.ArgumentsPrefix}--home \"{_layout.RootDirectory}\"",
            WorkingDirectory = target.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.Environment["KITE_HOME"] = _layout.RootDirectory;

        Process? spawnedProcess;
        try
        {
            spawnedProcess = Process.Start(psi);
            if (spawnedProcess is null)
            {
                return false;
            }
        }
        catch
        {
            return false;
        }

        for (int i = 0; i < 60; i++)
        {
            if (spawnedProcess.HasExited)
            {
                return false;
            }

            await Task.Delay(25, ct).ConfigureAwait(false);
            var (status, _) = await AtomicJsonStore.ReadWithHashAsync(
                _layout.ServerStatusPath,
                KiteJsonContext.Default.ServerStatus,
                ct).ConfigureAwait(false);

            if (IsServerProcessRunning(status))
            {
                InvalidateCache();
                return true;
            }
        }

        return false;
    }

    public async ValueTask<bool> StopServerDaemonAsync(CancellationToken ct = default)
    {
        var (status, _) = await AtomicJsonStore.ReadWithHashAsync(
            _layout.ServerStatusPath,
            KiteJsonContext.Default.ServerStatus,
            ct).ConfigureAwait(false);

        if (status is not null && status.ServerPid > 0 && status.ServerPid != Environment.ProcessId)
        {
            try
            {
                using Process proc = Process.GetProcessById(status.ServerPid);
                if (!proc.HasExited)
                {
                    // Signal graceful drain first so Kestrel, workers, and LogStore flush cleanly
                    try
                    {
                        Directory.CreateDirectory(_layout.StateDirectory);
                        await File.WriteAllTextAsync(_layout.ServerStopSignalPath, "stop\n", ct).ConfigureAwait(false);
                    }
                    catch
                    {
                    }

                    bool exitedGracefully = false;
                    for (int i = 0; i < 80; i++)
                    {
                        if (proc.HasExited)
                        {
                            exitedGracefully = true;
                            break;
                        }
                        await Task.Delay(50, ct).ConfigureAwait(false);
                    }

                    if (!exitedGracefully && !proc.HasExited)
                    {
                        proc.Kill(entireProcessTree: true);
                        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
                    }
                }
            }
            catch
            {
                // Process already exited
            }
        }

        if (File.Exists(_layout.ServerStopSignalPath))
        {
            try { File.Delete(_layout.ServerStopSignalPath); } catch { }
        }

        if (File.Exists(_layout.ServerStatusPath))
        {
            try { File.Delete(_layout.ServerStatusPath); } catch { }
        }

        InvalidateCache();
        return true;
    }

    public sealed record KiteServerLaunchTarget(
        string FileName,
        string ArgumentsPrefix,
        string WorkingDirectory,
        bool IsNativeExecutable,
        string ResolvedBinaryPath);

    public static KiteServerLaunchTarget? LocateKiteServerLaunchTarget(
        string? baseDirectoryOverride = null,
        string? processPathOverride = null,
        string? envServerPathOverride = null)
    {
        string? envPath = envServerPathOverride ?? Environment.GetEnvironmentVariable("KITE_SERVER_PATH");
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            if (File.Exists(envPath))
            {
                return BuildTargetFromFile(Path.GetFullPath(envPath));
            }

            if (Directory.Exists(envPath))
            {
                KiteServerLaunchTarget? fromEnvDir = ProbeDirectoryForServer(Path.GetFullPath(envPath));
                if (fromEnvDir is not null)
                {
                    return fromEnvDir;
                }
            }
        }

        var probeDirs = new List<string>();
        void AddProbeDir(string? dir)
        {
            if (!string.IsNullOrWhiteSpace(dir))
            {
                string full = Path.GetFullPath(dir);
                if (!probeDirs.Contains(full, StringComparer.OrdinalIgnoreCase))
                {
                    probeDirs.Add(full);
                }
            }
        }

        string baseDir = baseDirectoryOverride ?? AppContext.BaseDirectory;
        AddProbeDir(baseDir);

        string? processPath = processPathOverride ?? Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) && File.Exists(processPath))
        {
            string? procDir = Path.GetDirectoryName(processPath);
            AddProbeDir(procDir);
            try
            {
                FileSystemInfo? resolved = File.ResolveLinkTarget(processPath, returnFinalTarget: true);
                if (resolved is not null)
                {
                    string? linkDir = Path.GetDirectoryName(resolved.FullName);
                    AddProbeDir(linkDir);
                    if (linkDir is not null)
                    {
                        AddProbeDir(Path.GetFullPath(Path.Combine(linkDir, "..", "libexec")));
                        AddProbeDir(Path.GetFullPath(Path.Combine(linkDir, "..", "lib", "kite")));
                    }
                }
            }
            catch
            {
            }

            if (procDir is not null)
            {
                AddProbeDir(Path.GetFullPath(Path.Combine(procDir, "..", "libexec")));
                AddProbeDir(Path.GetFullPath(Path.Combine(procDir, "..", "lib", "kite")));
            }
        }

        foreach (string dir in probeDirs)
        {
            KiteServerLaunchTarget? hit = ProbeDirectoryForServer(dir);
            if (hit is not null)
            {
                return hit;
            }
        }

        // Source repository dev fallback (Debug / Release)
        string? current = baseDir;
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(Path.Combine(current, "Kite.slnx")))
            {
                foreach (string config in (ReadOnlySpan<string>)["Debug", "Release"])
                {
                    string candidateDir = Path.Combine(current, "src", "Kite.Server", "bin", config, "net10.0");
                    KiteServerLaunchTarget? hit = ProbeDirectoryForServer(candidateDir);
                    if (hit is not null)
                    {
                        return hit;
                    }
                }

                break;
            }

            current = Path.GetDirectoryName(current);
        }

        // Single-binary CLI fallback: kite embeds KiteServerEngine directly via `kite run`.
        if (!string.IsNullOrWhiteSpace(processPath) &&
            File.Exists(processPath) &&
            string.Equals(Path.GetFileNameWithoutExtension(processPath), "kite", StringComparison.OrdinalIgnoreCase))
        {
            string fullProc = Path.GetFullPath(processPath);
            return new KiteServerLaunchTarget(
                fullProc,
                "run ",
                Path.GetDirectoryName(fullProc) ?? Environment.CurrentDirectory,
                true,
                fullProc);
        }

        return null;
    }

    private static KiteServerLaunchTarget? ProbeDirectoryForServer(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return null;
        }

        ReadOnlySpan<string> nativeNames = OperatingSystem.IsWindows()
            ? ["Kite.Server.exe", "kite-server.exe"]
            : ["Kite.Server", "kite-server"];

        foreach (string name in nativeNames)
        {
            string exePath = Path.Combine(directory, name);
            if (File.Exists(exePath))
            {
                return new KiteServerLaunchTarget(exePath, string.Empty, directory, true, exePath);
            }
        }

        string dllCandidate = Path.Combine(directory, "Kite.Server.dll");
        if (IsRunnableDotNetApp(dllCandidate))
        {
            return new KiteServerLaunchTarget("dotnet", $"\"{dllCandidate}\" ", directory, false, dllCandidate);
        }

        return null;
    }

    private static KiteServerLaunchTarget? BuildTargetFromFile(string fullPath)
    {
        if (fullPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            return IsRunnableDotNetApp(fullPath)
                ? new KiteServerLaunchTarget("dotnet", $"\"{fullPath}\" ", Path.GetDirectoryName(fullPath) ?? Environment.CurrentDirectory, false, fullPath)
                : null;
        }

        return new KiteServerLaunchTarget(fullPath, string.Empty, Path.GetDirectoryName(fullPath) ?? Environment.CurrentDirectory, true, fullPath);
    }

    private static bool IsRunnableDotNetApp(string dllPath) =>
        File.Exists(dllPath) && File.Exists(Path.ChangeExtension(dllPath, ".runtimeconfig.json"));

    public async ValueTask SaveServerConfigAsync(ServerConfig config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        KiteConfigVersion.EnsureSupported(config.ConfigVersion, "config/server.json");
        await CapturePreSaveSnapshotIfExistingAsync(_layout.ServerConfigPath, "Update server.json", "server", "server", ct).ConfigureAwait(false);
        await AtomicJsonStore.WriteAtomicAsync(
            _layout.ServerConfigPath,
            config,
            KiteJsonContext.Default.ServerConfig,
            ct).ConfigureAwait(false);
        InvalidateCache();
    }

    public ValueTask SavePoolConfigAsync(ApplicationPoolConfig pool, CancellationToken ct = default) =>
        SavePoolConfigAsync(pool, previousPoolId: null, ct);

    public async ValueTask SavePoolConfigAsync(ApplicationPoolConfig pool, string? previousPoolId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pool);
        pool.Id = pool.Id.Trim();
        KiteConfigVersion.EnsureSupported(pool.ConfigVersion, $"config/pools/{pool.Id}{KiteHomeLayout.PoolConfigExtension}");
        string poolPath = _layout.GetPoolConfigPath(pool.Id);
        string? existingPath = File.Exists(poolPath)
            ? poolPath
            : await ResolveExistingPoolConfigPathAsync(previousPoolId ?? pool.Id, ct).ConfigureAwait(false);
        await CapturePreSaveSnapshotIfExistingAsync(existingPath ?? poolPath, $"Update pool '{pool.Id}'", "pool", pool.Id, ct).ConfigureAwait(false);
        await AtomicJsonStore.WriteAtomicAsync(
            poolPath,
            pool,
            KiteJsonContext.Default.ApplicationPoolConfig,
            ct).ConfigureAwait(false);
        await CleanupDuplicatePoolFilesAsync(pool.Id, previousPoolId, poolPath, ct).ConfigureAwait(false);
        InvalidateCache();
    }

    public async ValueTask<bool> SetPoolDesiredStateAsync(string poolId, DesiredResourceState state, CancellationToken ct = default)
    {
        string path = await ResolveExistingPoolConfigPathAsync(poolId, ct).ConfigureAwait(false);
        var (pool, _) = await AtomicJsonStore.ReadWithHashAsync(path, KiteJsonContext.Default.ApplicationPoolConfig, ct).ConfigureAwait(false);
        if (pool is null)
        {
            return false;
        }

        pool.DesiredState = state;
        await SavePoolConfigAsync(pool, ct).ConfigureAwait(false);
        return true;
    }

    public async ValueTask<long?> RecyclePoolAsync(string poolId, CancellationToken ct = default)
    {
        string path = await ResolveExistingPoolConfigPathAsync(poolId, ct).ConfigureAwait(false);
        var (pool, _) = await AtomicJsonStore.ReadWithHashAsync(path, KiteJsonContext.Default.ApplicationPoolConfig, ct).ConfigureAwait(false);
        if (pool is null)
        {
            return null;
        }

        pool.RecycleVersion++;
        await SavePoolConfigAsync(pool, ct).ConfigureAwait(false);
        return pool.RecycleVersion;
    }

    public ValueTask SaveSiteConfigAsync(SiteConfig site, CancellationToken ct = default) =>
        SaveSiteConfigAsync(site, previousSiteId: null, ct);

    public async ValueTask SaveSiteConfigAsync(SiteConfig site, string? previousSiteId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(site);
        site.Id = site.Id.Trim();
        KiteConfigVersion.EnsureSupported(site.ConfigVersion, $"config/sites/{site.Id}{KiteHomeLayout.SiteConfigExtension}");
        string sitePath = _layout.GetSiteConfigPath(site.Id);
        string? existingPath = File.Exists(sitePath)
            ? sitePath
            : await ResolveExistingSiteConfigPathAsync(previousSiteId ?? site.Id, ct).ConfigureAwait(false);
        await CapturePreSaveSnapshotIfExistingAsync(existingPath ?? sitePath, $"Update site '{site.Id}'", "site", site.Id, ct).ConfigureAwait(false);
        await AtomicJsonStore.WriteAtomicAsync(
            sitePath,
            site,
            KiteJsonContext.Default.SiteConfig,
            ct).ConfigureAwait(false);
        await CleanupDuplicateSiteFilesAsync(site.Id, previousSiteId, sitePath, ct).ConfigureAwait(false);
        InvalidateCache();
    }

    public async ValueTask<bool> MutateSiteConfigAsync(string siteId, Action<SiteConfig> mutate, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        string path = await ResolveExistingSiteConfigPathAsync(siteId, ct).ConfigureAwait(false);
        var (site, _) = await AtomicJsonStore.ReadWithHashAsync(path, KiteJsonContext.Default.SiteConfig, ct).ConfigureAwait(false);
        if (site is null)
        {
            return false;
        }

        mutate(site);
        await SaveSiteConfigAsync(site, previousSiteId: siteId, ct).ConfigureAwait(false);
        return true;
    }

    private async ValueTask<string> ResolveExistingSiteConfigPathAsync(string siteId, CancellationToken ct)
    {
        string canonical = _layout.GetSiteConfigPath(siteId);
        if (File.Exists(canonical) || !Directory.Exists(_layout.SitesConfigDirectory))
        {
            return canonical;
        }

        foreach (string file in Directory.EnumerateFiles(_layout.SitesConfigDirectory, KiteHomeLayout.SiteConfigSearchPattern))
        {
            if (!KiteHomeLayout.IsSiteConfigFile(file))
            {
                continue;
            }

            var (candidate, _) = await AtomicJsonStore.ReadWithHashAsync(file, KiteJsonContext.Default.SiteConfig, ct).ConfigureAwait(false);
            if (candidate is not null && string.Equals(candidate.Id, siteId, StringComparison.OrdinalIgnoreCase))
            {
                return file;
            }
        }

        return canonical;
    }

    private async ValueTask<string> ResolveExistingPoolConfigPathAsync(string poolId, CancellationToken ct)
    {
        string canonical = _layout.GetPoolConfigPath(poolId);
        if (File.Exists(canonical) || !Directory.Exists(_layout.PoolsConfigDirectory))
        {
            return canonical;
        }

        foreach (string file in Directory.EnumerateFiles(_layout.PoolsConfigDirectory, KiteHomeLayout.PoolConfigSearchPattern))
        {
            if (!KiteHomeLayout.IsPoolConfigFile(file))
            {
                continue;
            }

            var (candidate, _) = await AtomicJsonStore.ReadWithHashAsync(file, KiteJsonContext.Default.ApplicationPoolConfig, ct).ConfigureAwait(false);
            if (candidate is not null && string.Equals(candidate.Id, poolId, StringComparison.OrdinalIgnoreCase))
            {
                return file;
            }
        }

        return canonical;
    }

    private async ValueTask CleanupDuplicateSiteFilesAsync(
        string currentSiteId,
        string? previousSiteId,
        string canonicalPath,
        CancellationToken ct)
    {
        if (!Directory.Exists(_layout.SitesConfigDirectory))
        {
            return;
        }

        foreach (string file in Directory.EnumerateFiles(_layout.SitesConfigDirectory, KiteHomeLayout.SiteConfigSearchPattern).ToList())
        {
            if (!KiteHomeLayout.IsSiteConfigFile(file) ||
                KiteHomeLayout.PathsEqual(file, canonicalPath))
            {
                continue;
            }

            var (candidate, _) = await AtomicJsonStore.ReadWithHashAsync(file, KiteJsonContext.Default.SiteConfig, ct).ConfigureAwait(false);
            if (candidate is null)
            {
                continue;
            }

            bool matchesCurrent = string.Equals(candidate.Id, currentSiteId, StringComparison.OrdinalIgnoreCase);
            bool matchesPrevious = !string.IsNullOrWhiteSpace(previousSiteId) &&
                                   string.Equals(candidate.Id, previousSiteId, StringComparison.OrdinalIgnoreCase);
            if (matchesCurrent || matchesPrevious)
            {
                try { File.Delete(file); } catch { }
            }
        }

        if (!string.IsNullOrWhiteSpace(previousSiteId) &&
            !string.Equals(previousSiteId, currentSiteId, StringComparison.OrdinalIgnoreCase))
        {
            string oldStatusPath = _layout.GetSiteStatusPath(previousSiteId);
            if (File.Exists(oldStatusPath))
            {
                try { File.Delete(oldStatusPath); } catch { }
            }
        }
    }

    private async ValueTask CleanupDuplicatePoolFilesAsync(
        string currentPoolId,
        string? previousPoolId,
        string canonicalPath,
        CancellationToken ct)
    {
        if (!Directory.Exists(_layout.PoolsConfigDirectory))
        {
            return;
        }

        foreach (string file in Directory.EnumerateFiles(_layout.PoolsConfigDirectory, KiteHomeLayout.PoolConfigSearchPattern).ToList())
        {
            if (!KiteHomeLayout.IsPoolConfigFile(file) ||
                KiteHomeLayout.PathsEqual(file, canonicalPath))
            {
                continue;
            }

            var (candidate, _) = await AtomicJsonStore.ReadWithHashAsync(file, KiteJsonContext.Default.ApplicationPoolConfig, ct).ConfigureAwait(false);
            if (candidate is null)
            {
                continue;
            }

            bool matchesCurrent = string.Equals(candidate.Id, currentPoolId, StringComparison.OrdinalIgnoreCase);
            bool matchesPrevious = !string.IsNullOrWhiteSpace(previousPoolId) &&
                                   string.Equals(candidate.Id, previousPoolId, StringComparison.OrdinalIgnoreCase);
            if (matchesCurrent || matchesPrevious)
            {
                try { File.Delete(file); } catch { }
            }
        }
    }

    private async ValueTask CapturePreSaveSnapshotIfExistingAsync(
        string targetFile,
        string reason,
        string kind,
        string id,
        CancellationToken ct)
    {
        if (!File.Exists(targetFile))
        {
            return;
        }

        try
        {
            await History.CaptureSnapshotAsync(reason, kind, id, ct).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    public async ValueTask<bool> RollbackSnapshotAsync(string snapshotId, CancellationToken ct = default)
    {
        bool ok = await History.RollbackToSnapshotAsync(snapshotId, ct).ConfigureAwait(false);
        if (ok)
        {
            InvalidateCache();
        }
        return ok;
    }

    /// <summary>
    /// Stages an alternate folder path onto the inactive blue/green deployment slot of a site.
    /// </summary>
    public async ValueTask<SiteConfig?> StageSiteSlotAsync(
        string siteId,
        string stagingPhysicalPath,
        CancellationToken ct = default)
    {
        string path = await ResolveExistingSiteConfigPathAsync(siteId, ct).ConfigureAwait(false);
        var (site, _) = await AtomicJsonStore.ReadWithHashAsync(path, KiteJsonContext.Default.SiteConfig, ct).ConfigureAwait(false);
        if (site is null)
        {
            return null;
        }

        site.RootApplication.StagingPhysicalPath = stagingPhysicalPath;
        await SaveSiteConfigAsync(site, ct).ConfigureAwait(false);
        return site;
    }

    /// <summary>
    /// Atomically swaps <c>PhysicalPath</c> and <c>StagingPhysicalPath</c> and toggles <c>ActiveSlot</c> (<c>blue</c> &lt;-&gt; <c>green</c>).
    /// </summary>
    public async ValueTask<SiteConfig?> SwapSiteSlotAsync(string siteId, CancellationToken ct = default)
    {
        string path = await ResolveExistingSiteConfigPathAsync(siteId, ct).ConfigureAwait(false);
        var (site, _) = await AtomicJsonStore.ReadWithHashAsync(path, KiteJsonContext.Default.SiteConfig, ct).ConfigureAwait(false);
        if (site is null || string.IsNullOrWhiteSpace(site.RootApplication.StagingPhysicalPath))
        {
            return null;
        }

        string oldActive = site.RootApplication.PhysicalPath;
        site.RootApplication.PhysicalPath = site.RootApplication.StagingPhysicalPath;
        site.RootApplication.StagingPhysicalPath = oldActive;
        site.RootApplication.ActiveSlot = string.Equals(site.RootApplication.ActiveSlot, "blue", StringComparison.OrdinalIgnoreCase)
            ? "green"
            : "blue";

        await SaveSiteConfigAsync(site, ct).ConfigureAwait(false);
        return site;
    }

    /// <summary>
    /// Parses a third-party configuration (<c>nginx</c>, <c>caddy</c>, or <c>iis</c>) and optionally applies it to disk.
    /// </summary>
    public async ValueTask<LegacyImportResult> ImportLegacyConfigAsync(
        string format,
        string content,
        bool apply,
        CancellationToken ct = default)
    {
        LegacyImportResult result = LegacyConfigImporter.Import(format, content);
        if (!apply)
        {
            return result;
        }

        await History.CaptureSnapshotAsync($"Pre-import ({format})", "import", format, ct).ConfigureAwait(false);

        foreach (ApplicationPoolConfig pool in result.Pools)
        {
            await AtomicJsonStore.WriteAtomicAsync(_layout.GetPoolConfigPath(pool.Id), pool, KiteJsonContext.Default.ApplicationPoolConfig, ct)
                .ConfigureAwait(false);
        }

        if (result.Upstreams.Count > 0)
        {
            var (srv, _) = await AtomicJsonStore.ReadWithHashAsync(_layout.ServerConfigPath, KiteJsonContext.Default.ServerConfig, ct)
                .ConfigureAwait(false);
            srv ??= new ServerConfig();
            foreach (UpstreamClusterConfig uc in result.Upstreams)
            {
                srv.Upstreams.RemoveAll(u => string.Equals(u.Id, uc.Id, StringComparison.OrdinalIgnoreCase));
                srv.Upstreams.Add(uc);
            }
            await AtomicJsonStore.WriteAtomicAsync(_layout.ServerConfigPath, srv, KiteJsonContext.Default.ServerConfig, ct)
                .ConfigureAwait(false);
        }

        foreach (SiteConfig site in result.Sites)
        {
            await AtomicJsonStore.WriteAtomicAsync(_layout.GetSiteConfigPath(site.Id), site, KiteJsonContext.Default.SiteConfig, ct)
                .ConfigureAwait(false);
        }

        InvalidateCache();
        return result;
    }

    /// <summary>
    /// Simulates a request through all active routing, security, WAF, rewrite, and gateway stages without network I/O.
    /// </summary>
    public async ValueTask<PipelineTraceResult> SimulatePipelineAsync(
        string method,
        string scheme,
        string host,
        int port,
        string path,
        IReadOnlyDictionary<string, string>? headers = null,
        CancellationToken ct = default)
    {
        ManagementWorkspaceSnapshot snap = await GetWorkspaceSnapshotAsync(ct).ConfigureAwait(false);
        var routeTable = new HostRouteTable(snap.Sites.Select(s => s.Config), snap.ServerConfig);
        string cleanPath = string.IsNullOrWhiteSpace(path) ? "/" : (path.StartsWith('/') ? path : "/" + path);
        string cleanMethod = string.IsNullOrWhiteSpace(method) ? "GET" : method.ToUpperInvariant();
        string cleanHost = string.IsNullOrWhiteSpace(host) ? "localhost" : host;
        int cleanPort = port > 0 ? port : (string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase) ? 443 : 80);

        var trace = new PipelineTraceResult
        {
            Method = cleanMethod,
            Host = cleanHost,
            Path = cleanPath,
            RewrittenPath = cleanPath
        };

        if (!routeTable.TryMatchSite(cleanPort, cleanHost.AsSpan(), out CompiledSiteRoute? siteRoute) || siteRoute is null)
        {
            trace.SimulatedStatusCode = 404;
            trace.FinalOutcome = $"404 Not Found: No active site matched {scheme}://{cleanHost}:{cleanPort}";
            trace.Stages.Add(new FrebStageTiming { StageName = "HostBindingMatch", Outcome = "No match (404)" });
            return trace;
        }

        trace.MatchedSiteId = siteRoute.Site.Id;
        trace.Stages.Add(new FrebStageTiming { StageName = "HostBindingMatch", Outcome = $"Site '{siteRoute.Site.Id}'" });

        SiteFeaturesConfig eff = siteRoute.Features.EffectiveConfig;
        if (!string.Equals(scheme, "https", StringComparison.OrdinalIgnoreCase) && eff.TlsPolicy.RedirectHttpToHttps)
        {
            trace.SimulatedStatusCode = eff.TlsPolicy.RedirectHttpToHttpsStatusCode;
            trace.FinalOutcome = $"HTTPS Redirect ({trace.SimulatedStatusCode})";
            trace.Stages.Add(new FrebStageTiming { StageName = "HttpsRedirect", Outcome = trace.FinalOutcome });
            return trace;
        }

        if (eff.EdgeWaf.Enabled && siteRoute.Features.WafTargetPatterns is { } patterns && cleanPath.AsSpan().ContainsAny(patterns))
        {
            trace.SimulatedStatusCode = 403;
            trace.FinalOutcome = "Blocked by Edge WAF (403.501)";
            trace.Stages.Add(new FrebStageTiming { StageName = "EdgeWaf", Outcome = trace.FinalOutcome });
            return trace;
        }
        trace.Stages.Add(new FrebStageTiming { StageName = "EdgeWaf", Outcome = eff.EdgeWaf.Enabled ? "Passed" : "Disabled" });

        trace.Stages.Add(new FrebStageTiming
        {
            StageName = "RateLimiting",
            Outcome = eff.RateLimiting.Enabled
                ? $"{eff.RateLimiting.PermitLimit} req/{eff.RateLimiting.WindowSeconds}s ({eff.RateLimiting.Algorithm})"
                : "Disabled"
        });

        // Simulate sub-app & declarative route rule matching
        var routeCtx = new KiteRouteMatchContext();
        siteRoute.PathTree.MatchInto(cleanPath.AsSpan(), routeCtx);
        SiteApplicationConfig app = routeCtx.Application ?? siteRoute.Site.RootApplication;
        trace.MatchedApplicationPath = app.Path;

        var fakeContext = new DefaultHttpContext();
        fakeContext.Request.Method = cleanMethod;
        fakeContext.Request.Path = cleanPath;
        if (headers is not null)
        {
            foreach (KeyValuePair<string, string> kv in headers)
            {
                fakeContext.Request.Headers[kv.Key] = kv.Value;
            }
        }

        RouteMatchResult ruleMatch = RouteRuleMatcher.Match(eff.Routes, fakeContext.Request);
        if (ruleMatch.Rule is { } rule)
        {
            trace.MatchedRouteRuleId = rule.Id;
            trace.RewrittenPath = ruleMatch.TransformedPath;
            foreach (KeyValuePair<string, string> h in rule.Transform.SetRequestHeaders)
            {
                trace.AppliedHeaders[h.Key] = h.Value;
            }

            if (rule.FaultInjection.Enabled && rule.FaultInjection.AbortPercent >= 100)
            {
                trace.SimulatedStatusCode = rule.FaultInjection.AbortStatusCode;
                trace.FinalOutcome = $"Fault Injected Abort ({trace.SimulatedStatusCode})";
                trace.Stages.Add(new FrebStageTiming { StageName = "RouteRuleMatch", Outcome = $"Rule '{rule.Id}' -> Abort {trace.SimulatedStatusCode}" });
                return trace;
            }

            string targetDesc = !string.IsNullOrWhiteSpace(rule.TargetClusterId)
                ? $"cluster://{rule.TargetClusterId}"
                : (!string.IsNullOrWhiteSpace(rule.TargetPoolId) ? $"pool://{rule.TargetPoolId}" : app.HostingMode.ToString());
            trace.ResolvedTarget = targetDesc;
            trace.Stages.Add(new FrebStageTiming { StageName = "RouteRuleMatch", Outcome = $"Matched '{rule.Id}' -> {targetDesc}" });
        }
        else
        {
            trace.RewrittenPath = routeCtx.GetRemainingSubPath(cleanPath.AsSpan()).ToString();
            trace.ResolvedTarget = !string.IsNullOrWhiteSpace(app.UpstreamClusterId)
                ? $"cluster://{app.UpstreamClusterId}"
                : (app.HostingMode == WorkloadHostingMode.StaticOnly ? $"static://{app.PhysicalPath}" : $"pool://{app.PoolId}");
            trace.Stages.Add(new FrebStageTiming { StageName = "ApplicationDispatch", Outcome = trace.ResolvedTarget });
        }

        if (eff.ForwardAuth.Enabled)
        {
            trace.Stages.Add(new FrebStageTiming { StageName = "ForwardAuth", Outcome = $"Check -> {eff.ForwardAuth.EndpointUrl}" });
        }

        trace.SimulatedStatusCode = 200;
        trace.FinalOutcome = $"Allowed -> {trace.ResolvedTarget} (path='{trace.RewrittenPath}')";
        return trace;
    }

    public async ValueTask<bool> SetSiteDesiredStateAsync(string siteId, DesiredResourceState state, CancellationToken ct = default)
    {
        string path = await ResolveExistingSiteConfigPathAsync(siteId, ct).ConfigureAwait(false);
        var (site, _) = await AtomicJsonStore.ReadWithHashAsync(path, KiteJsonContext.Default.SiteConfig, ct).ConfigureAwait(false);
        if (site is null)
        {
            return false;
        }

        site.DesiredState = state;
        await SaveSiteConfigAsync(site, ct).ConfigureAwait(false);
        return true;
    }

    public async ValueTask<IReadOnlyList<string>> ReadRecentSiteLogsAsync(string siteId, int maxLines = 100, CancellationToken ct = default)
    {
        string logDir = _layout.GetSiteLogDirectory(siteId);
        if (!Directory.Exists(logDir))
        {
            return [];
        }

        string? latestLog = Directory.EnumerateFiles(logDir, "*.log")
            .Concat(Directory.EnumerateFiles(logDir, "*.ndjson"))
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ThenByDescending(f => f)
            .FirstOrDefault();

        if (latestLog is null || !File.Exists(latestLog))
        {
            return [];
        }

        var lines = new List<string>();
        await using var fs = new FileStream(latestLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(fs);
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is string line)
        {
            if (!line.StartsWith('#'))
            {
                lines.Add(line);
            }
        }

        return lines.Count <= maxLines ? lines : lines.Skip(lines.Count - maxLines).ToList();
    }

    public async ValueTask<bool> MutateFeaturesAsync(
        string? siteId,
        Action<SiteFeaturesConfig> mutate,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        if (string.IsNullOrWhiteSpace(siteId))
        {
            var (srv, _) = await AtomicJsonStore.ReadWithHashAsync(
                _layout.ServerConfigPath,
                KiteJsonContext.Default.ServerConfig,
                ct).ConfigureAwait(false);
            srv ??= new ServerConfig();
            srv.Features.InheritServerDefaults = false;
            mutate(srv.Features);
            await SaveServerConfigAsync(srv, ct).ConfigureAwait(false);
            return true;
        }

        string sitePath = await ResolveExistingSiteConfigPathAsync(siteId, ct).ConfigureAwait(false);
        var (site, _) = await AtomicJsonStore.ReadWithHashAsync(
            sitePath,
            KiteJsonContext.Default.SiteConfig,
            ct).ConfigureAwait(false);
        if (site is null)
        {
            return false;
        }

        if (site.Features.InheritServerDefaults)
        {
            var (srv, _) = await AtomicJsonStore.ReadWithHashAsync(
                _layout.ServerConfigPath,
                KiteJsonContext.Default.ServerConfig,
                ct).ConfigureAwait(false);
            if (srv is not null)
            {
                site.Features = CompiledSiteFeatures.ResolveEffectiveConfig(site.Features, srv.Features, out _);
            }
            site.Features.InheritServerDefaults = false;
        }

        mutate(site.Features);
        await SaveSiteConfigAsync(site, ct).ConfigureAwait(false);
        return true;
    }

    public async ValueTask MutateServerConfigAsync(Action<ServerConfig> mutate, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        var (srv, _) = await AtomicJsonStore.ReadWithHashAsync(
            _layout.ServerConfigPath,
            KiteJsonContext.Default.ServerConfig,
            ct).ConfigureAwait(false);
        srv ??= new ServerConfig();
        mutate(srv);
        await SaveServerConfigAsync(srv, ct).ConfigureAwait(false);
    }

    public async ValueTask<bool> SetSiteInheritanceAsync(string siteId, bool inheritFromServer, CancellationToken ct = default)
    {
        string sitePath = await ResolveExistingSiteConfigPathAsync(siteId, ct).ConfigureAwait(false);
        var (site, _) = await AtomicJsonStore.ReadWithHashAsync(sitePath, KiteJsonContext.Default.SiteConfig, ct).ConfigureAwait(false);
        if (site is null)
        {
            return false;
        }

        if (!inheritFromServer && site.Features.InheritServerDefaults)
        {
            var (srv, _) = await AtomicJsonStore.ReadWithHashAsync(_layout.ServerConfigPath, KiteJsonContext.Default.ServerConfig, ct).ConfigureAwait(false);
            if (srv is not null)
            {
                site.Features = CompiledSiteFeatures.ResolveEffectiveConfig(site.Features, srv.Features, out _);
            }
        }

        site.Features.InheritServerDefaults = inheritFromServer;
        await SaveSiteConfigAsync(site, ct).ConfigureAwait(false);
        return true;
    }

    public async ValueTask<string> SaveRawConfigJsonAsync(string? siteId, string rawJson, CancellationToken ct = default)
    {
        (_, string message) = await SaveRawConfigJsonDetailedAsync(siteId, rawJson, ct).ConfigureAwait(false);
        return message;
    }

    public async ValueTask<(string? SavedSiteId, string Message)> SaveRawConfigJsonDetailedAsync(string? siteId, string rawJson, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(siteId))
        {
            ServerConfig? parsed = JsonSerializer.Deserialize(rawJson, KiteJsonContext.Default.ServerConfig);
            if (parsed is null)
            {
                throw new InvalidOperationException("Deserialized ServerConfig was null.");
            }
            await SaveServerConfigAsync(parsed, ct).ConfigureAwait(false);
            return (null, "Validated and saved raw JSON to config/server.json.");
        }

        SiteConfig? parsedSite = JsonSerializer.Deserialize(rawJson, KiteJsonContext.Default.SiteConfig);
        if (parsedSite is null)
        {
            throw new InvalidOperationException("Deserialized SiteConfig was null.");
        }
        if (string.IsNullOrWhiteSpace(parsedSite.Id))
        {
            parsedSite.Id = siteId;
        }
        else
        {
            parsedSite.Id = parsedSite.Id.Trim();
        }
        await SaveSiteConfigAsync(parsedSite, previousSiteId: siteId, ct).ConfigureAwait(false);
        return (parsedSite.Id, $"Validated and saved raw JSON to config/sites/{parsedSite.Id}{KiteHomeLayout.SiteConfigExtension}.");
    }

    public async ValueTask<long> FlushOutputCacheAsync(string? siteId, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(siteId))
        {
            string sitePath = await ResolveExistingSiteConfigPathAsync(siteId, ct).ConfigureAwait(false);
            var (site, _) = await AtomicJsonStore.ReadWithHashAsync(sitePath, KiteJsonContext.Default.SiteConfig, ct).ConfigureAwait(false);
            if (site is not null)
            {
                site.Features.Caching.FlushGeneration++;
                await SaveSiteConfigAsync(site, ct).ConfigureAwait(false);
                return site.Features.Caching.FlushGeneration;
            }
        }

        var (srv, _) = await AtomicJsonStore.ReadWithHashAsync(_layout.ServerConfigPath, KiteJsonContext.Default.ServerConfig, ct).ConfigureAwait(false);
        srv ??= new ServerConfig();
        srv.Features.Caching.FlushGeneration++;
        await SaveServerConfigAsync(srv, ct).ConfigureAwait(false);

        if (Directory.Exists(_layout.SitesConfigDirectory))
        {
            foreach (string file in Directory.EnumerateFiles(_layout.SitesConfigDirectory, KiteHomeLayout.SiteConfigSearchPattern))
            {
                if (!KiteHomeLayout.IsSiteConfigFile(file)) continue;
                var (s, _) = await AtomicJsonStore.ReadWithHashAsync(file, KiteJsonContext.Default.SiteConfig, ct).ConfigureAwait(false);
                if (s is not null && s.Features.Caching.FlushGeneration < srv.Features.Caching.FlushGeneration)
                {
                    s.Features.Caching.FlushGeneration = srv.Features.Caching.FlushGeneration;
                    await SaveSiteConfigAsync(s, ct).ConfigureAwait(false);
                }
            }
        }

        return srv.Features.Caching.FlushGeneration;
    }

    public async ValueTask<IReadOnlyList<FrebTraceRecord>> ReadRecentFrebTracesAsync(
        string? siteId = null,
        int maxCount = 50,
        CancellationToken ct = default)
    {
        var files = new List<string>();
        if (!string.IsNullOrWhiteSpace(siteId))
        {
            string dir = _layout.GetSiteFrebDirectory(siteId);
            if (Directory.Exists(dir))
            {
                files.AddRange(Directory.EnumerateFiles(dir, "*.json"));
            }
        }
        else if (Directory.Exists(_layout.FrebLogsDirectory))
        {
            files.AddRange(Directory.EnumerateFiles(_layout.FrebLogsDirectory, "*.json", SearchOption.AllDirectories));
        }

        var results = new List<FrebTraceRecord>();
        foreach (string file in files.OrderByDescending(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase).Take(maxCount))
        {
            var (rec, _) = await AtomicJsonStore.ReadWithHashAsync(file, KiteJsonContext.Default.FrebTraceRecord, ct).ConfigureAwait(false);
            if (rec is not null)
            {
                results.Add(rec);
            }
        }

        return results;
    }

    public async ValueTask<string> CreateWorkerDumpAsync(int processId, string poolId, CancellationToken ct = default)
    {
        _layout.EnsureDirectoriesCreated();
        string safePool = KiteHomeLayout.SanitizeFileName(string.IsNullOrWhiteSpace(poolId) ? "pool" : poolId);
        string dumpPath = Path.Combine(_layout.DumpsLogsDirectory, $"kite_{safePool}_pid{processId}_{DateTimeOffset.UtcNow:yyyyMMddHHmmss}.dmp");

        if (OperatingSystem.IsWindows() && processId > 0 && processId != Environment.ProcessId)
        {
            try
            {
                using Process proc = Process.GetProcessById(processId);
                await using var fs = new FileStream(dumpPath, FileMode.Create, FileAccess.Write, FileShare.None);
                bool ok = MiniDumpWriteDump(
                    proc.Handle,
                    (uint)processId,
                    fs.SafeFileHandle,
                    2 /* MiniDumpWithFullMemory */,
                    nint.Zero,
                    nint.Zero,
                    nint.Zero);
                if (ok)
                {
                    return dumpPath;
                }
            }
            catch
            {
            }
        }

        // In-process worker or cross-platform diagnostic dump snapshot
        var sb = new StringBuilder();
        sb.AppendLine($"# KITE WORKER DIAGNOSTIC DUMP SNAPSHOT ({DateTimeOffset.UtcNow:O})");
        sb.AppendLine($"Pool: {poolId}");
        sb.AppendLine($"PID: {processId} (Host PID: {Environment.ProcessId})");
        sb.AppendLine($"Managed Heap: {GC.GetTotalMemory(false):N0} bytes");
        try
        {
            using Process proc = processId > 0 ? Process.GetProcessById(processId) : Process.GetCurrentProcess();
            sb.AppendLine($"Working Set: {proc.WorkingSet64:N0} bytes");
            sb.AppendLine($"Virtual Memory: {proc.VirtualMemorySize64:N0} bytes");
            sb.AppendLine($"Threads: {proc.Threads.Count}");
        }
        catch
        {
        }

        await File.WriteAllTextAsync(dumpPath, sb.ToString(), Encoding.UTF8, ct).ConfigureAwait(false);
        return dumpPath;
    }

    public async ValueTask<string> KillWorkerProcessAsync(int processId, string poolId, CancellationToken ct = default)
    {
        if (processId > 0 && processId != Environment.ProcessId)
        {
            try
            {
                using Process proc = Process.GetProcessById(processId);
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    await proc.WaitForExitAsync(ct).ConfigureAwait(false);
                    InvalidateCache();
                    return $"Terminated external worker PID {processId} in pool '{poolId}'. Rapid-Fail monitor will auto-heal.";
                }
            }
            catch (Exception ex)
            {
                return $"Unable to kill PID {processId}: {ex.Message}";
            }
        }

        long? ver = await RecyclePoolAsync(poolId, ct).ConfigureAwait(false);
        return $"Recycled in-process worker pool '{poolId}' cleanly without terminating host process (RecycleVersion={ver}).";
    }

    [DllImport("dbghelp.dll", SetLastError = true)]
    private static extern bool MiniDumpWriteDump(
        nint hProcess,
        uint processId,
        Microsoft.Win32.SafeHandles.SafeFileHandle hFile,
        uint dumpType,
        nint exceptionParam,
        nint userStreamParam,
        nint callbackParam);
}
