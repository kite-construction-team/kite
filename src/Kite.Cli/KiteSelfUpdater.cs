using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Kite.Core.Storage;
using Kite.Grid;
using Spectre.Console;

namespace Kite.Cli;

/// <summary>
/// Zero-downtime binary self-updater (<c>kite upgrade</c>) supporting GitHub Releases lookup or
/// local release archives (<c>--from-archive</c>), SHA-256 + hybrid <b>ECDSA-P384 + ML-DSA-87</b>
/// signature verification, atomic swap with <c>.bak</c> rollback, and optional OS service restart.
/// </summary>
public static class KiteSelfUpdater
{
    private const string DefaultReleasesApiBase = "https://api.github.com/repos/kite-construction-team/kite/releases";

    public static async Task<int> ExecuteAsync(
        string[] args,
        KiteHomeLayout layout,
        IAnsiConsole outConsole,
        IAnsiConsole errConsole,
        TextWriter rawOutput,
        TextWriter rawError,
        CancellationToken ct)
    {
        if (args.Any(static a => a is "-h" or "--help" or "help"))
        {
            PrintUsage(outConsole);
            return 0;
        }

        string currentVersion = ResolveCurrentVersion();
        string targetRid = ResolveTargetRid();
        string? requestedVersion = KiteCliRunner.ReadOption(args, "--version");
        string? fromArchive = KiteCliRunner.ReadOption(args, "--from-archive");
        string? expectedSha = KiteCliRunner.ReadOption(args, "--sha256");
        string? sigArg = KiteCliRunner.ReadOption(args, "--sig");
        string? verifyKeyArg = KiteCliRunner.ReadOption(args, "--verify-key");
        string? targetDirOpt = KiteCliRunner.ReadOption(args, "--target-dir");
        bool checkOnly = args.Any(static a => a.Equals("--check", StringComparison.OrdinalIgnoreCase));
        bool dryRun = args.Any(static a => a.Equals("--dry-run", StringComparison.OrdinalIgnoreCase));
        bool restartService = args.Any(static a => a.Equals("--restart-service", StringComparison.OrdinalIgnoreCase));
        string serviceName = KiteCliRunner.ReadOption(args, "--service-name") ?? "Kite";

        string installDir = Path.GetFullPath(string.IsNullOrWhiteSpace(targetDirOpt)
            ? AppContext.BaseDirectory
            : targetDirOpt.Trim());

        byte[] archiveBytes;
        string archiveName;
        string resolvedVersion = requestedVersion ?? "local";

        if (!string.IsNullOrWhiteSpace(fromArchive))
        {
            if (!File.Exists(fromArchive))
            {
                KiteConsole.WriteError(errConsole, $"Release archive not found: '{fromArchive}'.");
                return 1;
            }
            archiveBytes = await File.ReadAllBytesAsync(fromArchive, ct).ConfigureAwait(false);
            archiveName = Path.GetFileName(fromArchive);
        }
        else
        {
            (string? latestVer, string? downloadUrl, string? err) = await ResolveGitHubReleaseAsync(requestedVersion, targetRid, ct).ConfigureAwait(false);
            if (err is not null || string.IsNullOrWhiteSpace(latestVer) || string.IsNullOrWhiteSpace(downloadUrl))
            {
                KiteConsole.WriteError(errConsole, err ?? "Could not resolve Kite release from GitHub.");
                return 1;
            }

            resolvedVersion = latestVer;
            if (checkOnly)
            {
                Table tbl = KiteConsole.CreateKeyValueTable("Upgrade Check", "Value");
                tbl.AddRow("[bold]Current Version[/]", $"[cyan1]{KiteConsole.Esc(currentVersion)}[/]");
                tbl.AddRow("[bold]Latest Release[/]", $"[bold springgreen2]{KiteConsole.Esc(resolvedVersion)}[/]");
                tbl.AddRow("[bold]Target RID[/]", KiteConsole.Esc(targetRid));
                tbl.AddRow("[bold]Asset URL[/]", KiteConsole.Esc(downloadUrl));
                KiteConsole.WritePanel(outConsole, "Kite Self-Update Check", tbl, KiteConsole.BrandPrimary);
                return 0;
            }

            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"Kite-CLI/{currentVersion}");
            archiveBytes = await http.GetByteArrayAsync(downloadUrl, ct).ConfigureAwait(false);
            archiveName = Path.GetFileName(new Uri(downloadUrl).AbsolutePath);
        }

