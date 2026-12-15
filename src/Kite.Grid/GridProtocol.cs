using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kite.Grid;

public sealed class GridHttpRequest
{
    public string Method { get; set; } = "GET";
    public string Path { get; set; } = "/";
    public string Query { get; set; } = "";
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? BodyBase64 { get; set; }

    public byte[] GetBodyBytes() =>
        string.IsNullOrEmpty(BodyBase64) ? [] : Convert.FromBase64String(BodyBase64);
}

public sealed class GridHttpResponse
{
    public int Status { get; set; } = 200;
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? BodyBase64 { get; set; }
    public string? BodyText { get; set; }

    public byte[] GetBodyBytes()
    {
        if (!string.IsNullOrEmpty(BodyBase64))
        {
            return Convert.FromBase64String(BodyBase64);
        }
        return string.IsNullOrEmpty(BodyText) ? [] : Encoding.UTF8.GetBytes(BodyText);
    }
}

public sealed class GridExecutionResult
{
    public required GridHttpResponse Response { get; init; }
    public required ulong FuelConsumed { get; init; }
    public required double DurationMs { get; init; }
    public required string AbiUsed { get; init; }
    public string? Error { get; init; }
    public bool Succeeded => Error is null;
}

public sealed class GridModuleInfo
{
    public string Slug { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long SizeBytes { get; set; }
    public string? SignatureBase64 { get; set; }
    public string? PublicKeyBase64 { get; set; }
    public string? SignatureSuite { get; set; }
    public DateTimeOffset UploadedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class GridNodeInfo
{
    public string NodeId { get; set; } = "";
    public string Region { get; set; } = "default";
    public string CryptoSuite { get; set; } = GridCrypto.KemAlgorithmSuite;
    public int MaxConcurrentJobs { get; set; } = 4;
    public int ActiveJobs { get; set; }
    public long TotalJobsServed { get; set; }
    public long TotalJobsFailed { get; set; }
    public bool PausedForLocalLoad { get; set; }
    public double LocalServerRps { get; set; }
    public List<string> CachedModules { get; set; } = [];
    public DateTimeOffset ConnectedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastHeartbeatUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class GridNodeLocalStatus
{
    public bool Enabled { get; set; }
    public bool Connected { get; set; }
    public bool PausedForLocalLoad { get; set; }
    public string NodeId { get; set; } = "";
    public string Region { get; set; } = "default";
    public string? CoordinatorUrl { get; set; }
    public string? ActiveCoordinatorUrl { get; set; }
    public string CryptoSuite { get; set; } = GridCrypto.KemAlgorithmSuite;
    public string SigningSuite { get; set; } = GridCrypto.SigningAlgorithmSuite;
    public int ActiveJobs { get; set; }
    public int MaxConcurrentJobs { get; set; }
    public long TotalJobsServed { get; set; }
    public long TotalJobsFailed { get; set; }
    public ulong TotalFuelConsumed { get; set; }
    public int CachedModuleCount { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class GridCoordinatorStatus
{
    public string ListenUrl { get; set; } = "";
    public string TransportCryptoSuite { get; set; } = GridCrypto.KemAlgorithmSuite;
    public string ModuleSigningSuite { get; set; } = GridCrypto.SigningAlgorithmSuite;
    public int ConnectedNodes { get; set; }
    public int AvailableNodes { get; set; }
    public int DeployedModules { get; set; }
    public long TotalDispatchedJobs { get; set; }
    public long TotalFailedJobs { get; set; }
    public List<GridNodeInfo> Nodes { get; set; } = [];
    public List<GridModuleInfo> Modules { get; set; } = [];
}

public sealed class GridWireMessage
{
    /// <summary>
    /// Frame type: <c>hello</c>, <c>hello_ack</c>, <c>sealed</c>, <c>heartbeat</c>, <c>job</c>, <c>job_result</c>, <c>error</c>.
    /// </summary>
    public string Type { get; set; } = "";

    public string? JobId { get; set; }
    public string? NodeId { get; set; }
    public string? Region { get; set; }
    public string? JoinToken { get; set; }
    public int MaxConcurrentJobs { get; set; }
    public int ActiveJobs { get; set; }
    public long TotalJobsServed { get; set; }
    public long TotalJobsFailed { get; set; }
    public bool PausedForLocalLoad { get; set; }
    public double LocalServerRps { get; set; }
    public List<string>? CachedModules { get; set; }

    // Hybrid post-quantum key agreement fields (hello / hello_ack)
    public string? KemSuite { get; set; }
    public string? KemEcdhPublicKeyBase64 { get; set; }
    public string? KemMlKemPublicKeyBase64 { get; set; }
    public string? KemMlKemCiphertextBase64 { get; set; }
    public string? KemNonceBase64 { get; set; }

    // Optional PQC Node Identity Pinning (ECDSA-P384 + ML-DSA-87 signature over nodeId + clientNonce)
    public string? NodeIdentityPublicKeyBase64 { get; set; }
    public string? NodeIdentitySignatureBase64 { get; set; }

    // Sealed AES-256-GCM envelope fields (Type == "sealed")
    public long SealedSeq { get; set; }
    public string? SealedNonceBase64 { get; set; }
    public string? SealedCiphertextBase64 { get; set; }
    public string? SealedTagBase64 { get; set; }

    public string? ModuleSlug { get; set; }
    public string? ModuleSha256 { get; set; }
    public string? SignatureBase64 { get; set; }
    public string? PublicKeyBase64 { get; set; }
    public GridHttpRequest? Request { get; set; }
    public GridHttpResponse? Response { get; set; }
    public ulong FuelConsumed { get; set; }
    public double DurationMs { get; set; }
    public string? Error { get; set; }
}

public sealed class GridMapRequest
{
    public List<GridHttpRequest> Items { get; set; } = [];
    public string? PreferredRegion { get; set; }
    public int MaxParallelism { get; set; } = 16;
}

public sealed class GridMapItemResult
{
    public int Index { get; set; }
    public string? NodeId { get; set; }
    public string? Region { get; set; }
    public GridHttpResponse? Response { get; set; }
    public ulong FuelConsumed { get; set; }
    public double DurationMs { get; set; }
    public string? Error { get; set; }
    public bool Succeeded => Error is null;
}

public sealed class GridMapResponse
{
    public string Slug { get; set; } = "";
    public int TotalItems { get; set; }
    public int SucceededCount { get; set; }
    public int FailedCount { get; set; }
    public ulong TotalFuelConsumed { get; set; }
    public double TotalDurationMs { get; set; }
    public List<GridMapItemResult> Results { get; set; } = [];
}

[JsonSourceGenerationOptions(
    WriteIndented = false,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(GridHttpRequest))]
[JsonSerializable(typeof(GridHttpResponse))]
[JsonSerializable(typeof(GridModuleInfo))]
[JsonSerializable(typeof(List<GridModuleInfo>))]
[JsonSerializable(typeof(GridNodeInfo))]
[JsonSerializable(typeof(List<GridNodeInfo>))]
[JsonSerializable(typeof(GridNodeLocalStatus))]
[JsonSerializable(typeof(GridCoordinatorStatus))]
[JsonSerializable(typeof(GridWireMessage))]
[JsonSerializable(typeof(GridMapRequest))]
[JsonSerializable(typeof(GridMapItemResult))]
[JsonSerializable(typeof(GridMapResponse))]
public partial class GridJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Post-quantum hybrid cryptography for Kite Grid (CNSA 2.0 / NIST Level 5 class):
/// <list type="bullet">
///   <item>Plugin/module authenticity: Hybrid <b>ECDSA P-384 (SHA-384) + ML-DSA-87 (FIPS 204)</b> dual signatures (strictly rejects P-256 or weaker).</item>
///   <item>Control-plane &amp; plugin confidentiality: Hybrid <b>ECDH P-384 + ML-KEM-1024 (FIPS 203) + HKDF-SHA384 + AES-256-GCM</b>.</item>
/// </list>
/// </summary>
public static class GridCrypto
{
    public const string SigningAlgorithmSuite = "ECDSA-P384+ML-DSA-87";
    public const string KemAlgorithmSuite = "ECDH-P384+ML-KEM-1024+AES-256-GCM";

    private const string EcdsaPrivatePemLabel = "KITE GRID ECDSA-P384 PRIVATE KEY";
    private const string MlDsaPrivatePemLabel = "KITE GRID ML-DSA-87 PRIVATE KEY";
    private const string EcdhPrivatePemLabel = "KITE GRID ECDH-P384 PRIVATE KEY";
    private const string MlKemPrivatePemLabel = "KITE GRID ML-KEM-1024 PRIVATE KEY";

    private static ReadOnlySpan<byte> PubKeyMagicV2 => "KGP2"u8;
    private static ReadOnlySpan<byte> SigMagicV2 => "KGS2"u8;
    private static ReadOnlySpan<byte> KemPubMagicV1 => "KGK1"u8;
    private static ReadOnlySpan<byte> SealedEnvelopeMagicV1 => "KGE1"u8;
    private static ReadOnlySpan<byte> SigningDomainContext => "kite-grid-module-v2"u8;

    private static ReadOnlySpan<byte> SessionInfoC2N => "kite-grid-v2-c2n-p384-mlkem1024"u8;
    private static ReadOnlySpan<byte> SessionInfoN2C => "kite-grid-v2-n2c-p384-mlkem1024"u8;
    private static ReadOnlySpan<byte> EnvelopeInfo => "kite-grid-v2-envelope-p384-mlkem1024"u8;

    public static string ComputeSha256Hex(ReadOnlySpan<byte> bytes)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static byte[] ComputeSha384(ReadOnlySpan<byte> bytes)
    {
        byte[] hash = new byte[48];
        SHA384.HashData(bytes, hash);
        return hash;
    }

    private static void EnsurePostQuantumSupported()
    {
        if (!MLDsa.IsSupported || !MLKem.IsSupported)
        {
            throw new PlatformNotSupportedException(
                "Kite Grid requires OS/runtime support for FIPS 203 (ML-KEM) and FIPS 204 (ML-DSA) post-quantum cryptography.");
        }
    }

    // -------------------------------------------------------------------------
    // 1. Hybrid Plugin Signing: ECDSA P-384 (SHA-384) + ML-DSA-87 (FIPS 204)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Generates a hybrid <b>ECDSA P-384 + ML-DSA-87</b> signing keypair.
    /// The private key is a multi-block PEM bundle; the public key is a canonical Base64 binary envelope (<c>KGP2</c>).
    /// </summary>
    public static (string PrivateKeyPem, string PublicKeyBase64) GenerateSigningKeyPair()
    {
        EnsurePostQuantumSupported();

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        using var mldsa = MLDsa.GenerateKey(MLDsaAlgorithm.MLDsa87);

        byte[] ecdsaPriv = ecdsa.ExportPkcs8PrivateKey();
        byte[] mldsaSeed = mldsa.ExportMLDsaPrivateSeed();
        try
        {
            string privPem =
                PemEncoding.WriteString(EcdsaPrivatePemLabel, ecdsaPriv) + "\n" +
                PemEncoding.WriteString(MlDsaPrivatePemLabel, mldsaSeed);

            string pubB64 = EncodeTwoPartEnvelope(
                PubKeyMagicV2,
                ecdsa.ExportSubjectPublicKeyInfo(),
                mldsa.ExportMLDsaPublicKey());

            return (privPem, pubB64);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ecdsaPriv);
            CryptographicOperations.ZeroMemory(mldsaSeed);
        }
    }

    /// <summary>
    /// Signs a WebAssembly module with BOTH <b>ECDSA P-384 (SHA-384)</b> and <b>ML-DSA-87</b> over a domain-separated SHA-384 digest.
    /// Rejects any ECDSA key weaker than P-384 or ML-DSA algorithm weaker than ML-DSA-65.
    /// </summary>
    public static (string SignatureBase64, string PublicKeyBase64) SignModule(ReadOnlySpan<byte> wasmBytes, string privateKeyPem)
    {
        EnsurePostQuantumSupported();

        (byte[] ecdsaPriv, byte[] mldsaSeed) = ParseDualPem(privateKeyPem, EcdsaPrivatePemLabel, MlDsaPrivatePemLabel);
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportPkcs8PrivateKey(ecdsaPriv, out _);
            EnsureMinimumClassicalStrength(ecdsa.KeySize, "ECDSA");

            using var mldsa = MLDsa.ImportMLDsaPrivateSeed(MLDsaAlgorithm.MLDsa87, mldsaSeed);
            EnsureMinimumMlDsaStrength(mldsa.Algorithm);

            byte[] signingPayload = BuildSigningPayload(wasmBytes);
            byte[] ecdsaSig = ecdsa.SignData(signingPayload, HashAlgorithmName.SHA384);
            byte[] mldsaSig = mldsa.SignData(signingPayload, SigningDomainContext.ToArray());

            string sigB64 = EncodeTwoPartEnvelope(SigMagicV2, ecdsaSig, mldsaSig);
            string pubB64 = EncodeTwoPartEnvelope(
                PubKeyMagicV2,
                ecdsa.ExportSubjectPublicKeyInfo(),
                mldsa.ExportMLDsaPublicKey());

            return (sigB64, pubB64);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ecdsaPriv);
            CryptographicOperations.ZeroMemory(mldsaSeed);
        }
    }

    /// <summary>
    /// Verifies BOTH the <b>ECDSA P-384 (SHA-384)</b> and <b>ML-DSA-87</b> signatures on a Wasm module.
    /// Strictly rejects legacy P-256 keys, single-algorithm downgrades, or untrusted signers.
    /// </summary>
    public static bool VerifyModuleSignature(
        ReadOnlySpan<byte> wasmBytes,
        string? signatureBase64,
        string? publicKeyBase64,
        IReadOnlyCollection<string>? trustedPublicKeys = null)
    {
        if (string.IsNullOrWhiteSpace(signatureBase64) || string.IsNullOrWhiteSpace(publicKeyBase64))
        {
            return false;
        }

        if (!MLDsa.IsSupported)
        {
            return false;
        }

        string trimmedPub = publicKeyBase64.Trim();
        if (trustedPublicKeys is { Count: > 0 } &&
            !trustedPublicKeys.Any(k => FixedTimeStringEquals(k.Trim(), trimmedPub)))
        {
            return false;
        }

        try
        {
            if (!TryDecodeTwoPartEnvelope(trimmedPub, PubKeyMagicV2, out byte[] ecdsaPubDer, out byte[] mldsaPubDer))
            {
                return false;
            }

            if (!TryDecodeTwoPartEnvelope(signatureBase64.Trim(), SigMagicV2, out byte[] ecdsaSig, out byte[] mldsaSig))
            {
                return false;
            }

            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(ecdsaPubDer, out _);
            if (ecdsa.KeySize < 384)
            {
                return false;
            }

            using var mldsa = MLDsa.ImportMLDsaPublicKey(MLDsaAlgorithm.MLDsa87, mldsaPubDer);
            if (mldsa.Algorithm != MLDsaAlgorithm.MLDsa87)
            {
                return false;
            }

            byte[] signingPayload = BuildSigningPayload(wasmBytes);
            bool ecdsaOk = ecdsa.VerifyData(signingPayload, ecdsaSig, HashAlgorithmName.SHA384);
            bool mldsaOk = mldsa.VerifyData(signingPayload, mldsaSig, SigningDomainContext);

            return ecdsaOk && mldsaOk;
        }
        catch
        {
            return false;
        }
    }

    private static byte[] BuildSigningPayload(ReadOnlySpan<byte> wasmBytes)
    {
        Span<byte> digest = stackalloc byte[48];
        SHA384.HashData(wasmBytes, digest);
        byte[] payload = new byte[SigningDomainContext.Length + 1 + digest.Length];
        SigningDomainContext.CopyTo(payload);
        payload[SigningDomainContext.Length] = 0x00;
        digest.CopyTo(payload.AsSpan(SigningDomainContext.Length + 1));
        return payload;
    }

    /// <summary>
    /// Signs a contributor node's handshake identity (<c>nodeId</c> + ephemeral <c>clientNonceBase64</c>)
    /// using hybrid <b>ECDSA P-384 + ML-DSA-87</b> for pinned-node coordinator authentication.
    /// </summary>
    public static (string SignatureBase64, string PublicKeyBase64) SignNodeIdentity(
        string nodeId,
        string clientNonceBase64,
        string nodeIdentityPrivateKeyPem)
    {
        byte[] challenge = Encoding.UTF8.GetBytes($"kite-grid-node-id-v1|{nodeId.Trim()}|{clientNonceBase64.Trim()}");
        return SignModule(challenge, nodeIdentityPrivateKeyPem);
    }

    /// <summary>
    /// Verifies a contributor node's hybrid <b>ECDSA P-384 + ML-DSA-87</b> identity signature against a coordinator's pinned public keys.
    /// </summary>
    public static bool VerifyNodeIdentity(
        string nodeId,
        string? clientNonceBase64,
        string? signatureBase64,
        string? publicKeyBase64,
        IReadOnlyCollection<string> pinnedPublicKeys)
    {
        if (string.IsNullOrWhiteSpace(clientNonceBase64) || pinnedPublicKeys is not { Count: > 0 })
        {
            return false;
        }

        byte[] challenge = Encoding.UTF8.GetBytes($"kite-grid-node-id-v1|{nodeId.Trim()}|{clientNonceBase64.Trim()}");
        return VerifyModuleSignature(challenge, signatureBase64, publicKeyBase64, pinnedPublicKeys);
    }

    // -------------------------------------------------------------------------
    // 2. Hybrid Post-Quantum KEM: ECDH P-384 + ML-KEM-1024 (FIPS 203)
    //    (a) Ephemeral Forward-Secret WebSocket Session Handshake
    //    (b) One-Shot Sealed Plugin / Payload Envelope Encryption
    // -------------------------------------------------------------------------

    /// <summary>
    /// Generates a long-term or ephemeral <b>ECDH P-384 + ML-KEM-1024</b> recipient keypair for sealing confidential plugin payloads.
    /// </summary>
    public static (string PrivateKeyPem, string PublicKeyBase64) GenerateKemKeyPair()
    {
        EnsurePostQuantumSupported();

        using var ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP384);
        using var mlkem = MLKem.GenerateKey(MLKemAlgorithm.MLKem1024);

        byte[] ecdhPriv = ecdh.ExportPkcs8PrivateKey();
        byte[] mlkemSeed = mlkem.ExportPrivateSeed();
        try
        {
            string privPem =
                PemEncoding.WriteString(EcdhPrivatePemLabel, ecdhPriv) + "\n" +
                PemEncoding.WriteString(MlKemPrivatePemLabel, mlkemSeed);

            string pubB64 = EncodeTwoPartEnvelope(
                KemPubMagicV1,
                ecdh.ExportSubjectPublicKeyInfo(),
                mlkem.ExportEncapsulationKey());

            return (privPem, pubB64);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ecdhPriv);
            CryptographicOperations.ZeroMemory(mlkemSeed);
        }
    }

