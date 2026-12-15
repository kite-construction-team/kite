using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Kite.Core.Models;
using Microsoft.AspNetCore.Http;

namespace Kite.Server.HttpModules;

/// <summary>
/// Generates and validates expiring signed URLs (<c>?exp=&lt;unix&gt;&amp;sig=&lt;b64url&gt;</c>)
/// using constant-time <b>HMAC-SHA384</b> or asymmetric <b>ECDSA-P384</b> signatures with optional client-IP binding.
/// </summary>
public static class SignedUrlValidator
{
    public static string SignPathHmacSha384(
        string path,
        DateTimeOffset expiresUtc,
        string hmacSecret,
        string method = "GET",
        string? clientIp = null,
        string expParam = "exp",
        string sigParam = "sig")
    {
        long expUnix = expiresUtc.ToUnixTimeSeconds();
        byte[] canonical = BuildCanonicalPayload(method, path, expUnix, clientIp);
        byte[] mac = HMACSHA384.HashData(Encoding.UTF8.GetBytes(hmacSecret), canonical);
        string sig = EdgeAuthenticationModule.EncodeBase64Url(mac);
        string sep = path.Contains('?') ? "&" : "?";
        return $"{path}{sep}{expParam}={expUnix}&{sigParam}={sig}";
    }

    public static string SignPathEcdsaP384(
        string path,
        DateTimeOffset expiresUtc,
        string ecdsaP384PrivateKeyPem,
        string method = "GET",
        string? clientIp = null,
        string expParam = "exp",
        string sigParam = "sig")
    {
        long expUnix = expiresUtc.ToUnixTimeSeconds();
        byte[] canonical = BuildCanonicalPayload(method, path, expUnix, clientIp);
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(ecdsaP384PrivateKeyPem);
        if (ecdsa.KeySize < 384)
        {
            throw new CryptographicException("Signed URL asymmetric keys must be at least ECDSA P-384.");
        }
        byte[] sigBytes = ecdsa.SignData(canonical, HashAlgorithmName.SHA384);
        string sig = EdgeAuthenticationModule.EncodeBase64Url(sigBytes);
        string sep = path.Contains('?') ? "&" : "?";
        return $"{path}{sep}{expParam}={expUnix}&{sigParam}={sig}";
    }

    public static bool IsProtectedPath(string requestPath, SignedUrlConfig config)
    {
        if (!config.Enabled || config.ProtectedPathPrefixes.Count == 0)
        {
            return false;
        }

        foreach (string prefix in config.ProtectedPathPrefixes)
        {
            if (!string.IsNullOrWhiteSpace(prefix) &&
                requestPath.StartsWith(prefix.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public static bool Validate(
        HttpContext context,
        SignedUrlConfig config,
        TimeProvider timeProvider,
        out string? error)
    {
        error = null;
        string reqPath = context.Request.Path.Value ?? "/";
        if (!IsProtectedPath(reqPath, config))
        {
            return true;
        }

        string expKey = string.IsNullOrWhiteSpace(config.ExpiresQueryParam) ? "exp" : config.ExpiresQueryParam;
        string sigKey = string.IsNullOrWhiteSpace(config.SignatureQueryParam) ? "sig" : config.SignatureQueryParam;

        string? expRaw = context.Request.Query[expKey].FirstOrDefault();
        string? sigRaw = context.Request.Query[sigKey].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(expRaw) || string.IsNullOrWhiteSpace(sigRaw))
        {
            error = $"Missing signed URL query parameters '{expKey}' and '{sigKey}'.";
            return false;
        }

        if (!long.TryParse(expRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long expUnix))
        {
            error = "Invalid signed URL expiration timestamp.";
            return false;
        }

        if (timeProvider.GetUtcNow().ToUnixTimeSeconds() > expUnix)
        {
            error = "Signed URL has expired.";
            return false;
        }

        string? boundIp = config.BindClientIp ? (context.Connection.RemoteIpAddress?.ToString() ?? "127.0.0.1") : null;
        byte[] canonical = BuildCanonicalPayload(context.Request.Method, reqPath, expUnix, boundIp);

        byte[] presentedSig;
        try
        {
            presentedSig = EdgeAuthenticationModule.DecodeBase64Url(sigRaw.Trim());
        }
        catch
        {
            error = "Signed URL signature is not valid Base64Url.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(config.EcdsaP384PublicKeyPem))
        {
            try
            {
                using var ecdsa = ECDsa.Create();
                ecdsa.ImportFromPem(config.EcdsaP384PublicKeyPem);
                if (ecdsa.KeySize < 384)
                {
                    error = "Configured signed URL public key is weaker than P-384.";
                    return false;
                }
                if (ecdsa.VerifyData(canonical, presentedSig, HashAlgorithmName.SHA384))
                {
                    return true;
                }
            }
            catch
            {
            }
            error = "Signed URL ECDSA-P384 signature verification failed.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(config.HmacSecret))
        {
            Span<byte> expected = stackalloc byte[48];
            HMACSHA384.HashData(Encoding.UTF8.GetBytes(config.HmacSecret), canonical, expected);
            if (presentedSig.Length == expected.Length && CryptographicOperations.FixedTimeEquals(expected, presentedSig))
            {
                return true;
            }
            error = "Signed URL HMAC-SHA384 signature verification failed.";
            return false;
        }

        error = "Signed URL protection is enabled but neither HmacSecret nor EcdsaP384PublicKeyPem is configured.";
        return false;
    }

    private static byte[] BuildCanonicalPayload(string method, string path, long expUnix, string? clientIp)
    {
        string normalizedMethod = string.IsNullOrWhiteSpace(method) ? "GET" : method.Trim().ToUpperInvariant();
        string rawPath = path;
        int qIdx = rawPath.IndexOf('?');
        if (qIdx >= 0) rawPath = rawPath[..qIdx];
        string canonical = $"{normalizedMethod}|{rawPath}|{expUnix}|{clientIp ?? ""}";
        return Encoding.UTF8.GetBytes(canonical);
    }
}
