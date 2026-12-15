using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Kite.Core.Models;
using Kite.Core.Serialization;
using Kite.Core.Storage;
using Kite.Grid;
using Microsoft.AspNetCore.Http;

namespace Kite.Server.Hosting;

public sealed class FleetConfigBundle
{
    public string BundleId { get; set; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public ServerConfig? Server { get; set; }
    public List<ApplicationPoolConfig> Pools { get; set; } = [];
    public List<SiteConfig> Sites { get; set; } = [];
}

public sealed class SignedFleetBundleEnvelope
{
    public string SigningSuite { get; set; } = GridCrypto.SigningAlgorithmSuite;
    public string PayloadBase64 { get; set; } = "";
    public string SignatureBase64 { get; set; } = "";
    public string PublicKeyBase64 { get; set; } = "";
    public bool IsKemSealed { get; set; }
}

[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(FleetConfigBundle))]
[JsonSerializable(typeof(SignedFleetBundleEnvelope))]
public partial class FleetJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Signed fleet configuration synchronization using CNSA 2.0 hybrid <b>ECDSA-P384 + ML-DSA-87</b>
/// (plus optional <b>ECDH-P384 + ML-KEM-1024 + AES-256-GCM</b> confidentiality sealing) with automatic
/// transactional rollback if post-apply validation or readiness fails.
/// </summary>
public static class FleetConfigSyncService
{
    public static async Task<SignedFleetBundleEnvelope> CreateSignedBundleAsync(
        KiteHomeLayout layout,
        string signingPrivateKeyPem,
        string? recipientKemPublicKeyBase64 = null,
        CancellationToken ct = default)
    {
        var bundle = new FleetConfigBundle();
        (ServerConfig? srv, _) = await AtomicJsonStore.ReadWithHashAsync(layout.ServerConfigPath, KiteJsonContext.Default.ServerConfig, ct).ConfigureAwait(false);
        bundle.Server = srv;

        if (Directory.Exists(layout.PoolsConfigDirectory))
        {
            foreach (string file in Directory.EnumerateFiles(layout.PoolsConfigDirectory, KiteHomeLayout.PoolConfigSearchPattern))
            {
                (ApplicationPoolConfig? pool, _) = await AtomicJsonStore.ReadWithHashAsync(file, KiteJsonContext.Default.ApplicationPoolConfig, ct).ConfigureAwait(false);
                if (pool is not null) bundle.Pools.Add(pool);
            }
        }

        if (Directory.Exists(layout.SitesConfigDirectory))
        {
            foreach (string file in Directory.EnumerateFiles(layout.SitesConfigDirectory, KiteHomeLayout.SiteConfigSearchPattern))
            {
                (SiteConfig? site, _) = await AtomicJsonStore.ReadWithHashAsync(file, KiteJsonContext.Default.SiteConfig, ct).ConfigureAwait(false);
                if (site is not null) bundle.Sites.Add(site);
            }
        }

        return SignBundle(bundle, signingPrivateKeyPem, recipientKemPublicKeyBase64);
    }

    public static SignedFleetBundleEnvelope SignBundle(
        FleetConfigBundle bundle,
        string signingPrivateKeyPem,
        string? recipientKemPublicKeyBase64 = null)
    {
        byte[] payloadBytes = JsonSerializer.SerializeToUtf8Bytes(bundle, FleetJsonContext.Default.FleetConfigBundle);
        bool kemSealed = false;
        if (!string.IsNullOrWhiteSpace(recipientKemPublicKeyBase64))
        {
            payloadBytes = GridCrypto.SealHybridPayload(payloadBytes, recipientKemPublicKeyBase64, "kite-fleet-bundle-v1"u8);
            kemSealed = true;
        }

        (string sigB64, string pubB64) = GridCrypto.SignModule(payloadBytes, signingPrivateKeyPem);
        return new SignedFleetBundleEnvelope
        {
            SigningSuite = GridCrypto.SigningAlgorithmSuite,
            PayloadBase64 = Convert.ToBase64String(payloadBytes),
            SignatureBase64 = sigB64,
            PublicKeyBase64 = pubB64,
            IsKemSealed = kemSealed
        };
    }