    /// <summary>
    /// Encrypts an arbitrary payload (such as a confidential Wasm plugin) to a recipient's <b>ECDH P-384 + ML-KEM-1024</b> public key
    /// using ephemeral ECDH P-384 + ML-KEM-1024 + HKDF-SHA384 + AES-256-GCM.
    /// </summary>
    public static byte[] SealHybridPayload(
        ReadOnlySpan<byte> plaintext,
        string recipientPublicKeyBase64,
        ReadOnlySpan<byte> associatedData = default)
    {
        EnsurePostQuantumSupported();

        if (!TryDecodeTwoPartEnvelope(recipientPublicKeyBase64.Trim(), KemPubMagicV1, out byte[] recipEcdhSpki, out byte[] recipMlKemEk))
        {
            throw new CryptographicException("Invalid Kite Grid hybrid P-384 + ML-KEM-1024 public key.");
        }

        using var recipEcdh = ECDiffieHellman.Create();
        recipEcdh.ImportSubjectPublicKeyInfo(recipEcdhSpki, out _);
        EnsureMinimumClassicalStrength(recipEcdh.KeySize, "ECDH");

        using var ephEcdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP384);
        using var recipMlKem = MLKem.ImportEncapsulationKey(MLKemAlgorithm.MLKem1024, recipMlKemEk);

