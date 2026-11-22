using System.Text;
using Kite.Core.Logging;
using Kite.Core.Models;
using Xunit;

namespace Kite.UnitTests;

public sealed class LogStoreUnitTests
{
    [Fact]
    public async Task KiteLogStoreEngine_CompressesSegments_PrunesViaBloomIndex_AndSupportsHotAndSealedQueries()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"kite-logunit-{Guid.NewGuid():N}");
        try
        {
            var cfg = new LogStoreConfig
            {
                Enabled = true,
                BlockMaxBytes = 2048,
                SegmentMaxMegabytes = 1,
                MaxDiskMegabytes = 50,
                RetentionHours = 24
            };

            await using var engine = new KiteLogStoreEngine(tempDir, cfg)
            {
                SegmentMaxBytesOverride = 4096 // force multiple sealed segments despite high ZLib compression
            };
            await engine.StartAsync();

            long baseTicks = DateTimeOffset.UtcNow.AddMinutes(-10).UtcTicks;

            // Ingest 1200 logs across 2 apps + 2 rare error needles
            for (int i = 0; i < 1200; i++)
            {
                string app = (i % 2 == 0) ? "orders-api" : "billing-api";
                string worker = $"w{(i % 3) + 1}";
                bool isNeedle = i == 42 || i == 987;
                KiteLogLevel level = isNeedle ? KiteLogLevel.Error : KiteLogLevel.Info;
                string msg = isNeedle
                    ? $"CriticalPaymentGatewayTimeout991 on attempt {i} during checkout settlement"
                    : $"Processed health heartbeat iteration={i} region=eu-central reqToken={Guid.NewGuid():N}";
                var attrs = isNeedle
                    ? new Dictionary<string, string> { ["status"] = "503", ["gateway"] = "stripe" }
                    : new Dictionary<string, string> { ["status"] = "200" };

                bool accepted = engine.TryIngest(new LogIngestItem(
                    baseTicks + i * TimeSpan.TicksPerMillisecond,
                    level,
                    isNeedle ? KiteLogStreamKind.Stderr : KiteLogStreamKind.Stdout,
                    app,
                    "default-pool",
                    worker,
                    1234,
                    isNeedle ? $"trace-needle-{i}" : $"trace-{i}",
                    "span-01",
                    msg,
                    attrs));
                Assert.True(accepted);
            }

            // Immediately ingest one brand-new hot record AFTER a flush so hot + sealed work seamlessly
            await engine.FlushAsync();

            engine.TryIngest(new LogIngestItem(
                baseTicks + 2000 * TimeSpan.TicksPerMillisecond,
                KiteLogLevel.Warning,
                KiteLogStreamKind.App,
                "orders-api",
                "default-pool",
                "w1",
                1234,
                "trace-hot-999",
                null,
                "HotUnflushedQueueWatermarkWarning999"));

            LogStoreStats stats = engine.GetStats();
            Assert.Equal(1201, stats.TotalRecords);
            Assert.True(stats.SegmentCount >= 2, $"Expected multiple segments rolled, got {stats.SegmentCount}");
            Assert.True(stats.CompressionRatio > 1.2, $"Expected >1.2x ZLib compression ratio, got {stats.CompressionRatio}");

            // Query rare error trigram across all segments
            LogQueryResponse needleResp = await engine.QueryAsync(new LogQueryRequest
            {
                Query = "CriticalPaymentGatewayTimeout991",
                MinLevel = KiteLogLevel.Error,
                Limit = 50
            });
            Assert.Equal(2, needleResp.Records.Count);
            Assert.True(needleResp.SkippedBlocks > 0, $"Expected Bloom/level pruning to skip non-matching blocks (scanned={needleResp.ScannedBlocks}, skipped={needleResp.SkippedBlocks}).");

            // Query by key=value attribute
            LogQueryResponse kvResp = await engine.QueryAsync(new LogQueryRequest
            {
                Query = "gateway=stripe",
                Limit = 50
            });
            Assert.Equal(2, kvResp.Records.Count);

            // Query hot unflushed record immediately without flush
            LogQueryResponse hotResp = await engine.QueryAsync(new LogQueryRequest
            {
                Query = "HotUnflushedQueueWatermarkWarning999",
                Limit = 10
            });
            Assert.Single(hotResp.Records);
            Assert.Equal("orders-api", hotResp.Records[0].App);

            // Verify zero duplicates across hot + flushed + afterSeq pagination
            LogQueryResponse allAsc = await engine.QueryAsync(new LogQueryRequest
            {
                Descending = false,
                Limit = 2000
            });
            Assert.Equal(1201, allAsc.Records.Count);
            Assert.Equal(1201, allAsc.Records.Select(r => r.Seq).Distinct().Count());
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task KiteLogStoreEngine_RecoversMissingIndexAndTruncatesTornTail_AndEnforcesRetention()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"kite-logrecover-{Guid.NewGuid():N}");
        try
        {
            var cfg = new LogStoreConfig
            {
                BlockMaxBytes = 4096,
                SegmentMaxMegabytes = 1,
                MaxDiskMegabytes = 10
            };

            await using (var writer = new KiteLogStoreEngine(tempDir, cfg)
            {
                SegmentMaxBytesOverride = 10 * 1024
            })
            {
                await writer.StartAsync();
                for (int i = 0; i < 200; i++)
                {
                    writer.TryIngest(new LogIngestItem(
                        DateTimeOffset.UtcNow.UtcTicks + i,
                        KiteLogLevel.Info,
                        KiteLogStreamKind.Stdout,
                        "recover-app",
                        "pool-a",
                        "w1",
                        99,
                        null,
                        null,
                        $"CrashRecoveryLine_{i:D4}_payload_repetition_text"));
                }
                await writer.SealActiveSegmentAsync();
            }

            // Simulate crash on latest segment: delete its .kidx and append torn garbage bytes to .klog
            string segDir = Path.Combine(tempDir, "segments");
            string lastKlog = Directory.EnumerateFiles(segDir, "seg-*.klog").OrderByDescending(f => f).First();
            string lastKidx = Path.ChangeExtension(lastKlog, ".kidx");
            File.Delete(lastKidx);
            await using (var fs = new FileStream(lastKlog, FileMode.Append, FileAccess.Write))
            {
                fs.Write(Encoding.UTF8.GetBytes("TORN_GARBAGE_BYTES_AFTER_SIGKILL"));
            }

            // Reopen engine -> must rebuild missing .kidx, salvage all valid blocks, and ignore torn tail
            await using (var recovered = new KiteLogStoreEngine(tempDir, cfg))
            {
                await recovered.StartAsync();
                Assert.True(File.Exists(lastKidx));

                LogQueryResponse all = await recovered.QueryAsync(new LogQueryRequest { Limit = 500 });
                Assert.Equal(200, all.Records.Count);

                // Ingesting new records must continue monotonically beyond Seq 200
                recovered.TryIngest(new LogIngestItem(
                    DateTimeOffset.UtcNow.UtcTicks,
                    KiteLogLevel.Warning,
                    KiteLogStreamKind.App,
                    "recover-app",
                    "pool-a",
                    "w1",
                    99,
                    null,
                    null,
                    "PostRecoveryRecord"));
                LogQueryResponse post = await recovered.QueryAsync(new LogQueryRequest { AfterSeq = 200, Limit = 10 });
                Assert.Single(post.Records);
                Assert.Equal(201, post.Records[0].Seq);
            }

            // Test retention compaction under tiny MaxDiskBytesOverride
            await using (var compacting = new KiteLogStoreEngine(tempDir, cfg)
            {
                SegmentMaxBytesOverride = 4096,
                MaxDiskBytesOverride = 8 * 1024
            })
            {
                await compacting.StartAsync();
                for (int i = 0; i < 300; i++)
                {
                    compacting.TryIngest(new LogIngestItem(
                        DateTimeOffset.UtcNow.UtcTicks + i,
                        KiteLogLevel.Info,
                        KiteLogStreamKind.Stdout,
                        "compact-app",
                        "pool-a",
                        "w1",
                        99,
                        null,
                        null,
                        $"RetentionBurst_{i:D4}_" + Guid.NewGuid().ToString("N")));
                }
                await compacting.SealActiveSegmentAsync();
                LogStoreStats postCompactStats = compacting.GetStats();
                Assert.True(postCompactStats.TotalRecords < 500, $"Expected oldest sealed segments to be evicted under 8KB budget, got {postCompactStats.TotalRecords} records across {postCompactStats.SegmentCount} segments.");
            }
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void LogLineParser_ParsesStructuredJsonPinoSerilogPlainTextAndOtlp()
    {
        long now = DateTimeOffset.UtcNow.UtcTicks;

        // 1. Pino numeric JSON line on stdout
        LogIngestItem pino = LogLineParser.ParseWorkerStdioLine(
            """{"level":50,"msg":"Database deadlock detected","traceId":"abc12345","tenant":"acme","retryCount":3}""",
            isStdErr: false,
            parseJsonLines: true,
            app: "node-api",
            pool: "node-pool",
            worker: "w1",
            pid: 555,
            nowUtcTicks: now);
        Assert.Equal(KiteLogLevel.Error, pino.Level);
        Assert.Equal("Database deadlock detected", pino.Message);
        Assert.Equal("abc12345", pino.TraceId);
        Assert.NotNull(pino.Attributes);
        Assert.Equal("acme", pino.Attributes!["tenant"]);
        Assert.Equal("3", pino.Attributes["retryCount"]);

        // 2. Plain text with inline traceId=
        LogIngestItem plain = LogLineParser.ParseWorkerStdioLine(
            "[WRN] Slow upstream response traceId=req-9981 latency=820ms",
            isStdErr: false,
            parseJsonLines: true,
            app: "py-api",
            pool: "py-pool",
            worker: "w2",
            pid: 777,
            nowUtcTicks: now);
        Assert.Equal(KiteLogLevel.Warning, plain.Level);
        Assert.Equal("req-9981", plain.TraceId);

        // 3. OTLP/HTTP JSON ExportLogsServiceRequest
        byte[] otlpJson = Encoding.UTF8.GetBytes("""
            {
              "resourceLogs": [{
                "resource": {
                  "attributes": [
                    { "key": "service.name", "value": { "stringValue": "checkout-svc" } },
                    { "key": "kite.pool", "value": { "stringValue": "checkout-pool" } }
                  ]
                },
                "scopeLogs": [{
                  "logRecords": [{
                    "timeUnixNano": "1735689600000000000",
                    "severityNumber": 17,
                    "severityText": "ERROR",
                    "body": { "stringValue": "Payment card declined" },
                    "traceId": "4bf92f3577b34da6a3ce929d0e0e4736",
                    "spanId": "00f067aa0ba902b7",
                    "attributes": [
                      { "key": "http.status_code", "value": { "intValue": "402" } }
                    ]
                  }]
                }]
              }]
            }
            """);

        List<LogIngestItem> otlpItems = LogLineParser.ParseOtlpLogsJson(otlpJson, "fallback", "default-pool", now);
        Assert.Single(otlpItems);
        Assert.Equal("checkout-svc", otlpItems[0].App);
        Assert.Equal("checkout-pool", otlpItems[0].Pool);
        Assert.Equal(KiteLogLevel.Error, otlpItems[0].Level);
        Assert.Equal("Payment card declined", otlpItems[0].Message);
        Assert.Equal("4bf92f3577b34da6a3ce929d0e0e4736", otlpItems[0].TraceId);
        Assert.Equal("402", otlpItems[0].Attributes!["http.status_code"]);
    }
}
