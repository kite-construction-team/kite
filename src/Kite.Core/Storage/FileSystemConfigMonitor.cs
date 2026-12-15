using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Kite.Core.Models;
using Kite.Core.Serialization;

namespace Kite.Core.Storage;

public sealed record ConfigSnapshot(
    ServerConfig Server,
    IReadOnlyDictionary<string, ApplicationPoolConfig> Pools,
    IReadOnlyDictionary<string, SiteConfig> Sites);

/// <summary>
/// Resolves all directory and file paths inside a Kite data directory (<c>KITE_HOME</c>)
/// and watches <c>config/</c> for changes using <see cref="FileSystemWatcher"/> plus SHA-256 hash deduplication.
/// </summary>
public sealed class KiteHomeLayout
{
    public KiteHomeLayout(string rootDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        RootDirectory = Path.GetFullPath(rootDirectory);
        ConfigDirectory = Path.Combine(RootDirectory, "config");
        PoolsConfigDirectory = Path.Combine(ConfigDirectory, "pools");
        SitesConfigDirectory = Path.Combine(ConfigDirectory, "sites");
        CertsConfigDirectory = Path.Combine(ConfigDirectory, "certs");
        HistoryDirectory = Path.Combine(ConfigDirectory, ".history");
        PluginsDirectory = Path.Combine(RootDirectory, "plugins");

        StateDirectory = Path.Combine(RootDirectory, "state");
        PoolsStateDirectory = Path.Combine(StateDirectory, "pools");
        SitesStateDirectory = Path.Combine(StateDirectory, "sites");

        LogsDirectory = Path.Combine(RootDirectory, "logs");
        LogStoreDirectory = Path.Combine(LogsDirectory, "store");
        LogStoreSegmentsDirectory = Path.Combine(LogStoreDirectory, "segments");
        ServerLogsDirectory = Path.Combine(LogsDirectory, "server");
        SitesLogsDirectory = Path.Combine(LogsDirectory, "sites");
        FrebLogsDirectory = Path.Combine(LogsDirectory, "freb");
        DumpsLogsDirectory = Path.Combine(LogsDirectory, "dumps");
    }

    public string RootDirectory { get; }
    public string ConfigDirectory { get; }
    public string PoolsConfigDirectory { get; }
    public string SitesConfigDirectory { get; }
    public string CertsConfigDirectory { get; }
    public string HistoryDirectory { get; }
    public string PluginsDirectory { get; }
    public string StateDirectory { get; }
    public string PoolsStateDirectory { get; }
    public string SitesStateDirectory { get; }
    public string LogsDirectory { get; }
    public string LogStoreDirectory { get; }
    public string LogStoreSegmentsDirectory { get; }
    public string ServerLogsDirectory { get; }
    public string SitesLogsDirectory { get; }
    public string FrebLogsDirectory { get; }
    public string DumpsLogsDirectory { get; }

    public string ServerConfigPath => Path.Combine(ConfigDirectory, "server.json");
    public string ServerStatusPath => Path.Combine(StateDirectory, "server.status.json");
    public string ServerStopSignalPath => Path.Combine(StateDirectory, "server.stop");
    public string LogStoreStatusPath => Path.Combine(StateDirectory, "logstore.json");
    public string GridStatusPath => Path.Combine(StateDirectory, "grid.status.json");
    public string TracesSnapshotPath => Path.Combine(StateDirectory, "traces.snapshot.json");
    public string GridDirectory => Path.Combine(RootDirectory, "grid");
    public string GridModulesDirectory => Path.Combine(GridDirectory, "modules");
    public string ServerLockPath => Path.Combine(StateDirectory, "server.lock");

    public const string PoolConfigExtension = ".pool.json";
    public const string SiteConfigExtension = ".site.json";
    public const string PoolConfigSearchPattern = "*.pool.json";
    public const string SiteConfigSearchPattern = "*.site.json";

    public string GetPoolConfigPath(string poolId) => Path.Combine(PoolsConfigDirectory, $"{SanitizeFileName(poolId)}{PoolConfigExtension}");
    public string GetSiteConfigPath(string siteId) => Path.Combine(SitesConfigDirectory, $"{SanitizeFileName(siteId)}{SiteConfigExtension}");

    public static bool IsPoolConfigFile(string filePath) =>
        !string.IsNullOrWhiteSpace(filePath) &&
        !filePath.Contains(".tmp.", StringComparison.OrdinalIgnoreCase) &&
        filePath.EndsWith(PoolConfigExtension, StringComparison.OrdinalIgnoreCase);