    public static async Task<(bool Applied, bool RolledBack, string Message)> VerifyAndApplyBundleAsync(
        KiteHomeLayout layout,
        SignedFleetBundleEnvelope envelope,
        FleetSyncConfig config,
        Func<FleetConfigBundle, Task<(bool Valid, string? Error)>>? postApplyValidator = null,
        string? recipientKemPrivateKeyPem = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(envelope.PayloadBase64))
        {
            return (false, false, "Fleet bundle payload is empty.");
        }

        byte[] rawPayload;
        try
        {
            rawPayload = Convert.FromBase64String(envelope.PayloadBase64);
        }
        catch
        {
            return (false, false, "Fleet bundle payload is not valid Base64.");
        }

        if (config.TrustedPrimaryPublicKeys.Count == 0)
        {
            return (false, false, "Follower has no TrustedPrimaryPublicKeys configured; rejecting fleet bundle.");
        }

        if (!GridCrypto.VerifyModuleSignature(rawPayload, envelope.SignatureBase64, envelope.PublicKeyBase64, config.TrustedPrimaryPublicKeys))
        {
            return (false, false, $"Fleet bundle failed {GridCrypto.SigningAlgorithmSuite} signature verification.");
        }

        byte[] bundleJsonBytes = rawPayload;
        if (envelope.IsKemSealed)
        {
            if (string.IsNullOrWhiteSpace(recipientKemPrivateKeyPem))
            {
                return (false, false, "Fleet bundle is ML-KEM-1024 sealed but no KEM private key is configured.");
            }
            bundleJsonBytes = GridCrypto.OpenHybridPayload(rawPayload, recipientKemPrivateKeyPem, "kite-fleet-bundle-v1"u8);
        }

        FleetConfigBundle? bundle = JsonSerializer.Deserialize(bundleJsonBytes, FleetJsonContext.Default.FleetConfigBundle);
        if (bundle is null)
        {
            return (false, false, "Failed to deserialize FleetConfigBundle JSON.");
        }