        byte[] ephPubSpki = ephEcdh.ExportSubjectPublicKeyInfo();
        byte[] ecdhSecret = ephEcdh.DeriveRawSecretAgreement(recipEcdh.PublicKey);
        recipMlKem.Encapsulate(out byte[] mlkemCt, out byte[] mlkemSecret);

        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] aesKey = DeriveHybridKey(ecdhSecret, mlkemSecret, nonce, ephPubSpki, mlkemCt, EnvelopeInfo);
        try
        {
            byte[] ciphertext = new byte[plaintext.Length];
            byte[] tag = new byte[16];
            using (var gcm = new AesGcm(aesKey, 16))
            {
                gcm.Encrypt(nonce, plaintext, ciphertext, tag, associatedData);
            }

            // Wire envelope: [4B "KGE1"][2B ephPubLen][ephPub][2B mlkemCtLen][mlkemCt][12B nonce][16B tag][ciphertext]
            int totalLen = 4 + 2 + ephPubSpki.Length + 2 + mlkemCt.Length + 12 + 16 + ciphertext.Length;
            byte[] output = new byte[totalLen];
            int offset = 0;
            SealedEnvelopeMagicV1.CopyTo(output.AsSpan(offset));
            offset += 4;
            BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(offset), (ushort)ephPubSpki.Length);
            offset += 2;
            ephPubSpki.CopyTo(output.AsSpan(offset));
            offset += ephPubSpki.Length;
            BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(offset), (ushort)mlkemCt.Length);
            offset += 2;
            mlkemCt.CopyTo(output.AsSpan(offset));
            offset += mlkemCt.Length;
            nonce.CopyTo(output.AsSpan(offset));
            offset += 12;
            tag.CopyTo(output.AsSpan(offset));
            offset += 16;
            ciphertext.CopyTo(output.AsSpan(offset));
            return output;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ecdhSecret);
            CryptographicOperations.ZeroMemory(mlkemSecret);
            CryptographicOperations.ZeroMemory(aesKey);
        }
    }

    /// <summary>
    /// Decrypts and authenticates an <b>ECDH P-384 + ML-KEM-1024 + AES-256-GCM</b> sealed envelope using the recipient's hybrid private key.
    /// </summary>
    public static byte[] OpenHybridPayload(
        ReadOnlySpan<byte> envelope,
        string recipientPrivateKeyPem,
        ReadOnlySpan<byte> associatedData = default)
    {
        EnsurePostQuantumSupported();

        if (envelope.Length < 4 + 2 + 2 + 12 + 16 || !envelope[..4].SequenceEqual(SealedEnvelopeMagicV1))
        {
            throw new CryptographicException("Invalid Kite Grid hybrid sealed envelope header.");
        }

        int offset = 4;
        ushort ephPubLen = BinaryPrimitives.ReadUInt16BigEndian(envelope.Slice(offset, 2));
        offset += 2;
        if (offset + ephPubLen + 2 > envelope.Length)
        {
            throw new CryptographicException("Truncated ephemeral ECDH P-384 public key.");
        }
        ReadOnlySpan<byte> ephPubSpki = envelope.Slice(offset, ephPubLen);
        offset += ephPubLen;

        ushort mlkemCtLen = BinaryPrimitives.ReadUInt16BigEndian(envelope.Slice(offset, 2));
        offset += 2;
        if (offset + mlkemCtLen + 12 + 16 > envelope.Length)
        {
            throw new CryptographicException("Truncated ML-KEM-1024 ciphertext.");
        }
        ReadOnlySpan<byte> mlkemCt = envelope.Slice(offset, mlkemCtLen);
        offset += mlkemCtLen;

        ReadOnlySpan<byte> nonce = envelope.Slice(offset, 12);
        offset += 12;
        ReadOnlySpan<byte> tag = envelope.Slice(offset, 16);
        offset += 16;
        ReadOnlySpan<byte> ciphertext = envelope[offset..];

        (byte[] ecdhPriv, byte[] mlkemSeed) = ParseDualPem(recipientPrivateKeyPem, EcdhPrivatePemLabel, MlKemPrivatePemLabel);
        try
        {
            using var recipEcdh = ECDiffieHellman.Create();
            recipEcdh.ImportPkcs8PrivateKey(ecdhPriv, out _);
            EnsureMinimumClassicalStrength(recipEcdh.KeySize, "ECDH");

            using var ephEcdh = ECDiffieHellman.Create();
            ephEcdh.ImportSubjectPublicKeyInfo(ephPubSpki, out _);
            EnsureMinimumClassicalStrength(ephEcdh.KeySize, "ECDH");

            using var recipMlKem = MLKem.ImportPrivateSeed(MLKemAlgorithm.MLKem1024, mlkemSeed);
            if (recipMlKem.Algorithm != MLKemAlgorithm.MLKem1024)
            {
                throw new CryptographicException("Recipient ML-KEM key must use ML-KEM-1024.");
            }

            byte[] ecdhSecret = recipEcdh.DeriveRawSecretAgreement(ephEcdh.PublicKey);
            byte[] mlkemSecret = recipMlKem.Decapsulate(mlkemCt.ToArray());
            byte[] aesKey = DeriveHybridKey(ecdhSecret, mlkemSecret, nonce, ephPubSpki, mlkemCt, EnvelopeInfo);
            try
            {
                byte[] plaintext = new byte[ciphertext.Length];
                using var gcm = new AesGcm(aesKey, 16);
                gcm.Decrypt(nonce, ciphertext, tag, plaintext, associatedData);
                return plaintext;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(ecdhSecret);
                CryptographicOperations.ZeroMemory(mlkemSecret);
                CryptographicOperations.ZeroMemory(aesKey);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ecdhPriv);
            CryptographicOperations.ZeroMemory(mlkemSeed);
        }
    }

    internal static byte[] DeriveHybridKey(
        ReadOnlySpan<byte> ecdhSecret,
        ReadOnlySpan<byte> mlkemSecret,
        ReadOnlySpan<byte> transcriptA,
        ReadOnlySpan<byte> transcriptB,
        ReadOnlySpan<byte> transcriptC,
        ReadOnlySpan<byte> info)
    {
        byte[] ikm = new byte[ecdhSecret.Length + mlkemSecret.Length];
        ecdhSecret.CopyTo(ikm);
        mlkemSecret.CopyTo(ikm.AsSpan(ecdhSecret.Length));

        using var incHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA384);
        incHash.AppendData(transcriptA);
        incHash.AppendData(transcriptB);
        incHash.AppendData(transcriptC);
        byte[] salt = incHash.GetHashAndReset();

        try
        {
            byte[] derived = new byte[32];
            HKDF.DeriveKey(HashAlgorithmName.SHA384, ikm, derived, salt, info);
            return derived;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ikm);
            CryptographicOperations.ZeroMemory(salt);
        }
    }

    /// <summary>
    /// Initiates an ephemeral <b>ECDH P-384 + ML-KEM-1024</b> key agreement on the contributor node side.
    /// </summary>
    public static GridKemClientHandshake BeginClientHandshake()
    {
        EnsurePostQuantumSupported();
        return new GridKemClientHandshake();
    }

    /// <summary>
    /// Accepts a contributor node's <b>ECDH P-384 + ML-KEM-1024</b> handshake on the Coordinator side,
    /// returning the <c>hello_ack</c> response fields and the established directional <see cref="GridHybridSession"/>.
    /// </summary>
    public static (GridWireMessage HelloAck, GridHybridSession Session) AcceptServerHandshake(
        string nodeId,
        GridWireMessage helloMessage)
    {
        EnsurePostQuantumSupported();

        if (!string.Equals(helloMessage.KemSuite, KemAlgorithmSuite, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(helloMessage.KemEcdhPublicKeyBase64) ||
            string.IsNullOrWhiteSpace(helloMessage.KemMlKemPublicKeyBase64) ||
            string.IsNullOrWhiteSpace(helloMessage.KemNonceBase64))
        {
            throw new CryptographicException(
                $"Contributor node '{nodeId}' did not negotiate required post-quantum suite '{KemAlgorithmSuite}'.");
        }

        byte[] clientEcdhPubDer = Convert.FromBase64String(helloMessage.KemEcdhPublicKeyBase64.Trim());
        byte[] clientMlKemEk = Convert.FromBase64String(helloMessage.KemMlKemPublicKeyBase64.Trim());
        byte[] clientNonce = Convert.FromBase64String(helloMessage.KemNonceBase64.Trim());
        if (clientNonce.Length != 32)
        {
            throw new CryptographicException("Invalid client KEM nonce length (expected 32 bytes).");
        }

        using var clientEcdh = ECDiffieHellman.Create();
        clientEcdh.ImportSubjectPublicKeyInfo(clientEcdhPubDer, out _);
        EnsureMinimumClassicalStrength(clientEcdh.KeySize, "ECDH");

        using var serverEcdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP384);
        using var clientMlKem = MLKem.ImportEncapsulationKey(MLKemAlgorithm.MLKem1024, clientMlKemEk);

        byte[] serverEcdhPubDer = serverEcdh.ExportSubjectPublicKeyInfo();
        byte[] serverNonce = RandomNumberGenerator.GetBytes(32);

        byte[] ecdhSecret = serverEcdh.DeriveRawSecretAgreement(clientEcdh.PublicKey);
        clientMlKem.Encapsulate(out byte[] mlkemCiphertext, out byte[] mlkemSecret);

        byte[] transcript = BuildHandshakeTranscript(nodeId, clientNonce, serverNonce, clientEcdhPubDer, serverEcdhPubDer, mlkemCiphertext);
        byte[] c2nKey = DeriveHybridKey(ecdhSecret, mlkemSecret, transcript, SessionInfoC2N, [], SessionInfoC2N);
        byte[] n2cKey = DeriveHybridKey(ecdhSecret, mlkemSecret, transcript, SessionInfoN2C, [], SessionInfoN2C);

        CryptographicOperations.ZeroMemory(ecdhSecret);
        CryptographicOperations.ZeroMemory(mlkemSecret);

        var session = new GridHybridSession(nodeId, isServer: true, sendKey: c2nKey, recvKey: n2cKey);
        var ack = new GridWireMessage
        {
            Type = "hello_ack",
            NodeId = nodeId,
            KemSuite = KemAlgorithmSuite,
            KemEcdhPublicKeyBase64 = Convert.ToBase64String(serverEcdhPubDer),
            KemMlKemCiphertextBase64 = Convert.ToBase64String(mlkemCiphertext),
            KemNonceBase64 = Convert.ToBase64String(serverNonce)
        };
        return (ack, session);
    }

    internal static byte[] BuildHandshakeTranscript(
        string nodeId,
        ReadOnlySpan<byte> clientNonce,
        ReadOnlySpan<byte> serverNonce,
        ReadOnlySpan<byte> clientEcdhPub,
        ReadOnlySpan<byte> serverEcdhPub,
        ReadOnlySpan<byte> mlkemCt)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA384);
        hash.AppendData(Encoding.UTF8.GetBytes(nodeId));
        hash.AppendData(clientNonce);
        hash.AppendData(serverNonce);
        hash.AppendData(clientEcdhPub);
        hash.AppendData(serverEcdhPub);
        hash.AppendData(mlkemCt);
        return hash.GetHashAndReset();
    }

    internal static void EnsureMinimumClassicalStrength(int keySizeBits, string algorithmName)
    {
        if (keySizeBits < 384)
        {
            throw new CryptographicException(
                $"{algorithmName} key size {keySizeBits}-bit is below the Kite Grid minimum requirement of P-384 (384-bit).");
        }
    }

    private static void EnsureMinimumMlDsaStrength(MLDsaAlgorithm algorithm)
    {
        if (algorithm != MLDsaAlgorithm.MLDsa65 && algorithm != MLDsaAlgorithm.MLDsa87)
        {
            throw new CryptographicException(
                $"ML-DSA algorithm '{algorithm.Name}' is below the Kite Grid minimum requirement (ML-DSA-65 / ML-DSA-87).");
        }
    }

    private static string EncodeTwoPartEnvelope(ReadOnlySpan<byte> magic, ReadOnlySpan<byte> partA, ReadOnlySpan<byte> partB)
    {
        byte[] buf = new byte[4 + 2 + partA.Length + 2 + partB.Length];
        magic.CopyTo(buf);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(4, 2), (ushort)partA.Length);
        partA.CopyTo(buf.AsSpan(6));
        int off = 6 + partA.Length;
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(off, 2), (ushort)partB.Length);
        partB.CopyTo(buf.AsSpan(off + 2));
        return Convert.ToBase64String(buf);
    }

    private static bool TryDecodeTwoPartEnvelope(string base64, ReadOnlySpan<byte> expectedMagic, out byte[] partA, out byte[] partB)
    {
        partA = [];
        partB = [];
        byte[] raw;
        try
        {
            raw = Convert.FromBase64String(base64);
        }
        catch
        {
            return false;
        }

        if (raw.Length < 8 || !raw.AsSpan(0, 4).SequenceEqual(expectedMagic))
        {
            return false;
        }

        ushort lenA = BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(4, 2));
        int off = 6 + lenA;
        if (off + 2 > raw.Length)
        {
            return false;
        }

        ushort lenB = BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(off, 2));
        if (off + 2 + lenB != raw.Length)
        {
            return false;
        }

        partA = raw.AsSpan(6, lenA).ToArray();
        partB = raw.AsSpan(off + 2, lenB).ToArray();
        return true;
    }

    private static (byte[] First, byte[] Second) ParseDualPem(string pemText, string firstLabel, string secondLabel)
    {
        byte[]? first = null;
        byte[]? second = null;
        ReadOnlySpan<char> remaining = pemText.AsSpan();

        while (PemEncoding.TryFind(remaining, out PemFields fields))
        {
            ReadOnlySpan<char> label = remaining[fields.Label];
            byte[] decoded = Convert.FromBase64String(remaining[fields.Base64Data].ToString());
            if (label.SequenceEqual(firstLabel))
            {
                first = decoded;
            }
            else if (label.SequenceEqual(secondLabel))
            {
                second = decoded;
            }
            else
            {
                CryptographicOperations.ZeroMemory(decoded);
            }

            remaining = remaining[fields.Location.End..];
        }

        if (first is null || second is null)
        {
            if (first is not null) CryptographicOperations.ZeroMemory(first);
            if (second is not null) CryptographicOperations.ZeroMemory(second);
            throw new CryptographicException(
                $"Expected hybrid private key PEM containing both '{firstLabel}' and '{secondLabel}' blocks.");
        }

        return (first, second);
    }

    private static bool FixedTimeStringEquals(string a, string b)
    {
        byte[] ab = Encoding.UTF8.GetBytes(a);
        byte[] bb = Encoding.UTF8.GetBytes(b);
        return ab.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ab, bb);
    }
}