        string actualSha = GridCrypto.ComputeSha256Hex(archiveBytes);
        if (!string.IsNullOrWhiteSpace(expectedSha) &&
            !string.Equals(actualSha, expectedSha.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            KiteConsole.WriteError(errConsole, $"SHA-256 mismatch! Expected '{expectedSha.Trim()}', got '{actualSha}'.");
            return 1;
        }

        bool signatureVerified = false;
        if (!string.IsNullOrWhiteSpace(verifyKeyArg))
        {
            string pubKeyB64 = File.Exists(verifyKeyArg.Trim())
                ? (await File.ReadAllTextAsync(verifyKeyArg.Trim(), ct).ConfigureAwait(false)).Trim()
                : verifyKeyArg.Trim();

            string? sigB64 = null;
            if (!string.IsNullOrWhiteSpace(sigArg))
            {
                sigB64 = File.Exists(sigArg.Trim())
                    ? (await File.ReadAllTextAsync(sigArg.Trim(), ct).ConfigureAwait(false)).Trim()
                    : sigArg.Trim();
            }
            else if (!string.IsNullOrWhiteSpace(fromArchive) && File.Exists(fromArchive + ".sig"))
            {
                sigB64 = (await File.ReadAllTextAsync(fromArchive + ".sig", ct).ConfigureAwait(false)).Trim();
            }

            if (!GridCrypto.VerifyModuleSignature(archiveBytes, sigB64, pubKeyB64, [pubKeyB64]))
            {
                KiteConsole.WriteError(errConsole, $"Release archive failed {GridCrypto.SigningAlgorithmSuite} signature verification.");
                return 1;
            }
            signatureVerified = true;
        }

        if (checkOnly || dryRun)
        {
            Table preview = KiteConsole.CreateKeyValueTable("Upgrade Verification", "Result");
            preview.AddRow("[bold]Current -> Target[/]", $"{KiteConsole.Esc(currentVersion)} -> [springgreen2]{KiteConsole.Esc(resolvedVersion)}[/]");
            preview.AddRow("[bold]Archive[/]", KiteConsole.Esc(archiveName));
            preview.AddRow("[bold]SHA-256[/]", $"[cyan1]{actualSha}[/]");
            preview.AddRow("[bold]PQC Signature[/]", signatureVerified ? $"[springgreen2]Verified ({GridCrypto.SigningAlgorithmSuite})[/]" : "[grey]Not checked (no --verify-key)[/]");
            preview.AddRow("[bold]Install Directory[/]", KiteConsole.Esc(installDir));
            KiteConsole.WritePanel(outConsole, dryRun ? "Kite Upgrade Dry-Run Passed" : "Kite Upgrade Check", preview, KiteConsole.BrandSuccess);
            return 0;
        }

        if (!archiveName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            KiteConsole.WriteError(errConsole, $"Only .zip archives are supported for automatic in-place swap on this host (got '{archiveName}').");
            return 1;
        }

        int swappedFiles = StageAndAtomicSwapZip(archiveBytes, installDir);

        Table done = KiteConsole.CreateKeyValueTable("Upgrade Result", "Value");
        done.AddRow("[bold]Archive[/]", KiteConsole.Esc(archiveName));
        done.AddRow("[bold]SHA-256[/]", $"[cyan1]{actualSha}[/]");
        done.AddRow("[bold]PQC Signature[/]", signatureVerified ? $"[springgreen2]Verified ({GridCrypto.SigningAlgorithmSuite})[/]" : "[grey]Unverified[/]");
        done.AddRow("[bold]Files Swapped[/]", swappedFiles.ToString());
        done.AddRow("[bold]Install Directory[/]", KiteConsole.Esc(installDir));
        KiteConsole.WritePanel(outConsole, "Kite Upgrade Complete", done, KiteConsole.BrandSuccess);

        if (restartService)
        {
            return await KiteServiceManager.ExecuteAsync(["restart", "--name", serviceName], layout, rawOutput, rawError, ct).ConfigureAwait(false);
        }

        return 0;
    }