        // Capture full in-memory rollback backup of current KITE_HOME config files
        layout.EnsureDirectoriesCreated();
        var backupFiles = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(layout.ServerConfigPath))
        {
            backupFiles[layout.ServerConfigPath] = await File.ReadAllBytesAsync(layout.ServerConfigPath, ct).ConfigureAwait(false);
        }
        foreach (string f in Directory.EnumerateFiles(layout.PoolsConfigDirectory, KiteHomeLayout.PoolConfigSearchPattern))
        {
            backupFiles[f] = await File.ReadAllBytesAsync(f, ct).ConfigureAwait(false);
        }
        foreach (string f in Directory.EnumerateFiles(layout.SitesConfigDirectory, KiteHomeLayout.SiteConfigSearchPattern))
        {
            backupFiles[f] = await File.ReadAllBytesAsync(f, ct).ConfigureAwait(false);
        }

        var newlyWritten = new List<string>();
        try
        {
            if (bundle.Server is not null)
            {
                // Preserve local node's FleetSync identity/trust so a sync never locks out the follower
                (ServerConfig? currentLocal, _) = await AtomicJsonStore.ReadWithHashAsync(layout.ServerConfigPath, KiteJsonContext.Default.ServerConfig, ct).ConfigureAwait(false);
                if (currentLocal is not null)
                {
                    bundle.Server.FleetSync = currentLocal.FleetSync;
                }
                await AtomicJsonStore.WriteAtomicAsync(layout.ServerConfigPath, bundle.Server, KiteJsonContext.Default.ServerConfig, ct).ConfigureAwait(false);
                newlyWritten.Add(layout.ServerConfigPath);
            }

            foreach (ApplicationPoolConfig pool in bundle.Pools)
            {
                string path = layout.GetPoolConfigPath(pool.Id);
                await AtomicJsonStore.WriteAtomicAsync(path, pool, KiteJsonContext.Default.ApplicationPoolConfig, ct).ConfigureAwait(false);
                newlyWritten.Add(path);
            }

            foreach (SiteConfig site in bundle.Sites)
            {
                string path = layout.GetSiteConfigPath(site.Id);
                await AtomicJsonStore.WriteAtomicAsync(path, site, KiteJsonContext.Default.SiteConfig, ct).ConfigureAwait(false);
                newlyWritten.Add(path);
            }

            if (postApplyValidator is not null)
            {
                (bool valid, string? err) = await postApplyValidator(bundle).ConfigureAwait(false);
                if (!valid)
                {
                    if (config.AutoRollbackOnFailedValidation)
                    {
                        await RestoreBackupAsync(backupFiles, newlyWritten, ct).ConfigureAwait(false);
                        return (false, true, $"Post-apply validation failed ('{err}'); automatically rolled back to prior snapshot.");
                    }
                    return (false, false, $"Post-apply validation failed: {err}");
                }
            }

            return (true, false, $"Applied signed fleet bundle '{bundle.BundleId}' ({bundle.Pools.Count} pools, {bundle.Sites.Count} sites).");
        }
        catch (Exception ex)
        {
            if (config.AutoRollbackOnFailedValidation)
            {
                await RestoreBackupAsync(backupFiles, newlyWritten, ct).ConfigureAwait(false);
                return (false, true, $"Apply error ({ex.Message}); automatically rolled back.");
            }
            return (false, false, $"Apply error: {ex.Message}");
        }
    }

    private static async Task RestoreBackupAsync(
        Dictionary<string, byte[]> backupFiles,
        List<string> newlyWritten,
        CancellationToken ct)
    {
        foreach (string written in newlyWritten)
        {
            if (!backupFiles.ContainsKey(written) && File.Exists(written))
            {
                try { File.Delete(written); } catch { }
            }
        }
        foreach (var kv in backupFiles)
        {
            await File.WriteAllBytesAsync(kv.Key, kv.Value, ct).ConfigureAwait(false);
        }
    }

    public static async ValueTask<bool> TryHandleRequestAsync(
        HttpContext context,
        KiteHomeLayout layout,
        FleetSyncConfig config,
        Func<FleetConfigBundle, Task<(bool Valid, string? Error)>>? postApplyValidator = null)
    {
        if (!config.Enabled)
        {
            return false;
        }

        string prefix = string.IsNullOrWhiteSpace(config.EndpointPath) ? "/__kite/fleet" : config.EndpointPath.TrimEnd('/');
        string path = context.Request.Path.Value ?? "/";
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(config.SharedAuthToken))
        {
            string? presented = context.Request.Headers["X-Kite-Fleet-Token"].FirstOrDefault();
            if (presented is null || !FixedTimeEquals(presented, config.SharedAuthToken))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return true;
            }
        }

        string sub = path[prefix.Length..];
        if (sub.Equals("/sync", StringComparison.OrdinalIgnoreCase) && HttpMethods.IsPost(context.Request.Method))
        {
            SignedFleetBundleEnvelope? env = await JsonSerializer.DeserializeAsync(
                context.Request.Body,
                FleetJsonContext.Default.SignedFleetBundleEnvelope,
                context.RequestAborted).ConfigureAwait(false);
            if (env is null)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return true;
            }

            (bool applied, bool rolledBack, string msg) = await VerifyAndApplyBundleAsync(
                layout, env, config, postApplyValidator, ct: context.RequestAborted).ConfigureAwait(false);

            context.Response.StatusCode = applied ? StatusCodes.Status200OK : StatusCodes.Status422UnprocessableEntity;
            context.Response.ContentType = "application/json; charset=utf-8";
            string resp = $$"""{"applied":{{(applied ? "true" : "false")}},"rolledBack":{{(rolledBack ? "true" : "false")}},"message":{{JsonSerializer.Serialize(msg)}}}""";
            await context.Response.WriteAsync(resp, context.RequestAborted).ConfigureAwait(false);
            return true;
        }

        if (sub.Equals("/status", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "application/json; charset=utf-8";
            string resp = $$"""{"enabled":true,"role":{{JsonSerializer.Serialize(config.Role)}},"signingSuite":{{JsonSerializer.Serialize(GridCrypto.SigningAlgorithmSuite)}},"trustedKeys":{{config.TrustedPrimaryPublicKeys.Count}}}""";
            await context.Response.WriteAsync(resp, context.RequestAborted).ConfigureAwait(false);
            return true;
        }

        return false;
    }

    private static bool FixedTimeEquals(string a, string b)
    {
        byte[] ba = Encoding.UTF8.GetBytes(a);
        byte[] bb = Encoding.UTF8.GetBytes(b);
        return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
    }
}
