using Kite.Core.Logging;
using Kite.Core.Models;
using Kite.Core.Serialization;
using Kite.Core.Storage;
using Kite.Management.Web;
using Kite.Server.Hosting;
using Xunit;

namespace Kite.UnitTests;

public sealed class IdleMemoryLeakRegressionTests
{
    [Fact]
    public async Task KiteLogStoreEngine_IdleWriterLoop_SleepsWithoutAllocatingWhenEmpty()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"kite-logstore-idle-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            await using var engine = new KiteLogStoreEngine(tempDir, new LogStoreConfig { Enabled = true });
            await engine.StartAsync();

            // Ingest one startup record so the background writer task starts and drains it
            var startupItem = new LogIngestItem(
                DateTimeOffset.UtcNow.UtcTicks,
                KiteLogLevel.Info,
                KiteLogStreamKind.System,
                "sample-app",
                "default-pool",
                "w1",
                Environment.ProcessId,
                null,
                null,
                "Worker started");
            Assert.True(engine.TryIngest(in startupItem));
            await engine.FlushAsync();

            // Let writer settle back into WaitToReadAsync
            await Task.Delay(60);

            long wakeupsBefore = engine.WriterLoopIterations;
            await Task.Delay(400);
            long wakeupsDuringIdle = engine.WriterLoopIterations - wakeupsBefore;

            // Previously the 100ms PeriodicTimer woke up 10x/sec and allocated ~40 KB per tick even when empty.
            Assert.Equal(0, wakeupsDuringIdle);

            // Also verify explicit FlushAsync() when empty allocates zero drain buffers
            await engine.FlushAsync();
            long threadAllocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 20; i++)
            {
                await engine.FlushAsync();
            }
            long threadAllocDelta = GC.GetAllocatedBytesForCurrentThread() - threadAllocBefore;
            Assert.True(threadAllocDelta < 4096, $"Expected empty FlushAsync() x20 to allocate < 4 KB, got {threadAllocDelta:N0} bytes.");

            // Verify ingest still wakes the writer immediately after sleeping
            var secondItem = new LogIngestItem(
                DateTimeOffset.UtcNow.UtcTicks,
                KiteLogLevel.Warning,
                KiteLogStreamKind.System,
                "sample-app",
                "default-pool",
                "w1",
                Environment.ProcessId,
                null,
                null,
                "Post-idle log line");
            Assert.True(engine.TryIngest(in secondItem));
            await engine.FlushAsync();

            LogQueryResponse query = await engine.QueryAsync(new LogQueryRequest { Query = "Post-idle", Limit = 10 });
            Assert.Single(query.Records);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task FileSystemConfigMonitor_IdlePoll_ShortCircuitsAndStillDetectsEdits()
    {
        string tempHome = Path.Combine(Path.GetTempPath(), $"kite-cfg-idle-{Guid.NewGuid():N}");
        try
        {
            var layout = new KiteHomeLayout(tempHome);
            await using var monitor = new FileSystemConfigMonitor(layout);
            await monitor.InitializeAndStartAsync(seedDefaultsIfEmpty: true);

            // Warm up once
            Assert.False(await monitor.ReloadIfChangedAsync(forceNotify: false));

            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 25; i++)
            {
                bool changed = await monitor.ReloadIfChangedAsync(forceNotify: false);
                Assert.False(changed);
            }
            long allocPerPoll = (GC.GetAllocatedBytesForCurrentThread() - allocBefore) / 25;

            // Stat-only check should avoid opening/reading/hashing/deserializing JSON files (< 8 KB/poll)
            Assert.True(allocPerPoll < 8 * 1024, $"Expected idle config poll < 8 KB/poll, got {allocPerPoll:N0} bytes/poll.");

            // Mutate server.json and verify real edit is still picked up immediately
            ServerConfig updated = monitor.CurrentSnapshot.Server;
            updated.ServerName = "Kite-Updated-Node";
            await AtomicJsonStore.WriteAtomicAsync(layout.ServerConfigPath, updated, KiteJsonContext.Default.ServerConfig);

            bool detected = await monitor.ReloadIfChangedAsync(forceNotify: false);
            Assert.True(detected || string.Equals(monitor.CurrentSnapshot.Server.ServerName, "Kite-Updated-Node", StringComparison.Ordinal));
            Assert.Equal("Kite-Updated-Node", monitor.CurrentSnapshot.Server.ServerName);
        }
        finally
        {
            try { Directory.Delete(tempHome, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task KiteServerEngine_And_StudioTelemetry_IdleTicksHaveBoundedRetainedHeapAndThrottledRegistryWrites()
    {
        string tempHome = Path.Combine(Path.GetTempPath(), $"kite-idle-home-{Guid.NewGuid():N}");
        string tempReg = Path.Combine(Path.GetTempPath(), $"kite-idle-reg-{Guid.NewGuid():N}");
        try
        {
            var layout = new KiteHomeLayout(tempHome);
            await using var engine = new KiteServerEngine(
                layout,
                enableKestrelListeners: false,
                meshModeOverride: MeshMode.Auto,
                registryDirectoryOverride: tempReg);
            await engine.StartAsync(seedDefaultsIfEmpty: true);

            await using var studioHost = new KiteInMemoryHost(layout, tempReg);
            await studioHost.StartAsync(seedDefaults: false);

            string regFile = Path.Combine(tempReg, $"{engine.InstanceId}.json");
            Assert.True(File.Exists(regFile));
            DateTime regWriteAfterStart = File.GetLastWriteTimeUtc(regFile);

            // Warm up 3 idle publish + Studio /api/telemetry cycles
            for (int i = 0; i < 3; i++)
            {
                await engine.PublishStateSnapshotsAsync();
                using InMemoryUiResponse resp = await studioHost.SendAsync("/api/telemetry");
                Assert.Equal(200, resp.StatusCode);
            }

            long baselineHeap = ForceFullGcAndMeasureHeap();

            // Run 30 consecutive idle publish + Studio telemetry cycles
            for (int i = 0; i < 30; i++)
            {
                await engine.PublishStateSnapshotsAsync();
                using InMemoryUiResponse resp = await studioHost.SendAsync("/api/telemetry");
                Assert.Equal(200, resp.StatusCode);
            }

            // Mesh registration file should NOT have been rewritten during rapid unchanged ticks (< 10s throttle)
            DateTime regWriteAfterIdleTicks = File.GetLastWriteTimeUtc(regFile);
            Assert.Equal(regWriteAfterStart, regWriteAfterIdleTicks);

            long afterHeap = ForceFullGcAndMeasureHeap();
            long retainedGrowthBytes = afterHeap - baselineHeap;

            // Retained live heap after full compacting GC must stay tightly bounded (no memory leak)
            Assert.True(
                retainedGrowthBytes < 512 * 1024,
                $"Expected retained heap growth < 512 KB across 30 idle publish+telemetry ticks, got {retainedGrowthBytes:N0} bytes (before={baselineHeap:N0}, after={afterHeap:N0}).");
        }
        finally
        {
            try { Directory.Delete(tempHome, recursive: true); } catch { }
            try { Directory.Delete(tempReg, recursive: true); } catch { }
        }
    }

    private static long ForceFullGcAndMeasureHeap()
    {
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        return GC.GetTotalMemory(forceFullCollection: true);
    }
}