/// <summary>
/// Ephemeral client-side state for the <b>ECDH P-384 + ML-KEM-1024</b> WebSocket key agreement.
/// </summary>
public sealed class GridKemClientHandshake : IDisposable
{
    private readonly ECDiffieHellman _ecdh;
    private readonly MLKem _mlkem;
    private readonly byte[] _clientNonce;
    private readonly byte[] _clientEcdhPubDer;
    private readonly byte[] _clientMlKemEk;

    internal GridKemClientHandshake()
    {
        _ecdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP384);
        _mlkem = MLKem.GenerateKey(MLKemAlgorithm.MLKem1024);
        _clientNonce = RandomNumberGenerator.GetBytes(32);
        _clientEcdhPubDer = _ecdh.ExportSubjectPublicKeyInfo();
        _clientMlKemEk = _mlkem.ExportEncapsulationKey();
    }

    public string Suite => GridCrypto.KemAlgorithmSuite;
    public string EcdhPublicKeyBase64 => Convert.ToBase64String(_clientEcdhPubDer);
    public string MlKemPublicKeyBase64 => Convert.ToBase64String(_clientMlKemEk);
    public string ClientNonceBase64 => Convert.ToBase64String(_clientNonce);

    public GridHybridSession Complete(string nodeId, GridWireMessage helloAck)
    {
        if (!string.Equals(helloAck.Type, "hello_ack", StringComparison.Ordinal) ||
            !string.Equals(helloAck.KemSuite, GridCrypto.KemAlgorithmSuite, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(helloAck.KemEcdhPublicKeyBase64) ||
            string.IsNullOrWhiteSpace(helloAck.KemMlKemCiphertextBase64) ||
            string.IsNullOrWhiteSpace(helloAck.KemNonceBase64))
        {
            throw new CryptographicException(
                $"Coordinator did not complete required post-quantum handshake '{GridCrypto.KemAlgorithmSuite}'.");
        }

        byte[] serverEcdhPubDer = Convert.FromBase64String(helloAck.KemEcdhPublicKeyBase64.Trim());
        byte[] mlkemCt = Convert.FromBase64String(helloAck.KemMlKemCiphertextBase64.Trim());
        byte[] serverNonce = Convert.FromBase64String(helloAck.KemNonceBase64.Trim());
        if (serverNonce.Length != 32)
        {
            throw new CryptographicException("Invalid server KEM nonce length (expected 32 bytes).");
        }

        using var serverEcdh = ECDiffieHellman.Create();
        serverEcdh.ImportSubjectPublicKeyInfo(serverEcdhPubDer, out _);
        GridCrypto.EnsureMinimumClassicalStrength(serverEcdh.KeySize, "ECDH");

        byte[] ecdhSecret = _ecdh.DeriveRawSecretAgreement(serverEcdh.PublicKey);
        byte[] mlkemSecret = _mlkem.Decapsulate(mlkemCt);

        byte[] transcript = GridCrypto.BuildHandshakeTranscript(
            nodeId, _clientNonce, serverNonce, _clientEcdhPubDer, serverEcdhPubDer, mlkemCt);

        byte[] c2nKey = GridCrypto.DeriveHybridKey(
            ecdhSecret, mlkemSecret, transcript, "kite-grid-v2-c2n-p384-mlkem1024"u8, [], "kite-grid-v2-c2n-p384-mlkem1024"u8);
        byte[] n2cKey = GridCrypto.DeriveHybridKey(
            ecdhSecret, mlkemSecret, transcript, "kite-grid-v2-n2c-p384-mlkem1024"u8, [], "kite-grid-v2-n2c-p384-mlkem1024"u8);

        CryptographicOperations.ZeroMemory(ecdhSecret);
        CryptographicOperations.ZeroMemory(mlkemSecret);

        // Client sends with n2cKey and receives with c2nKey
        return new GridHybridSession(nodeId, isServer: false, sendKey: n2cKey, recvKey: c2nKey);
    }

    public void Dispose()
    {
        _ecdh.Dispose();
        _mlkem.Dispose();
        CryptographicOperations.ZeroMemory(_clientNonce);
    }
}