    public static bool IsSiteConfigFile(string filePath) =>
        !string.IsNullOrWhiteSpace(filePath) &&
        !filePath.Contains(".tmp.", StringComparison.OrdinalIgnoreCase) &&
        filePath.EndsWith(SiteConfigExtension, StringComparison.OrdinalIgnoreCase);
    public string GetPoolStatusPath(string poolId) => Path.Combine(PoolsStateDirectory, $"{SanitizeFileName(poolId)}.status.json");
    public string GetSiteStatusPath(string siteId) => Path.Combine(SitesStateDirectory, $"{SanitizeFileName(siteId)}.status.json");
    public string GetSiteLogDirectory(string siteId) => Path.Combine(SitesLogsDirectory, SanitizeFileName(siteId));
    public string GetSiteFrebDirectory(string siteId) => Path.Combine(FrebLogsDirectory, SanitizeFileName(siteId));
    public string GetDomainPfxPath(string domain) => Path.Combine(CertsConfigDirectory, $"{SanitizeFileName(domain)}.pfx");
    public string AcmeAccountPath => Path.Combine(CertsConfigDirectory, "acme-account.json");

    public void EnsureDirectoriesCreated()
    {
        Directory.CreateDirectory(ConfigDirectory);
        Directory.CreateDirectory(PoolsConfigDirectory);
        Directory.CreateDirectory(SitesConfigDirectory);
        Directory.CreateDirectory(CertsConfigDirectory);
        Directory.CreateDirectory(HistoryDirectory);
        Directory.CreateDirectory(PluginsDirectory);
        Directory.CreateDirectory(StateDirectory);
        Directory.CreateDirectory(PoolsStateDirectory);
        Directory.CreateDirectory(SitesStateDirectory);
        Directory.CreateDirectory(ServerLogsDirectory);
        Directory.CreateDirectory(SitesLogsDirectory);
        Directory.CreateDirectory(FrebLogsDirectory);
        Directory.CreateDirectory(DumpsLogsDirectory);
    }

    public static string SanitizeFileName(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        char[] invalid = Path.GetInvalidFileNameChars();
        return string.Create(id.Length, (id, invalid), static (span, state) =>
        {
            for (int i = 0; i < state.id.Length; i++)
            {
                char c = state.id[i];
                span[i] = Array.IndexOf(state.invalid, c) >= 0 ? '_' : c;
            }
        });
    }

    public static bool PathsEqual(string pathA, string pathB)
    {
        StringComparison cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(Path.GetFullPath(pathA), Path.GetFullPath(pathB), cmp);
    }

    /// <summary>
    /// Deterministically picks the winning config file when multiple <c>*.json</c> files
    /// declare the same resource <c>id</c>: the canonical <c>&lt;id&gt;.json</c> path always wins,
    /// followed by the newest last-write timestamp.
    /// </summary>
    public static bool ShouldPreferConfigFile(
        string existingPath,
        DateTime existingLastWriteUtc,
        string candidatePath,
        DateTime candidateLastWriteUtc,
        string canonicalPath)
    {
        bool existingIsCanonical = PathsEqual(existingPath, canonicalPath);
        bool candidateIsCanonical = PathsEqual(candidatePath, canonicalPath);
        if (candidateIsCanonical != existingIsCanonical)
        {
            return candidateIsCanonical;
        }

        if (candidateLastWriteUtc != existingLastWriteUtc)
        {
            return candidateLastWriteUtc > existingLastWriteUtc;
        }

        return string.Compare(candidatePath, existingPath, StringComparison.OrdinalIgnoreCase) > 0;
    }

