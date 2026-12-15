using System.Security.Cryptography;
using System.Text;
using Kite.Grid;
using Xunit;

namespace Kite.UnitTests;

public sealed class KiteGridUnitTests
{
    [Fact]
    public void GridWasmRuntime_ExecutesStaticAndEchoHttpWorkers_WithFuelAccounting()
    {
        using var runtime = new GridWasmRuntime();

        byte[] staticWasm = GridWasmTemplates.BuildStaticHttpWorker("Hello from Kite Grid Wasm!", status: 201, contentType: "text/plain");
        string staticSha = runtime.LoadAndCacheModule(staticWasm);
        Assert.True(runtime.HasCachedModule(staticSha));

        GridExecutionResult staticRes = runtime.ExecuteHttp(staticSha, new GridHttpRequest { Method = "GET", Path = "/hi" });
        Assert.True(staticRes.Succeeded, staticRes.Error);
        Assert.Equal("kite-direct-v1", staticRes.AbiUsed);
        Assert.Equal(201, staticRes.Response.Status);
        Assert.Equal("Hello from Kite Grid Wasm!", Encoding.UTF8.GetString(staticRes.Response.GetBodyBytes()));
        Assert.Equal("direct-v1", staticRes.Response.Headers["X-Kite-Wasm"]);
        Assert.True(staticRes.FuelConsumed > 0);

        byte[] echoWasm = GridWasmTemplates.BuildEchoHttpWorker();
        string echoSha = runtime.LoadAndCacheModule(echoWasm);

        GridExecutionResult echoRes = runtime.ExecuteHttp(echoSha, GridRequest
            .Post("/echo/test")
            .Query("k", "v")
            .Header("X-Caller", "kite-sdk")
            .JsonBody("""{"ping":true}"""));
        Assert.True(echoRes.Succeeded, echoRes.Error);
        string echoBody = Encoding.UTF8.GetString(echoRes.Response.GetBodyBytes());
        Assert.Contains("\"method\":\"POST\"", echoBody);
        Assert.Contains("\"path\":\"/echo/test\"", echoBody);
        Assert.Contains("\"query\":\"?k=v\"", echoBody);
    }