/// <summary>
/// Directional <b>AES-256-GCM</b> authenticated session derived from an <b>ECDH P-384 + ML-KEM-1024</b> hybrid handshake
/// with monotonic 96-bit nonces and replay protection.
/// </summary>
public sealed class GridHybridSession : IDisposable
{
    private readonly string _nodeId;
    private readonly bool _isServer;
    private readonly byte[] _sendKey;
    private readonly byte[] _recvKey;
    private readonly object _sendSync = new();
    private readonly object _recvSync = new();
    private long _sendSeq;
    private long _lastRecvSeq;
    private bool _disposed;

    internal GridHybridSession(string nodeId, bool isServer, byte[] sendKey, byte[] recvKey)
    {
        _nodeId = nodeId;
        _isServer = isServer;
        _sendKey = sendKey;
        _recvKey = recvKey;
    }

    public string CryptoSuite => GridCrypto.KemAlgorithmSuite;

    public GridWireMessage SealMessage(GridWireMessage innerMessage)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        byte[] plaintext = JsonSerializer.SerializeToUtf8Bytes(innerMessage, GridJsonContext.Default.GridWireMessage);
        byte[] ciphertext = new byte[plaintext.Length];
        byte[] tag = new byte[16];
        byte[] nonce = new byte[12];
        long seq;

