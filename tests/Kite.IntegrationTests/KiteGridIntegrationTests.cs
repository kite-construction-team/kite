using Kite.Cli;
using Kite.Core.Models;
using Kite.Core.Serialization;
using Kite.Core.Storage;
using Kite.Grid;
using Kite.Server.Hosting;
using Xunit;

namespace Kite.IntegrationTests;

public sealed class KiteGridIntegrationTests
{
    [Fact]
    public async Task KiteGrid_CoordinatorAndContributorNode_ExecuteSignedWasmHttpWorkerEndToEnd()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"kite-grid-e2e-{Guid.NewGuid():N}");
        string nodeHome = Path.Combine(tempRoot, "node-home");
        string coordStorage = Path.Combine(tempRoot, "coord-modules");
        string keysDir = Path.Combine(tempRoot, "keys");
        Directory.CreateDirectory(tempRoot);

        try
        {
            // 1. Generate hybrid ECDSA P-384 + ML-DSA-87 signing keypair (and verify --kem P-384 + ML-KEM-1024 keygen)
            using var keyOut = new StringWriter();
            using var keyErr = new StringWriter();
            int keyExit = await KiteCliRunner.ExecuteAsync(["grid", "keygen", "--out", keysDir], keyOut, keyErr);
            Assert.Equal(0, keyExit);
            Assert.Contains(GridCrypto.SigningAlgorithmSuite, keyOut.ToString());
            string privKeyPath = Path.Combine(keysDir, "kite-grid-signing.key.pem");
            string pubKeyPath = Path.Combine(keysDir, "kite-grid-signing.pub");
            Assert.True(File.Exists(privKeyPath));
            Assert.True(File.Exists(pubKeyPath));
            string pubKeyB64 = (await File.ReadAllTextAsync(pubKeyPath)).Trim();

            using var kemOut = new StringWriter();
            using var kemErr = new StringWriter();
            int kemExit = await KiteCliRunner.ExecuteAsync(["grid", "keygen", "--kem", "--out", keysDir], kemOut, kemErr);
            Assert.Equal(0, kemExit);
            Assert.Contains(GridCrypto.KemAlgorithmSuite, kemOut.ToString());
            Assert.True(File.Exists(Path.Combine(keysDir, "kite-grid-kem.key.pem")));
            Assert.True(File.Exists(Path.Combine(keysDir, "kite-grid-kem.pub")));

            // 2. Start a self-hosted KiteGridCoordinator on an ephemeral loopback port
            const string joinToken = "grid-secret-token-42";
            await using var coordinator = new KiteGridCoordinator(new KiteGridCoordinatorOptions(
                Port: 0,
                ListenHost: "127.0.0.1",
                JoinToken: joinToken,
                StorageDirectory: coordStorage));
            await coordinator.StartAsync();
            Assert.True(coordinator.ListeningPort > 0);

            // 3. Opt in a Kite node via `kite grid enable` (verifies server.json persistence + trust key)
            using var enableOut = new StringWriter();
            using var enableErr = new StringWriter();
            int enableExit = await KiteCliRunner.ExecuteAsync(
                [
                    "grid", "enable",
                    "--home", nodeHome,
                    "--coordinator", coordinator.WebSocketUrl,
                    "--token", joinToken,
                    "--region", "eu-central",
                    "--node-id", "contributor-eu-1",
                    "--trust-key", pubKeyB64
                ],
                enableOut,
                enableErr);
            Assert.Equal(0, enableExit);
            Assert.Contains("Kite Grid Contributor Enabled", enableOut.ToString());

            // 4. Start KiteServerEngine — its opt-in KiteGridNodeAgent connects outbound via WebSocket
            var nodeLayout = new KiteHomeLayout(nodeHome);
            await using var engine = new KiteServerEngine(nodeLayout, enableKestrelListeners: false, meshModeOverride: MeshMode.Disabled);
            await engine.StartAsync(seedDefaultsIfEmpty: false);

            for (int i = 0; i < 60 && (engine.GridAgent is null || !engine.GridAgent.IsConnected); i++)
            {
                await Task.Delay(50);
            }
            Assert.NotNull(engine.GridAgent);
            Assert.True(engine.GridAgent!.IsConnected, "Contributor node did not connect to Grid Coordinator.");

            // 5. Verify `kite grid nodes` sees our live connected contributor node
            using var nodesOut = new StringWriter();
            using var nodesErr = new StringWriter();
            int nodesExit = await KiteCliRunner.ExecuteAsync(
                ["grid", "nodes", "--coordinator", coordinator.ListeningUrl, "--token", joinToken],
                nodesOut,
                nodesErr);
            Assert.Equal(0, nodesExit);
            Assert.Contains("contributor-eu-1", nodesOut.ToString());
            Assert.Contains("eu-central", nodesOut.ToString());

            // 6. Build and deploy a signed Wasm HTTP edge worker via `kite grid deploy`
            string helloWasmPath = Path.Combine(tempRoot, "hello.wasm");
            await File.WriteAllBytesAsync(helloWasmPath, GridWasmTemplates.BuildStaticHttpWorker("Hello from Distributed Kite Grid!"));

            using var deployOut = new StringWriter();
            using var deployErr = new StringWriter();
            int deployExit = await KiteCliRunner.ExecuteAsync(
                [
                    "grid", "deploy", helloWasmPath,
                    "--name", "hello",
                    "--coordinator", coordinator.ListeningUrl,
                    "--token", joinToken,
                    "--sign-key", privKeyPath
                ],
                deployOut,
                deployErr);
            Assert.Equal(0, deployExit);
            Assert.Contains($"Signed ({GridCrypto.SigningAlgorithmSuite})", deployOut.ToString());

            // 7. Invoke the distributed worker using the typed KiteGridClient + GridRequest builder!
            using var gridClient = new KiteGridClient(coordinator.ListeningUrl, joinToken);
            GridInvokeResult invokeRes = await gridClient.InvokeAsync(
                "hello",
                GridRequest.Get("/world").Query("from", "kite"),
                preferredRegion: "eu-central");
            Assert.True(invokeRes.IsSuccessStatusCode);
            Assert.Equal(200, invokeRes.StatusCode);
            Assert.Equal("Hello from Distributed Kite Grid!", invokeRes.BodyText);
            Assert.Equal("contributor-eu-1", invokeRes.NodeId);
            Assert.Equal("eu-central", invokeRes.Region);
            Assert.Equal(GridCrypto.KemAlgorithmSuite, invokeRes.CryptoSuite);
            Assert.NotNull(invokeRes.FuelConsumed);

            // Also verify programmatic deploy + echo invocation via KiteGridClient
            string privKeyPem = await File.ReadAllTextAsync(privKeyPath);
            GridModuleInfo echoInfo = await gridClient.DeployModuleAsync("echo", GridWasmTemplates.BuildEchoHttpWorker(), privKeyPem);
            Assert.Equal("echo", echoInfo.Slug);
            GridInvokeResult echoRes = await gridClient.InvokeAsync(
                "echo",
                GridRequest.Post("/items").Query("id", "7").JsonBody("""{"msg":"hi"}"""));
            Assert.Equal(200, echoRes.StatusCode);
            Assert.Contains("\"method\":\"POST\"", echoRes.BodyText);
            Assert.Contains("\"path\":\"/items\"", echoRes.BodyText);

            IReadOnlyList<GridNodeInfo> liveNodes = await gridClient.GetNodesAsync();
            Assert.Contains(liveNodes, n => n.NodeId == "contributor-eu-1");

            // Coordinator built-in dashboard page on `/` also renders live node & module stats
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            string dashboardHtml = await http.GetStringAsync($"{coordinator.ListeningUrl}/");
            Assert.Contains("Kite Grid Coordinator", dashboardHtml);
            Assert.Contains("/hello", dashboardHtml);

            // 8. Verify `kite grid test` locally against an echo Wasm worker
            string echoWasmPath = Path.Combine(tempRoot, "echo.wasm");
            await File.WriteAllBytesAsync(echoWasmPath, GridWasmTemplates.BuildEchoHttpWorker());
            using var testOut = new StringWriter();
            using var testErr = new StringWriter();
            int testExit = await KiteCliRunner.ExecuteAsync(
                ["grid", "test", echoWasmPath, "POST", "/items?id=7", "--body", "ping"],
                testOut,
                testErr);
            Assert.Equal(0, testExit);
            Assert.Contains("/items", testOut.ToString());

            // 9. Verify `kite grid status` and `kite grid disable`
            using var statusOut = new StringWriter();
            using var statusErr = new StringWriter();
            int statusExit = await KiteCliRunner.ExecuteAsync(["grid", "status", "--home", nodeHome], statusOut, statusErr);
            Assert.Equal(0, statusExit);
            Assert.Contains("Kite Grid Node Status", statusOut.ToString());

            using var disableOut = new StringWriter();
            using var disableErr = new StringWriter();
            int disableExit = await KiteCliRunner.ExecuteAsync(["grid", "disable", "--home", nodeHome], disableOut, disableErr);
            Assert.Equal(0, disableExit);

            (ServerConfig? updatedSrv, _) = await AtomicJsonStore.ReadWithHashAsync(nodeLayout.ServerConfigPath, KiteJsonContext.Default.ServerConfig);
            Assert.NotNull(updatedSrv);
            Assert.False(updatedSrv!.Grid.Enabled);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { }
            }
        }
    }
}