    [Fact]
    public void GridWasmRuntime_TerminatesInfiniteLoop_OnFuelLimit()
    {
        using var runtime = new GridWasmRuntime();
        byte[] spinWasm = GridWasmTemplates.BuildInfiniteLoopWorker();
        string sha = runtime.LoadAndCacheModule(spinWasm);

        GridExecutionResult res = runtime.ExecuteHttp(
            sha,
            new GridHttpRequest { Method = "GET", Path = "/spin" },
            new GridSandboxLimits(MaxMemoryMb: 4, MaxFuel: 50_000, MaxExecutionMs: 200));

        Assert.False(res.Succeeded);
        Assert.Equal(504, res.Response.Status);
        Assert.Contains("fuel", res.Error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GridWasmRuntime_BlocksMemoryBomb_ExceedingLinearMemoryCap()
    {
        using var runtime = new GridWasmRuntime();
        // Requests 512 Wasm pages (32 MiB) while sandbox caps memory at 4 MiB
        byte[] bombWasm = GridWasmTemplates.BuildMemoryBombWorker(pagesToGrow: 512);
        string sha = runtime.LoadAndCacheModule(bombWasm);

        GridExecutionResult res = runtime.ExecuteHttp(
            sha,
            new GridHttpRequest { Method = "GET", Path = "/bomb" },
            new GridSandboxLimits(MaxMemoryMb: 4, MaxFuel: 500_000, MaxExecutionMs: 200));

        Assert.False(res.Succeeded);
        Assert.NotNull(res.Error);
    }

    [Fact]
    public void GridCrypto_AndRuntime_EnforceHybridP384MlDsa87AndRejectP256OrTamperedWasm()
    {
        (string privPem, string pubB64) = GridCrypto.GenerateSigningKeyPair();
        Assert.Contains("KITE GRID ECDSA-P384 PRIVATE KEY", privPem);
        Assert.Contains("KITE GRID ML-DSA-87 PRIVATE KEY", privPem);

        byte[] wasm = GridWasmTemplates.BuildStaticHttpWorker("Verified Edge Worker");
        (string sigB64, string returnedPub) = GridCrypto.SignModule(wasm, privPem);
        Assert.Equal(pubB64, returnedPub);

        using var runtime = new GridWasmRuntime();
        string sha = runtime.LoadAndCacheModule(
            wasm,
            requireSignature: true,
            signatureBase64: sigB64,
            publicKeyBase64: pubB64,
            trustedPublicKeys: [pubB64]);
        Assert.Equal(GridCrypto.ComputeSha256Hex(wasm), sha);

        // Untrusted public key must be rejected
        (_, string otherPub) = GridCrypto.GenerateSigningKeyPair();
        Assert.Throws<UnauthorizedAccessException>(() =>
            runtime.LoadAndCacheModule(
                wasm,
                requireSignature: true,
                signatureBase64: sigB64,
                publicKeyBase64: pubB64,
                trustedPublicKeys: [otherPub]));

        // Tampered module bytes must be rejected
        byte[] tampered = (byte[])wasm.Clone();
        tampered[^1] ^= 0xFF;
        Assert.Throws<UnauthorizedAccessException>(() =>
            runtime.LoadAndCacheModule(
                tampered,
                requireSignature: true,
                signatureBase64: sigB64,
                publicKeyBase64: pubB64,
                trustedPublicKeys: [pubB64]));

        // Legacy weak ECDSA P-256 key/signature must be strictly rejected
        using var weakP256 = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string weakPub = Convert.ToBase64String(weakP256.ExportSubjectPublicKeyInfo());
        string weakSig = Convert.ToBase64String(weakP256.SignData(wasm, HashAlgorithmName.SHA256));
        Assert.False(GridCrypto.VerifyModuleSignature(wasm, weakSig, weakPub));
    }

    [Fact]
    public void GridCrypto_HybridP384MlKem1024_SessionAndEnvelope_EncryptAuthenticateAndPreventReplay()
    {
        // 1. Ephemeral ECDH P-384 + ML-KEM-1024 WebSocket session handshake
        using GridKemClientHandshake clientHandshake = GridCrypto.BeginClientHandshake();
        var hello = new GridWireMessage
        {
            Type = "hello",
            NodeId = "node-pqc-1",
            KemSuite = clientHandshake.Suite,
            KemEcdhPublicKeyBase64 = clientHandshake.EcdhPublicKeyBase64,
            KemMlKemPublicKeyBase64 = clientHandshake.MlKemPublicKeyBase64,
            KemNonceBase64 = clientHandshake.ClientNonceBase64
        };

        (GridWireMessage ack, GridHybridSession serverSession) = GridCrypto.AcceptServerHandshake("node-pqc-1", hello);
        using (serverSession)
        using (GridHybridSession clientSession = clientHandshake.Complete("node-pqc-1", ack))
        {
            Assert.Equal(GridCrypto.KemAlgorithmSuite, serverSession.CryptoSuite);
            Assert.Equal(GridCrypto.KemAlgorithmSuite, clientSession.CryptoSuite);

            // Server -> Client sealed job frame
            GridWireMessage sealedJob = serverSession.SealMessage(new GridWireMessage
            {
                Type = "job",
                JobId = "job-42",
                ModuleSlug = "hello",
                Request = new GridHttpRequest { Method = "POST", Path = "/secret" }
            });
            Assert.Equal("sealed", sealedJob.Type);
            Assert.Null(sealedJob.Request);

            GridWireMessage unsealedJob = clientSession.UnsealMessage(sealedJob);
            Assert.Equal("job", unsealedJob.Type);
            Assert.Equal("job-42", unsealedJob.JobId);
            Assert.Equal("/secret", unsealedJob.Request!.Path);

            // Replay of the same sealed frame must be rejected
            Assert.Throws<CryptographicException>(() => clientSession.UnsealMessage(sealedJob));

            // Client -> Server sealed result frame with tamper check
            GridWireMessage sealedRes = clientSession.SealMessage(new GridWireMessage
            {
                Type = "job_result",
                JobId = "job-42",
                Response = new GridHttpResponse { Status = 200, BodyText = "quantum-safe" }
            });
            byte[] badTag = Convert.FromBase64String(sealedRes.SealedTagBase64!);
            badTag[0] ^= 0xFF;
            var tamperedRes = new GridWireMessage
            {
                Type = sealedRes.Type,
                SealedSeq = sealedRes.SealedSeq,
                SealedNonceBase64 = sealedRes.SealedNonceBase64,
                SealedCiphertextBase64 = sealedRes.SealedCiphertextBase64,
                SealedTagBase64 = Convert.ToBase64String(badTag)
            };
            Assert.ThrowsAny<CryptographicException>(() => serverSession.UnsealMessage(tamperedRes));

            GridWireMessage unsealedRes = serverSession.UnsealMessage(sealedRes);
            Assert.Equal("quantum-safe", unsealedRes.Response!.BodyText);
        }

        // Weak P-256 ECDH handshake attempt must be rejected
        using var weakEcdh = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using var tempMlKem = MLKem.GenerateKey(MLKemAlgorithm.MLKem1024);
        Assert.Throws<CryptographicException>(() => GridCrypto.AcceptServerHandshake("weak-node", new GridWireMessage
        {
            Type = "hello",
            NodeId = "weak-node",
            KemSuite = GridCrypto.KemAlgorithmSuite,
            KemEcdhPublicKeyBase64 = Convert.ToBase64String(weakEcdh.ExportSubjectPublicKeyInfo()),
            KemMlKemPublicKeyBase64 = Convert.ToBase64String(tempMlKem.ExportEncapsulationKey()),
            KemNonceBase64 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
        }));

        // 2. One-shot sealed plugin payload envelope (ECDH P-384 + ML-KEM-1024 + AES-256-GCM)
        (string kemPrivPem, string kemPubB64) = GridCrypto.GenerateKemKeyPair();
        byte[] wasmPayload = GridWasmTemplates.BuildStaticHttpWorker("Confidential Wasm Plugin");
        byte[] aad = "plugin:confidential"u8.ToArray();

        byte[] sealedEnvelope = GridCrypto.SealHybridPayload(wasmPayload, kemPubB64, aad);
        byte[] opened = GridCrypto.OpenHybridPayload(sealedEnvelope, kemPrivPem, aad);
        Assert.Equal(wasmPayload, opened);

        // Wrong AAD or wrong recipient key must fail authentication
        Assert.ThrowsAny<CryptographicException>(() => GridCrypto.OpenHybridPayload(sealedEnvelope, kemPrivPem, "wrong:aad"u8));
        (string otherPrivPem, _) = GridCrypto.GenerateKemKeyPair();
        Assert.ThrowsAny<CryptographicException>(() => GridCrypto.OpenHybridPayload(sealedEnvelope, otherPrivPem, aad));
    }

    [Fact]
    public void GridWasmRuntime_OptInKvCapability_StaysDisabledByDefaultAndPersistsWhenEnabled()
    {
        using var runtime = new GridWasmRuntime();
        byte[] kvWasm = GridWasmTemplates.BuildKvEchoWorker();
        string sha = runtime.LoadAndCacheModule(kvWasm);

        // Default zero-capability sandbox must refuse to link kite_host::kv_*
        GridExecutionResult denied = runtime.ExecuteHttp(sha, GridRequest.Get("/first"));
        Assert.False(denied.Succeeded);
        Assert.NotNull(denied.Error);

        // Opt-in scoped ephemeral KV succeeds and persists across requests for this worker
        var policy = new Kite.Core.Models.GridCapabilityPolicy { AllowEphemeralKv = true };
        GridExecutionResult first = runtime.ExecuteHttp(sha, GridRequest.Get("/first"), capabilities: policy);
        Assert.True(first.Succeeded, first.Error);
        Assert.Contains("/first", Encoding.UTF8.GetString(first.Response.GetBodyBytes()));

        GridExecutionResult second = runtime.ExecuteHttp(sha, GridRequest.Get("/second"), capabilities: policy);
        Assert.True(second.Succeeded, second.Error);
        // Second call reads back the cached "/first" payload stored in scoped KV
        Assert.Contains("/first", Encoding.UTF8.GetString(second.Response.GetBodyBytes()));
    }

    [Fact]
    public void GridCrypto_NodeIdentityPinning_VerifiesPinnedNodeAndRejectsUntrusted()
    {
        (string nodePriv, string nodePub) = GridCrypto.GenerateSigningKeyPair();
        (_, string otherPub) = GridCrypto.GenerateSigningKeyPair();
        string nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

        (string sig, string returnedPub) = GridCrypto.SignNodeIdentity("eu-node-1", nonce, nodePriv);
        Assert.Equal(nodePub, returnedPub);
        Assert.True(GridCrypto.VerifyNodeIdentity("eu-node-1", nonce, sig, returnedPub, [nodePub]));
        Assert.False(GridCrypto.VerifyNodeIdentity("eu-node-2", nonce, sig, returnedPub, [nodePub]));
        Assert.False(GridCrypto.VerifyNodeIdentity("eu-node-1", nonce, sig, returnedPub, [otherPub]));
    }
}