    /// <summary>
    /// Resolves a shared <c>KITE_HOME</c> path across <c>Kite.Server</c>, <c>Kite.Cli</c>, and <c>Kite.Desktop.WinForms</c>.
    /// Precedence: <c>--home</c> argument &gt; <c>KITE_HOME</c> env var &gt; nearest <c>.kite/</c> directory walking up
    /// from the working directory &gt; repo-local <c>kite-data</c> (next to <c>Kite.slnx</c>) &gt; OS-specific user/service default.
    /// </summary>
    public static KiteHomeLayout ResolveFromArgsAndEnv(string[] args, string? workingDirectory = null)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--home", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(args[i + 1]))
            {
                return new KiteHomeLayout(args[i + 1]);
            }
        }

        string? envHome = Environment.GetEnvironmentVariable("KITE_HOME");
        if (!string.IsNullOrWhiteSpace(envHome))
        {
            return new KiteHomeLayout(envHome);
        }

        string? workDir = string.IsNullOrWhiteSpace(workingDirectory)
            ? Environment.CurrentDirectory
            : Path.GetFullPath(workingDirectory);
        while (!string.IsNullOrEmpty(workDir))
        {
            string dotKite = Path.Combine(workDir, ".kite");
            if (Directory.Exists(dotKite))
            {
                return new KiteHomeLayout(dotKite);
            }

            workDir = Path.GetDirectoryName(workDir);
        }

        string? current = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(Path.Combine(current, "Kite.slnx")))
            {
                return new KiteHomeLayout(Path.Combine(current, "kite-data"));
            }

            current = Path.GetDirectoryName(current);
        }

        return new KiteHomeLayout(ResolveDefaultDataDirectory());
    }

    /// <summary>
    /// Resolves the default OS-appropriate <c>KITE_HOME</c> directory outside of git repositories.
    /// </summary>
    public static string ResolveDefaultDataDirectory() =>
        ResolveDefaultDataDirectory(
            OSPlatformDetector.Current(),
            KiteProcessContext.IsPrivilegedServiceContext(),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            Environment.GetEnvironmentVariable("XDG_DATA_HOME"),
            Directory.Exists);

    internal static string ResolveDefaultDataDirectory(
        OSPlatform platform,
        bool isPrivilegedService,
        string? localAppData,
        string? appData,
        string? commonAppData,
        string? userProfile,
        string? xdgDataHome,
        Func<string, bool> directoryExists)
    {
        if (platform == OSPlatform.Windows)
        {
            if (isPrivilegedService && !string.IsNullOrWhiteSpace(commonAppData))
            {
                return Path.Combine(commonAppData, "Kite", "kite-data");
            }

            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                return Path.Combine(localAppData, "Kite", "kite-data");
            }

            return Path.Combine(Environment.CurrentDirectory, "kite-data");
        }

        if (platform == OSPlatform.OSX)
        {
            if (isPrivilegedService)
            {
                return "/var/lib/kite";
            }

            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                string legacyMac = Path.Combine(localAppData, "Kite", "kite-data");
                if (directoryExists(legacyMac))
                {
                    return legacyMac;
                }
            }

            string? macSupport = !string.IsNullOrWhiteSpace(appData)
                ? appData
                : !string.IsNullOrWhiteSpace(userProfile)
                    ? Path.Combine(userProfile, "Library", "Application Support")
                    : null;
            if (!string.IsNullOrWhiteSpace(macSupport))
            {
                return Path.Combine(macSupport, "Kite", "kite-data");
            }
        }

        if (platform == OSPlatform.Linux)
        {
            if (isPrivilegedService)
            {
                return "/var/lib/kite";
            }

            string? dataRoot = !string.IsNullOrWhiteSpace(xdgDataHome)
                ? xdgDataHome
                : !string.IsNullOrWhiteSpace(localAppData)
                    ? localAppData
                    : !string.IsNullOrWhiteSpace(userProfile)
                        ? Path.Combine(userProfile, ".local", "share")
                        : null;
            if (!string.IsNullOrWhiteSpace(dataRoot))
            {
                string legacyLinux = Path.Combine(dataRoot, "Kite", "kite-data");
                if (directoryExists(legacyLinux))
                {
                    return legacyLinux;
                }

                return Path.Combine(dataRoot, "kite", "kite-data");
            }
        }

        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            return Path.Combine(localAppData, "Kite", "kite-data");
        }

        return Path.Combine(Environment.CurrentDirectory, "kite-data");
    }
}

internal static class OSPlatformDetector
{
    public static OSPlatform Current()
    {
        if (OperatingSystem.IsWindows()) return OSPlatform.Windows;
        if (OperatingSystem.IsMacOS()) return OSPlatform.OSX;
        if (OperatingSystem.IsLinux()) return OSPlatform.Linux;
        return OSPlatform.FreeBSD;
    }
}