    private static int StageAndAtomicSwapZip(byte[] zipBytes, string installDir)
    {
        Directory.CreateDirectory(installDir);
        string stagingDir = Path.Combine(Path.GetTempPath(), $"kite-upgrade-stage-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);

        var backups = new List<(string TargetPath, string BackupPath)>();
        try
        {
            using (var ms = new MemoryStream(zipBytes))
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Read))
            {
                zip.ExtractToDirectory(stagingDir, overwriteFiles: true);
            }

            string[] stagedFiles = Directory.GetFiles(stagingDir, "*", SearchOption.AllDirectories);
            foreach (string stagedFile in stagedFiles)
            {
                string rel = Path.GetRelativePath(stagingDir, stagedFile);
                string destPath = Path.Combine(installDir, rel);
                string? destParent = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(destParent))
                {
                    Directory.CreateDirectory(destParent);
                }

                if (File.Exists(destPath))
                {
                    string bakPath = destPath + ".bak";
                    if (File.Exists(bakPath))
                    {
                        try { File.Delete(bakPath); } catch { }
                    }
                    File.Move(destPath, bakPath, overwrite: true);
                    backups.Add((destPath, bakPath));
                }

                File.Copy(stagedFile, destPath, overwrite: true);
            }

            // Clean up backups after full swap succeeds
            foreach ((_, string bakPath) in backups)
            {
                try { File.Delete(bakPath); } catch { }
            }

            return stagedFiles.Length;
        }
        catch
        {
            // Rollback any moved originals on error
            foreach ((string targetPath, string bakPath) in backups)
            {
                try
                {
                    if (File.Exists(bakPath))
                    {
                        File.Move(bakPath, targetPath, overwrite: true);
                    }
                }
                catch
                {
                }
            }
            throw;
        }
        finally
        {
            try { Directory.Delete(stagingDir, recursive: true); } catch { }
        }
    }

    private static async Task<(string? Version, string? AssetUrl, string? Error)> ResolveGitHubReleaseAsync(
        string? requestedVersion,
        string targetRid,
        CancellationToken ct)
    {
        string apiUrl = string.IsNullOrWhiteSpace(requestedVersion) || requestedVersion.Equals("latest", StringComparison.OrdinalIgnoreCase)
            ? $"{DefaultReleasesApiBase}/latest"
            : $"{DefaultReleasesApiBase}/tags/v{requestedVersion.Trim().TrimStart('v')}";

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"Kite-CLI/{ResolveCurrentVersion()}");
            string json = await http.GetStringAsync(apiUrl, ct).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            string tag = root.TryGetProperty("tag_name", out JsonElement tagEl) ? (tagEl.GetString() ?? "") : "";
            string ext = targetRid.StartsWith("win-", StringComparison.OrdinalIgnoreCase) ? ".zip" : ".tar.gz";

            if (root.TryGetProperty("assets", out JsonElement assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement asset in assets.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out JsonElement nEl) ? (nEl.GetString() ?? "") : "";
                    if (name.Contains(targetRid, StringComparison.OrdinalIgnoreCase) && name.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                    {
                        string? url = asset.TryGetProperty("browser_download_url", out JsonElement uEl) ? uEl.GetString() : null;
                        return (tag.TrimStart('v'), url, null);
                    }
                }
            }

            return (tag.TrimStart('v'), null, $"Release '{tag}' does not contain an archive for '{targetRid}'.");
        }
        catch (Exception ex)
        {
            return (null, null, $"Failed to query GitHub Releases ({apiUrl}): {ex.Message}");
        }
    }

    private static string ResolveCurrentVersion()
    {
        Assembly asm = typeof(KiteSelfUpdater).Assembly;
        string? info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            int plus = info.IndexOf('+');
            return plus > 0 ? info[..plus] : info;
        }
        return asm.GetName().Version?.ToString(3) ?? "1.6.1";
    }

    private static string ResolveTargetRid()
    {
        string os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        string arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            _ => "x64"
        };
        return $"{os}-{arch}";
    }

    private static void PrintUsage(IAnsiConsole console)
    {
        KiteConsole.WriteBanner(
            console,
            "Kite Self-Update — Signed Zero-Downtime Binary Upgrade",
            "Usage: kite upgrade [--version <latest|x.y.z>] [--check] [--dry-run] [--from-archive <zip>] [--sha256 <hex>] [--sig <sig>] [--verify-key <pub>] [--target-dir <dir>] [--restart-service]");
    }
}
