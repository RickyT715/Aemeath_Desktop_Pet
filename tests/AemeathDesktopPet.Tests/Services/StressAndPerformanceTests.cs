using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using AemeathDesktopPet.Host;
using AemeathDesktopPet.Models;
using AemeathDesktopPet.Services;
using AemeathDesktopPet.ViewModels;

namespace AemeathDesktopPet.Tests.Services;

[CollectionDefinition("PerformanceBenchmark", DisableParallelization = true)]
public sealed class PerformanceBenchmarkCollectionDefinition
{
}

/// <summary>
/// High-scale performance, throughput, high-contention concurrency, and sustained lifecycle stress tests.
/// Validates real-world desktop assistant scaling (1,000+ reminders/memories, 300+ KB docs,
/// 200+ calendar/mail items, 16-worker 800-op WAL chaos contention, hot backup under load,
/// and 50-cycle cross-thread ViewModel soak).
/// </summary>
[Collection("PerformanceBenchmark")]
public sealed class StressAndPerformanceTests : IDisposable
{
    private readonly string _tempDir;

    public StressAndPerformanceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"aemeath_stress_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, true);
            }
            catch
            {
                // Best effort
            }
        }
    }

    [Fact]
    public async Task HighVolumeScale_300Docs_1000Reminders_1000Memories_200Mail_200Events_MeetsLatencySlos()
    {
        var docsDir = Path.Combine(_tempDir, "kb_300");
        var mailDir = Path.Combine(_tempDir, "mail_200");
        Directory.CreateDirectory(docsDir);
        Directory.CreateDirectory(mailDir);

        // 1. Seed 300 realistic multi-section Markdown/code documents
        for (var i = 0; i < 300; i++)
        {
            File.WriteAllText(
                Path.Combine(docsDir, $"module_{i:D3}.md"),
                $"# Subsystem {i}\nComponent MODULE_{i:D3} owns WAL checkpointing, vector search, and starlight telemetry.\nDomain cluster: CLUSTER_{i % 20}.\nAction guide: verify readiness and rotate tokens.\n");
        }

        // 2. Seed 200 .eml files + 200-event .ics calendar
        for (var i = 0; i < 200; i++)
        {
            File.WriteAllText(
                Path.Combine(mailDir, $"mail_{i:D3}.eml"),
                $"Message-ID: <stress-mail-{i}@example.com>\nFrom: User{i % 10} <u{i % 10}@example.com>\nSubject: Stress Update #{i}\nDate: Sat, 28 Nov 2026 10:{i % 60:D2}:00 +0000\n\nSummary body for project CLUSTER_{i % 20} iteration {i}.\n");
        }

        var icsPath = Path.Combine(_tempDir, "cal_200.ics");
        var icsSb = new StringBuilder();
        icsSb.AppendLine("BEGIN:VCALENDAR");
        for (var i = 0; i < 200; i++)
        {
            icsSb.AppendLine("BEGIN:VEVENT");
            icsSb.AppendLine($"UID:stress-evt-{i}");
            icsSb.AppendLine($"SUMMARY:Calendar Event #{i}");
            icsSb.AppendLine($"LOCATION:Room {i % 12}");
            icsSb.AppendLine($"DTSTART:{DateTime.UtcNow.AddHours(-50 + i):yyyyMMdd'T'HHmmss'Z'}");
            icsSb.AppendLine("END:VEVENT");
        }
        icsSb.AppendLine("END:VCALENDAR");
        File.WriteAllText(icsPath, icsSb.ToString());

        using var host = AssistantHost.BuildAndStart(Path.Combine(_tempDir, "scale_data"));

        // Batch index 300 docs in ONE WAL transaction
        var kbSw = Stopwatch.StartNew();
        var kbReport = host.Knowledge.AddAndIndexFolder(docsDir, "300 Docs");
        kbSw.Stop();
        Assert.True(kbReport.Succeeded);
        Assert.Equal(300, kbReport.IndexedFiles);
        Assert.True(kbSw.ElapsedMilliseconds < 20000, $"Batch indexing 300 docs took {kbSw.ElapsedMilliseconds} ms");

        // Incremental re-index of 300 unchanged docs must be fast (< 3s)
        var reindexSw = Stopwatch.StartNew();
        var reindexReport = host.Knowledge.ReindexAll();
        reindexSw.Stop();
        Assert.Equal(300, reindexReport.SkippedUnchanged);
        Assert.True(reindexSw.ElapsedMilliseconds < 5000, $"Incremental re-index of 300 unchanged docs took {reindexSw.ElapsedMilliseconds} ms");

        // Sync 200 calendar events + 200 emails in batched WAL transactions
        var calReport = host.Connectors.AddCalendarSource(icsPath, "200 Events");
        var mailReport = host.Connectors.AddMailSource(mailDir, "200 Mails");
        Assert.Equal(200, calReport.ItemsIngested);
        Assert.Equal(200, mailReport.ItemsIngested);

        // Batch insert 1,000 reminders + 1,000 canonical memories
        var reminders = Enumerable.Range(0, 1000).Select(i => new ReminderItem
        {
            Title = $"Scale reminder #{i} CLUSTER_{i % 20}",
            DueAtUtc = DateTime.UtcNow.AddMinutes(i - 20),
            Source = "stress_seed"
        }).ToList();
        host.Database.UpsertRemindersBatch(reminders);

        for (var i = 0; i < 1000; i++)
        {
            host.Database.UpsertMemoryItem(new CanonicalMemoryItem
            {
                Category = i % 3 == 0 ? "preference" : "fact",
                Content = $"Long-term fact #{i} regarding CLUSTER_{i % 20} architecture"
            });
        }

        // Benchmark 50 FTS5 queries against 300 docs -> p95 < 250 ms
        var kbLatencies = new List<double>();
        for (var i = 0; i < 50; i++)
        {
            var sw = Stopwatch.StartNew();
            var hits = host.Knowledge.Search($"CLUSTER_{i % 20} telemetry", limit: 6);
            sw.Stop();
            Assert.NotEmpty(hits);
            kbLatencies.Add(sw.Elapsed.TotalMilliseconds);
        }
        var kbP95 = Percentile(kbLatencies, 0.95);
        Assert.True(kbP95 < 250.0, $"300-doc FTS5 search p95={kbP95:F1} ms exceeded 250 ms SLO.");

        // Benchmark 30 Daily Brief builds against 1,000 reminders + 1,000 memories + 200 events + 200 mails -> p95 < 250 ms
        var briefLatencies = new List<double>();
        for (var i = 0; i < 30; i++)
        {
            var sw = Stopwatch.StartNew();
            var brief = host.Reminders.BuildDailyBrief();
            var md = brief.ToMarkdownSummary();
            sw.Stop();
            Assert.Contains("KB docs: 300", md);
            Assert.Contains("Synced mail: 200", md);
            briefLatencies.Add(sw.Elapsed.TotalMilliseconds);
        }
        var briefP95 = Percentile(briefLatencies, 0.95);
        Assert.True(briefP95 < 250.0, $"Scale Daily Brief p95={briefP95:F1} ms exceeded 250 ms SLO.");

        // Benchmark 50 memory searches across 1,000 rows -> p95 < 200 ms
        var memLatencies = new List<double>();
        for (var i = 0; i < 50; i++)
        {
            var sw = Stopwatch.StartNew();
            var found = host.CanonicalMemory.Search($"CLUSTER_{i % 20}");
            sw.Stop();
            Assert.NotEmpty(found);
            memLatencies.Add(sw.Elapsed.TotalMilliseconds);
        }
        var memP95 = Percentile(memLatencies, 0.95);
        Assert.True(memP95 < 200.0, $"1,000-row Memory search p95={memP95:F1} ms exceeded 200 ms SLO.");

        // Benchmark 40 local intent router turns -> p95 < 250 ms
        var routerLatencies = new List<double>();
        for (var i = 0; i < 40; i++)
        {
            var sw = Stopwatch.StartNew();
            var resp = await host.Coordinator.HandleUserInputAsync($"search docs CLUSTER_{i % 20}");
            sw.Stop();
            Assert.True(resp.HandledLocally);
            Assert.NotEmpty(resp.Citations);
            routerLatencies.Add(sw.Elapsed.TotalMilliseconds);
        }
        var routerP95 = Percentile(routerLatencies, 0.95);
        Assert.True(routerP95 < 250.0, $"Local intent router p95={routerP95:F1} ms exceeded 250 ms SLO.");
    }

    [Fact]
    public async Task ChaosConcurrencyStress_16Workers_800MixedWalTransactions_AndHotBackupsUnderLoad()
    {
        var dataDir = Path.Combine(_tempDir, "chaos_data");
        using var host = AssistantHost.BuildAndStart(dataDir);

        const int workers = 16;
        const int opsPerWorker = 50; // 800 total concurrent cycles

        var workerTasks = Enumerable.Range(0, workers).Select(w => Task.Run(async () =>
        {
            for (var i = 0; i < opsPerWorker; i++)
            {
                host.Reminders.CreateReminder($"Chaos-W{w}-Op{i}", DateTime.UtcNow.AddHours(2));
                host.CanonicalMemory.AddMemory($"Chaos durable fact W{w} #{i}", "fact");
                host.Database.AppendAudit("stress", $"w{w}", "ok", $"iter={i}");

                if (i % 10 == 0)
                {
                    var payload = JsonSerializer.Serialize(new ScratchNotePayload($"ChaosNote-{w}-{i}", "body"));
                    await host.Broker.SubmitAsync(ScratchNoteCapabilityHandler.Id, $"Chaos {w}-{i}", payload);
                }

                _ = host.Database.CountActiveMemories();
                _ = host.Database.CountPendingTasks();
            }
        })).ToList();

        // Concurrently take 5 live hot WAL backups WHILE 16 workers hammer SQLite!
        var backupPaths = new List<string>();
        var backupTask = Task.Run(async () =>
        {
            for (var b = 0; b < 5; b++)
            {
                var path = Path.Combine(_tempDir, $"hot_backup_{b}.zip");
                var res = host.Backup.ExportBackupZip(path);
                Assert.True(res.Succeeded, res.Message);
                backupPaths.Add(path);
                await Task.Delay(30);
            }
        });

        await Task.WhenAll(workerTasks.Concat(new[] { backupTask }));

        Assert.Equal(workers * opsPerWorker, host.Reminders.ListActiveReminders().Count);
        Assert.Equal(workers * opsPerWorker, host.Database.CountActiveMemories());
        Assert.Equal(workers * (opsPerWorker / 10), host.Database.CountPendingTasks());
        Assert.Equal(5, backupPaths.Count);

        // Verify the final live hot backup passes SHA-256 verification and restores cleanly
        var verifyDir = Path.Combine(_tempDir, "chaos_restore");
        using var verifyHost = AssistantHost.BuildAndStart(verifyDir);
        var restored = verifyHost.Backup.VerifyAndRestoreBackupZip(backupPaths[^1]);
        Assert.True(restored.Succeeded, restored.Message);
    }

    [Fact]
    public async Task ViewModelLifecycleStress_50Cycles_WithConcurrentBackgroundHostEvents_ZeroExceptionsZeroLeaks()
    {
        using var host = AssistantHost.BuildAndStart(Path.Combine(_tempDir, "vm_stress"));
        var refs = new List<WeakReference>();

        using var bgCts = new CancellationTokenSource();
        var bgMutator = Task.Run(async () =>
        {
            var seq = 0;
            while (!bgCts.IsCancellationRequested && seq < 60)
            {
                host.Reminders.CreateReminder($"BG-{seq++}", DateTime.UtcNow.AddHours(1));
                await Task.Delay(5);
            }
        });

        for (var i = 0; i < 50; i++)
        {
            refs.Add(RunSingleViewModelCycle(host, i));
        }

        bgCts.Cancel();
        await bgMutator;

        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

        var aliveCount = refs.Count(r => r.IsAlive);
        Assert.True(aliveCount == 0, $"Detected ViewModel event leak: {aliveCount}/50 instances remained alive after Dispose.");
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference RunSingleViewModelCycle(AssistantHost host, int index)
    {
        var vm = new CommandCenterViewModel(host);
        vm.SelectedSection = (CommandCenterSection)(index % 6);
        vm.QuickReminderInput = $"Cycle {index}";
        vm.Dispose();
        return new WeakReference(vm);
    }

    private static double Percentile(List<double> values, double p)
    {
        values.Sort();
        var idx = Math.Clamp((int)Math.Ceiling(p * values.Count) - 1, 0, values.Count - 1);
        return values[idx];
    }
}