internal static class KiteProcessContext
{
    public static bool IsPrivilegedServiceContext()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using WindowsIdentity id = WindowsIdentity.GetCurrent();
                if (id.User is not null &&
                    (id.User.IsWellKnown(WellKnownSidType.LocalSystemSid) ||
                     id.User.IsWellKnown(WellKnownSidType.LocalServiceSid) ||
                     id.User.IsWellKnown(WellKnownSidType.NetworkServiceSid)))
                {
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        try
        {
            return GetEffectiveUserId() == 0;
        }
        catch
        {
            return string.Equals(Environment.UserName, "root", StringComparison.Ordinal);
        }
    }

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();
}

public sealed class FileSystemConfigMonitor : IAsyncDisposable
{
    private readonly KiteHomeLayout _layout;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, string> _fileHashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long LastWriteUtcTicks, long Length)> _fileStats = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _reloadLock = new(1, 1);
    private FileSystemWatcher? _watcher;
    private ITimer? _pollTimer;
    private ConfigSnapshot _currentSnapshot;
    private int _watcherDirty;
    private bool _disposed;

    public FileSystemConfigMonitor(KiteHomeLayout layout, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        _layout = layout;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _layout.EnsureDirectoriesCreated();
        _currentSnapshot = new ConfigSnapshot(
            new ServerConfig(),
            new Dictionary<string, ApplicationPoolConfig>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, SiteConfig>(StringComparer.OrdinalIgnoreCase));
    }

    public KiteHomeLayout Layout => _layout;
    public ConfigSnapshot CurrentSnapshot => Volatile.Read(ref _currentSnapshot);

    public event Func<ConfigSnapshot, ValueTask>? SnapshotChanged;

    public async ValueTask<ConfigSnapshot> InitializeAndStartAsync(
        bool seedDefaultsIfEmpty = true,
        CancellationToken cancellationToken = default)
    {
        _layout.EnsureDirectoriesCreated();

        if (seedDefaultsIfEmpty)
        {
            await EnsureSeedConfigAsync(cancellationToken).ConfigureAwait(false);
        }

        await ReloadIfChangedAsync(forceNotify: false, cancellationToken).ConfigureAwait(false);

        _watcher = new FileSystemWatcher(_layout.ConfigDirectory, "*.json")
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
            EnableRaisingEvents = true
        };

        _watcher.Created += OnFileSystemEvent;
        _watcher.Changed += OnFileSystemEvent;
        _watcher.Deleted += OnFileSystemEvent;
        _watcher.Renamed += OnFileSystemEvent;

        _pollTimer = _timeProvider.CreateTimer(
            static state => _ = ((FileSystemConfigMonitor)state!).ReloadIfChangedAsync(forceNotify: false, CancellationToken.None),
            this,
            TimeSpan.FromSeconds(2),
            TimeSpan.FromSeconds(2));

        return _currentSnapshot;
    }

    public async ValueTask<bool> ReloadIfChangedAsync(bool forceNotify = false, CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return false;
        }

        await _reloadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            bool watcherFlag = Interlocked.Exchange(ref _watcherDirty, 0) != 0;
            if (!forceNotify && !watcherFlag && _fileStats.Count > 0 && AreAllConfigFileStatsUnchanged())
            {
                return false;
            }

            bool anyChanged = forceNotify;
            var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var nextStats = new Dictionary<string, (long LastWriteUtcTicks, long Length)>(StringComparer.OrdinalIgnoreCase);

            // 1. Server config
            ServerConfig serverConfig = _currentSnapshot.Server;
            if (File.Exists(_layout.ServerConfigPath))
            {
                seenFiles.Add(_layout.ServerConfigPath);
                RecordFileStat(nextStats, _layout.ServerConfigPath);
                var (loadedServer, hash) = await AtomicJsonStore.ReadWithHashAsync(
                    _layout.ServerConfigPath,
                    KiteJsonContext.Default.ServerConfig,
                    cancellationToken).ConfigureAwait(false);

                if (loadedServer is not null && hash is not null &&
                    KiteConfigVersion.IsSupported(loadedServer.ConfigVersion))
                {
                    if (!_fileHashes.TryGetValue(_layout.ServerConfigPath, out string? oldHash) || oldHash != hash)
                    {
                        _fileHashes[_layout.ServerConfigPath] = hash;
                        anyChanged = true;
                    }
                    serverConfig = loadedServer;
                }
            }

            // 2. Pool configs (*.pool.json only)
            var pools = new Dictionary<string, ApplicationPoolConfig>(StringComparer.OrdinalIgnoreCase);
            var poolSources = new Dictionary<string, (string FilePath, DateTime LastWriteUtc)>(StringComparer.OrdinalIgnoreCase);
            if (Directory.Exists(_layout.PoolsConfigDirectory))
            {
                foreach (string file in Directory.EnumerateFiles(_layout.PoolsConfigDirectory, KiteHomeLayout.PoolConfigSearchPattern))
                {
                    if (!KiteHomeLayout.IsPoolConfigFile(file))
                    {
                        continue;
                    }

                    seenFiles.Add(file);
                    RecordFileStat(nextStats, file);
                    var (pool, hash) = await AtomicJsonStore.ReadWithHashAsync(
                        file,
                        KiteJsonContext.Default.ApplicationPoolConfig,
                        cancellationToken).ConfigureAwait(false);

                    if (pool is not null && hash is not null &&
                        KiteConfigVersion.IsSupported(pool.ConfigVersion))
                    {
                        DateTime writeUtc = File.GetLastWriteTimeUtc(file);
                        string canonicalPath = _layout.GetPoolConfigPath(pool.Id);
                        if (!poolSources.TryGetValue(pool.Id, out var prevPool) ||
                            KiteHomeLayout.ShouldPreferConfigFile(prevPool.FilePath, prevPool.LastWriteUtc, file, writeUtc, canonicalPath))
                        {
                            pools[pool.Id] = pool;
                            poolSources[pool.Id] = (file, writeUtc);
                        }

                        if (!_fileHashes.TryGetValue(file, out string? oldHash) || oldHash != hash)
                        {
                            _fileHashes[file] = hash;
                            anyChanged = true;
                        }
                    }
                }
            }

            // 3. Site configs (*.site.json only)
            var sites = new Dictionary<string, SiteConfig>(StringComparer.OrdinalIgnoreCase);
            var siteSources = new Dictionary<string, (string FilePath, DateTime LastWriteUtc)>(StringComparer.OrdinalIgnoreCase);
            if (Directory.Exists(_layout.SitesConfigDirectory))
            {
                foreach (string file in Directory.EnumerateFiles(_layout.SitesConfigDirectory, KiteHomeLayout.SiteConfigSearchPattern))
                {
                    if (!KiteHomeLayout.IsSiteConfigFile(file))
                    {
                        continue;
                    }

                    seenFiles.Add(file);
                    RecordFileStat(nextStats, file);
                    var (site, hash) = await AtomicJsonStore.ReadWithHashAsync(
                        file,
                        KiteJsonContext.Default.SiteConfig,
                        cancellationToken).ConfigureAwait(false);

                    if (site is not null && hash is not null &&
                        KiteConfigVersion.IsSupported(site.ConfigVersion))
                    {
                        DateTime writeUtc = File.GetLastWriteTimeUtc(file);
                        string canonicalPath = _layout.GetSiteConfigPath(site.Id);
                        if (!siteSources.TryGetValue(site.Id, out var prevSite) ||
                            KiteHomeLayout.ShouldPreferConfigFile(prevSite.FilePath, prevSite.LastWriteUtc, file, writeUtc, canonicalPath))
                        {
                            sites[site.Id] = site;
                            siteSources[site.Id] = (file, writeUtc);
                        }

                        if (!_fileHashes.TryGetValue(file, out string? oldHash) || oldHash != hash)
                        {
                            _fileHashes[file] = hash;
                            anyChanged = true;
                        }
                    }
                }
            }

            _fileStats.Clear();
            foreach (KeyValuePair<string, (long LastWriteUtcTicks, long Length)> kv in nextStats)
            {
                _fileStats[kv.Key] = kv.Value;
            }

            // Detect deleted files
            foreach (string existingKey in _fileHashes.Keys)
            {
                if (!seenFiles.Contains(existingKey))
                {
                    _fileHashes.TryRemove(existingKey, out _);
                    anyChanged = true;
                }
            }

            if (anyChanged)
            {
                var nextSnapshot = new ConfigSnapshot(serverConfig, pools, sites);
                Interlocked.Exchange(ref _currentSnapshot, nextSnapshot);

                Func<ConfigSnapshot, ValueTask>? handler = SnapshotChanged;
                if (handler is not null)
                {
                    foreach (Delegate d in handler.GetInvocationList())
                    {
                        await ((Func<ConfigSnapshot, ValueTask>)d)(nextSnapshot).ConfigureAwait(false);
                    }
                }
            }

            return anyChanged;
        }
        finally
        {
            _reloadLock.Release();
        }
    }

    private static void RecordFileStat(Dictionary<string, (long LastWriteUtcTicks, long Length)> stats, string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (fi.Exists)
            {
                stats[path] = (fi.LastWriteTimeUtc.Ticks, fi.Length);
            }
        }
        catch
        {
        }
    }

    private bool AreAllConfigFileStatsUnchanged()
    {
        int matched = 0;

        if (File.Exists(_layout.ServerConfigPath))
        {
            if (!MatchesCachedStat(_layout.ServerConfigPath))
            {
                return false;
            }
            matched++;
        }

        if (Directory.Exists(_layout.PoolsConfigDirectory))
        {
            foreach (string file in Directory.EnumerateFiles(_layout.PoolsConfigDirectory, KiteHomeLayout.PoolConfigSearchPattern))
            {
                if (!KiteHomeLayout.IsPoolConfigFile(file))
                {
                    continue;
                }
                if (!MatchesCachedStat(file))
                {
                    return false;
                }
                matched++;
            }
        }

        if (Directory.Exists(_layout.SitesConfigDirectory))
        {
            foreach (string file in Directory.EnumerateFiles(_layout.SitesConfigDirectory, KiteHomeLayout.SiteConfigSearchPattern))
            {
                if (!KiteHomeLayout.IsSiteConfigFile(file))
                {
                    continue;
                }
                if (!MatchesCachedStat(file))
                {
                    return false;
                }
                matched++;
            }
        }

        return matched == _fileStats.Count;
    }

    private bool MatchesCachedStat(string path)
    {
        if (!_fileStats.TryGetValue(path, out var prev))
        {
            return false;
        }
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists && fi.LastWriteTimeUtc.Ticks == prev.LastWriteUtcTicks && fi.Length == prev.Length;
        }
        catch
        {
            return false;
        }
    }

    private void OnFileSystemEvent(object sender, FileSystemEventArgs e)
    {
        if (e.Name is not null && e.Name.Contains(".tmp.", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Interlocked.Exchange(ref _watcherDirty, 1);
        _ = ReloadIfChangedAsync(forceNotify: false, CancellationToken.None);
    }

    private async ValueTask EnsureSeedConfigAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(_layout.ServerConfigPath))
        {
            await AtomicJsonStore.WriteAtomicAsync(
                _layout.ServerConfigPath,
                new ServerConfig(),
                KiteJsonContext.Default.ServerConfig,
                cancellationToken).ConfigureAwait(false);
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
                cancellationToken).ConfigureAwait(false);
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
                    """
                    <!DOCTYPE html>
                    <html lang="en">
                    <head>
                        <meta charset="utf-8" />
                        <title>Welcome to Kite Web Server (.NET 10 LTS)</title>
                        <style>
                            body { font-family: system-ui, -apple-system, sans-serif; background: #0f172a; color: #f8fafc; margin: 0; padding: 3rem; }
                            .card { max-width: 720px; margin: 0 auto; background: #1e293b; border: 1px solid #334155; border-radius: 12px; padding: 2rem; }
                            .badge { display: inline-block; background: #0284c7; color: #fff; font-weight: 700; padding: 0.25rem 0.75rem; border-radius: 6px; font-size: 0.85rem; }
                            h1 { margin-top: 1rem; color: #38bdf8; }
                            code { background: #090d16; padding: 0.2rem 0.4rem; border-radius: 4px; color: #34d399; }
                        </style>
                    </head>
                    <body>
                        <div class="card">
                            <span class="badge">KITE WEB SERVER &bull; .NET 10 LTS</span>
                            <h1>Welcome to Kite Web Server</h1>
                            <p>This default site is actively served by the <code>Kite.Server</code> Kestrel Multi-Binding Engine over HTTP/1.1 &amp; HTTP/2.</p>
                            <ul>
                                <li>HTTP Binding: <code>http://localhost</code> (port 80)</li>
                                <li>HTTPS / TLS (SNI + ALPN) Binding: <code>https://localhost</code> (port 443)</li>
                            </ul>
                        </div>
                    </body>
                    </html>
                    """,
                    cancellationToken).ConfigureAwait(false);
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
                cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _watcher?.Dispose();
        if (_pollTimer is not null)
        {
            await _pollTimer.DisposeAsync().ConfigureAwait(false);
        }
        _reloadLock.Dispose();
    }
}