        lock (_sendSync)
        {
            seq = ++_sendSeq;
            BuildNonce(nonce, _isServer ? (byte)0x01 : (byte)0x02, seq);
            byte[] aad = BuildAad(_nodeId, seq);
            using var gcm = new AesGcm(_sendKey, 16);
            gcm.Encrypt(nonce, plaintext, ciphertext, tag, aad);
        }

        return new GridWireMessage
        {
            Type = "sealed",
            SealedSeq = seq,
            SealedNonceBase64 = Convert.ToBase64String(nonce),
            SealedCiphertextBase64 = Convert.ToBase64String(ciphertext),
            SealedTagBase64 = Convert.ToBase64String(tag)
        };
    }

    public GridWireMessage UnsealMessage(GridWireMessage sealedEnvelope)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!string.Equals(sealedEnvelope.Type, "sealed", StringComparison.Ordinal) ||
            string.IsNullOrEmpty(sealedEnvelope.SealedNonceBase64) ||
            string.IsNullOrEmpty(sealedEnvelope.SealedCiphertextBase64) ||
            string.IsNullOrEmpty(sealedEnvelope.SealedTagBase64))
        {
            throw new CryptographicException("Expected post-quantum sealed Grid wire frame.");
        }

        byte[] nonce = Convert.FromBase64String(sealedEnvelope.SealedNonceBase64);
        byte[] ciphertext = Convert.FromBase64String(sealedEnvelope.SealedCiphertextBase64);
        byte[] tag = Convert.FromBase64String(sealedEnvelope.SealedTagBase64);
        if (nonce.Length != 12 || tag.Length != 16)
        {
            throw new CryptographicException("Invalid AES-256-GCM nonce or authentication tag size.");
        }

        byte[] plaintext = new byte[ciphertext.Length];
        lock (_recvSync)
        {
            long seq = sealedEnvelope.SealedSeq;
            if (seq <= _lastRecvSeq)
            {
                throw new CryptographicException($"Replay or out-of-order sealed frame detected (seq {seq} <= {_lastRecvSeq}).");
            }

            Span<byte> expectedNonce = stackalloc byte[12];
            BuildNonce(expectedNonce, _isServer ? (byte)0x02 : (byte)0x01, seq);
            if (!CryptographicOperations.FixedTimeEquals(nonce, expectedNonce))
            {
                throw new CryptographicException("Sealed frame nonce does not match directional sequence counter.");
            }

            byte[] aad = BuildAad(_nodeId, seq);
            using var gcm = new AesGcm(_recvKey, 16);
            gcm.Decrypt(nonce, ciphertext, tag, plaintext, aad);
            _lastRecvSeq = seq;
        }

        return JsonSerializer.Deserialize(plaintext, GridJsonContext.Default.GridWireMessage)
            ?? throw new CryptographicException("Failed to deserialize decrypted Grid wire frame.");
    }

    private static void BuildNonce(Span<byte> dest12, byte directionByte, long seq)
    {
        dest12.Clear();
        dest12[0] = directionByte;
        BinaryPrimitives.WriteInt64BigEndian(dest12.Slice(1, 8), seq);
    }

    private static byte[] BuildAad(string nodeId, long seq) =>
        Encoding.UTF8.GetBytes($"kite-grid-frame-v2|{nodeId}|{seq}");

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CryptographicOperations.ZeroMemory(_sendKey);
        CryptographicOperations.ZeroMemory(_recvKey);
    }
}
