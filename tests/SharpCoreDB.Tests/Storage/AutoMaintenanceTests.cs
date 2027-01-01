// <copyright file="AutoMaintenanceTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Storage;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using SharpCoreDB.Indexing;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services;
using SharpCoreDB.Storage;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

public sealed class AutoMaintenanceTests : IDisposable
{
    private readonly List<string> _paths = [];
    private readonly ServiceProvider _services;
    private readonly DatabaseFactory _factory;

    public AutoMaintenanceTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _services = services.BuildServiceProvider();
        _factory = _services.GetRequiredService<DatabaseFactory>();
    }

    public void Dispose()
    {
        TempDatabaseFiles.DeleteAll(_paths);
        _services.Dispose();
    }

    private string NewPath(string name)
    {
        var path = Path.Combine(Path.GetTempPath(), $"SCDB_AutoMaint_{name}_{Guid.NewGuid():N}.scdb");
        _paths.Add(path);
        return path;
    }

    private static StorageStatistics Stats(
        long total = 20L * 1024 * 1024,
        long free = 2L * 1024 * 1024,
        double fragmentation = 40) => new()
    {
        TotalSize = total,
        UsedSpace = total - free,
        FreeSpace = free,
        FragmentationPercent = fragmentation,
    };

    [Fact]
    public void AutoMaintenancePolicy_TinyOrLowWasteFiles_AreSkipped()
    {
        var options = new DatabaseOptions { AutoVacuum = true, AutoVacuumMode = VacuumMode.Full, FragmentationThreshold = 10 };

        var tiny = AutoMaintenancePolicy.Evaluate(Stats(total: 1024 * 1024, free: 512 * 1024), options, 100L * 1024 * 1024);
        var lowWaste = AutoMaintenancePolicy.Evaluate(Stats(total: 20L * 1024 * 1024, free: 512 * 1024), options, 100L * 1024 * 1024);
        var below = AutoMaintenancePolicy.Evaluate(Stats(fragmentation: 5), options, 100L * 1024 * 1024);

        Assert.False(tiny.ShouldRun);
        Assert.Equal("FileTooSmall", tiny.Reason);
        Assert.False(lowWaste.ShouldRun);
        Assert.Equal("WastedBytesTooLow", lowWaste.Reason);
        Assert.False(below.ShouldRun);
        Assert.Equal("BelowFragmentationThreshold", below.Reason);
    }

    [Fact]
    public void AutoMaintenancePolicy_LargeFileOrLowDisk_DowngradesOrRefusesFullVacuum()
    {
        var options = new DatabaseOptions { AutoVacuum = true, AutoVacuumMode = VacuumMode.Full, FragmentationThreshold = 10 };
        var huge = Stats(total: 20L * 1024 * 1024 * 1024, free: 2L * 1024 * 1024 * 1024, fragmentation: 40);

        var downgraded = AutoMaintenancePolicy.Evaluate(huge, options, 1L * 1024 * 1024 * 1024);
        var refused = AutoMaintenancePolicy.Evaluate(Stats(), options, 1L * 1024 * 1024);

        Assert.True(downgraded.ShouldRun);
        Assert.Equal(VacuumMode.Incremental, downgraded.Mode);
        Assert.Equal("LargeFileDowngradedToIncremental", downgraded.Reason);
        Assert.False(refused.ShouldRun);
        Assert.Equal("InsufficientDiskHeadroom", refused.Reason);
        Assert.Equal(40L * 1024 * 1024, refused.RequiredHeadroomBytes);
    }

    [Fact]
    public void Presets_AutoMaintenanceOptions_DefaultOff()
    {
        var presets = new[]
        {
            DatabaseOptions.CreateDirectoryDefault(),
            DatabaseOptions.CreateSingleFileDefault(),
            DatabaseOptions.CreatePerformanceOptimized(),
            DatabaseOptions.CreateEmbeddedOptimized(),
        };

        Assert.All(presets, options => Assert.False(options.AutoVacuum));
    }

    [Fact]
    public async Task ForceFlush_AutoVacuumOptions_ControlVacuumExecution()
    {
        var path = NewPath("fragmented");
        var options = new DatabaseOptions
        {
            StorageMode = StorageMode.SingleFile,
            PageSize = 4096,
            EnableEncryption = false,
            EnableMemoryMapping = false,
            CreateImmediately = true,
            AutoVacuum = false,
        };
        using var provider = SingleFileStorageProvider.Open(path, options);
        var payload = new byte[1024 * 1024];
        for (var i = 0; i < 20; i++)
        {
            payload[0] = (byte)i;
            await provider.WriteBlockAsync($"blk:{i}", payload);
        }

        await provider.FlushAsync();
        for (var i = 0; i < 20; i += 2)
        {
            await provider.DeleteBlockAsync($"blk:{i}");
        }

        // Default off: deletes flush normally and nothing runs.
        await provider.FlushAsync();
        var disabled = provider.GetStatistics();
        Assert.Null(disabled.LastMaintenance);
        Assert.True(disabled.TotalSize > AutoMaintenancePolicy.MinimumFileSizeBytes);
        var sizeBefore = disabled.TotalSize;

        // Below threshold: also skipped, with a diagnostic reason.
        options.AutoVacuum = true;
        options.AutoVacuumMode = VacuumMode.Full;
        options.FragmentationThreshold = 100;
        await provider.DeleteBlockAsync("blk:1");
        await provider.FlushAsync();
        var below = provider.GetStatistics();
        Assert.Null(below.LastMaintenance);
        Assert.Equal("BelowFragmentationThreshold", below.LastMaintenanceReason);
        Assert.Equal(sizeBefore, below.TotalSize);

        // Above threshold: automatic maintenance runs and reclaims space.
        options.FragmentationThreshold = 10;
        await provider.DeleteBlockAsync("blk:3");
        await provider.FlushAsync();
        var after = provider.GetStatistics();
        Assert.NotNull(after.LastMaintenance);
        Assert.Equal("FragmentationThresholdReached", after.LastMaintenanceReason);
        Assert.True(after.LastMaintenanceReclaimedBytes > 0);
        Assert.True(after.TotalSize < sizeBefore, $"Expected file shrink, before={sizeBefore} after={after.TotalSize}");
        Assert.Null(after.LastMaintenanceError);
    }

    [Fact]
    public async Task VacuumFull_CrashBetweenBackupAndTempPromotion_RestoresOriginalAndReopens()
    {
        var path = NewPath("crash");
        var key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        var options = new DatabaseOptions
        {
            StorageMode = StorageMode.SingleFile,
            EnableEncryption = true,
            EncryptionKey = key,
            EnableMemoryMapping = false,
            CreateImmediately = true,
        };
        var db = _factory.CreateWithOptions(path, "pw", options);
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
            db.ExecuteSQL("INSERT INTO t VALUES (1, 'one')");
            db.ExecuteSQL("INSERT INTO t VALUES (2, 'two')");
            db.Flush();
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        File.Copy(path, path + ".backup", overwrite: true);
        File.Delete(path);
        File.WriteAllBytes(path + ".vacuum.tmp.scdb", new byte[4096]);

        var reopened = _factory.CreateWithOptions(path, "pw", options);
        try
        {
            var rows = reopened.ExecuteQuery("SELECT id, v FROM t ORDER BY id");
            Assert.Equal(2, rows.Count);
            Assert.Equal("one", rows[0]["v"]);
            Assert.Equal("two", rows[1]["v"]);
            Assert.True(File.Exists(path));
            Assert.False(File.Exists(path + ".vacuum.tmp.scdb"));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public async Task VacuumFull_CrashWithStaleTempBeforeSwap_DeletesTempAndReopensOriginal()
    {
        var path = NewPath("stale_temp");
        var options = new DatabaseOptions
        {
            StorageMode = StorageMode.SingleFile,
            EnableEncryption = false,
            EnableMemoryMapping = false,
            CreateImmediately = true,
        };
        var db = _factory.CreateWithOptions(path, "pw", options);
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
            db.ExecuteSQL("INSERT INTO t VALUES (1, 'one')");
            db.ExecuteSQL("INSERT INTO t VALUES (2, 'two')");
            db.Flush();
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        File.WriteAllBytes(path + ".vacuum.tmp.scdb", new byte[4096]);

        var reopened = _factory.CreateWithOptions(path, "pw", options);
        try
        {
            var rows = reopened.ExecuteQuery("SELECT id, v FROM t ORDER BY id");
            Assert.Equal(2, rows.Count);
            Assert.Equal("one", rows[0]["v"]);
            Assert.False(File.Exists(path + ".vacuum.tmp.scdb"));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public async Task VacuumFull_CrashAfterPromotionWithStaleBackup_ReopensPromotedFile()
    {
        var oldPath = NewPath("promoted_old");
        var promotedPath = NewPath("promoted_new");
        var options = new DatabaseOptions
        {
            StorageMode = StorageMode.SingleFile,
            EnableEncryption = false,
            EnableMemoryMapping = false,
            CreateImmediately = true,
        };
        var oldDb = _factory.CreateWithOptions(oldPath, "pw", options);
        try
        {
            oldDb.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
            oldDb.ExecuteSQL("INSERT INTO t VALUES (1, 'old')");
            oldDb.Flush();
        }
        finally
        {
            (oldDb as IDisposable)?.Dispose();
        }

        var promotedDb = _factory.CreateWithOptions(promotedPath, "pw", options);
        try
        {
            promotedDb.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
            promotedDb.ExecuteSQL("INSERT INTO t VALUES (1, 'new-one')");
            promotedDb.ExecuteSQL("INSERT INTO t VALUES (2, 'new-two')");
            promotedDb.Flush();
        }
        finally
        {
            (promotedDb as IDisposable)?.Dispose();
        }

        File.Copy(oldPath, promotedPath + ".backup", overwrite: true);

        var reopened = _factory.CreateWithOptions(promotedPath, "pw", options);
        try
        {
            var rows = reopened.ExecuteQuery("SELECT id, v FROM t ORDER BY id");
            Assert.Equal(2, rows.Count);
            Assert.Equal("new-one", rows[0]["v"]);
            Assert.Equal("new-two", rows[1]["v"]);
            Assert.False(File.Exists(promotedPath + ".vacuum.tmp.scdb"));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void VacuumFull_ChildProcessKilledAfterBackupMove_RestoresOriginalOnReopen()
    {
        var path = SeedVacuumKillDatabase("kill_backup_move");
        RunVacuumKillProbe(path, "AfterOriginalMovedToBackup", "backup_move");

        var reopened = OpenVacuumKillDatabase(path);
        try
        {
            var rows = reopened.ExecuteQuery("SELECT id, v FROM t ORDER BY id");
            Assert.Equal(2, rows.Count);
            Assert.Equal("one", rows[0]["v"]);
            Assert.Equal("two", rows[1]["v"]);
            Assert.False(File.Exists(path + ".vacuum.tmp.scdb"));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void VacuumFull_ChildProcessKilledAfterTempPromotion_ReopensPromotedFile()
    {
        var path = SeedVacuumKillDatabase("kill_temp_promote");
        RunVacuumKillProbe(path, "AfterTempPromoted", "temp_promote");

        var reopened = OpenVacuumKillDatabase(path);
        try
        {
            var rows = reopened.ExecuteQuery("SELECT id, v FROM t ORDER BY id");
            Assert.Equal(2, rows.Count);
            Assert.Equal("one", rows[0]["v"]);
            Assert.Equal("two", rows[1]["v"]);
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    private DatabaseOptions VacuumKillOptions() => new()
    {
        StorageMode = StorageMode.SingleFile,
        EnableEncryption = false,
        EnableMemoryMapping = false,
        CreateImmediately = true,
    };

    private string SeedVacuumKillDatabase(string name)
    {
        var path = NewPath(name);
        var db = _factory.CreateWithOptions(path, "pw", VacuumKillOptions());
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
            db.ExecuteSQL("INSERT INTO t VALUES (1, 'one')");
            db.ExecuteSQL("INSERT INTO t VALUES (2, 'two')");
            db.Flush();
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        return path;
    }

    private IDatabase OpenVacuumKillDatabase(string path) =>
        _factory.CreateWithOptions(path, "pw", VacuumKillOptions());

    private void RunVacuumKillProbe(string path, string phase, string name)
    {
        var sentinel = Path.Combine(Path.GetTempPath(), $"SCDB_VacuumKill_{name}_{Guid.NewGuid():N}.txt");
        _paths.Add(sentinel);
        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = Environment.ProcessPath!,
            WorkingDirectory = Path.GetDirectoryName(Environment.ProcessPath!)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add("-filterVSTest");
        startInfo.ArgumentList.Add("FullyQualifiedName~VacuumCrashProbe");
        startInfo.Environment["SCDB_VACUUM_KILL_PATH"] = path;
        startInfo.Environment["SCDB_VACUUM_KILL_SENTINEL"] = sentinel;
        startInfo.Environment["SCDB_VACUUM_KILL_PHASE"] = phase;

        using var child = System.Diagnostics.Process.Start(startInfo)!;
        var stdout = child.StandardOutput.ReadToEnd();
        var stderr = child.StandardError.ReadToEnd();
        Assert.True(child.WaitForExit(60_000), "the vacuum probe process did not end");
        Assert.True(
            File.Exists(sentinel),
            $"the probe never reached phase {phase} (exit {child.ExitCode}). stdout: {stdout} stderr: {stderr}");
    }

    [Fact]
    public async Task AutoMaintenanceService_ActiveTransaction_SkipsWithoutVacuum()
    {
        var db = new Mock<IDatabase>();
        db.SetupGet(d => d.StorageMode).Returns(StorageMode.SingleFile);
        db.SetupGet(d => d.IsBatchUpdateActive).Returns(true);
        db.Setup(d => d.GetStorageStatistics()).Returns(Stats());

        using var service = new AutoMaintenanceService(
            db.Object,
            intervalSeconds: 3600,
            writeThreshold: 10,
            options: new AutoMaintenanceServiceOptions { MinimumInterval = TimeSpan.Zero });
        var ran = await service.RunMaintenanceAsync();

        Assert.False(ran);
        Assert.True(service.LastResult?.Skipped);
        Assert.Equal("TransactionActive", service.LastResult?.Reason);
        db.Verify(d => d.Flush(), Times.Never);
        db.Verify(d => d.VacuumAsync(It.IsAny<VacuumMode>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AutoMaintenanceService_TimeBudgetElapsed_ReportsVacuumFailureAndHostContinues()
    {
        var db = new Mock<IDatabase>();
        db.SetupGet(d => d.StorageMode).Returns(StorageMode.SingleFile);
        db.SetupGet(d => d.IsBatchUpdateActive).Returns(false);
        db.Setup(d => d.GetStorageStatistics()).Returns(Stats(fragmentation: 60));
        db.Setup(d => d.VacuumAsync(It.IsAny<VacuumMode>(), It.IsAny<CancellationToken>()))
            .Returns(async (VacuumMode _, CancellationToken ct) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return new VacuumResult { Mode = VacuumMode.Quick, Success = true };
            });

        using var service = new AutoMaintenanceService(
            db.Object,
            intervalSeconds: 3600,
            writeThreshold: 10,
            options: new AutoMaintenanceServiceOptions
            {
                MinimumInterval = TimeSpan.Zero,
                TimeBudget = TimeSpan.FromMilliseconds(50),
                FragmentationThreshold = 10,
            });
        var ran = await service.RunMaintenanceAsync();

        Assert.False(ran);
        Assert.NotNull(service.LastResult);
        Assert.False(service.LastResult!.Skipped);
        Assert.Equal("VacuumFailed", service.LastResult.Reason);
        Assert.Contains("budget", service.LastResult.VacuumResult?.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AutoMaintenanceService_PublishesNextScheduledRunToStorageStatistics()
    {
        var path = NewPath("schedule");
        var options = new DatabaseOptions
        {
            StorageMode = StorageMode.SingleFile,
            EnableEncryption = false,
            EnableMemoryMapping = false,
            CreateImmediately = true,
        };
        var db = _factory.CreateWithOptions(path, "pw", options);
        try
        {
            var before = DateTime.UtcNow;
            using (var service = new AutoMaintenanceService(db, intervalSeconds: 3600, writeThreshold: 1000))
            {
                Assert.NotNull(service.NextScheduledRunUtc);
                var stats = db.GetStorageStatistics();
                Assert.NotNull(stats.NextMaintenance);
                Assert.Equal(service.NextScheduledRunUtc, stats.NextMaintenance);
                Assert.True(stats.NextMaintenance > before);
            }

            Assert.Null(db.GetStorageStatistics().NextMaintenance);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public async Task AutoMaintenanceService_ExecutesRealMaintenanceAndLogs()
    {
        var db = new Mock<IDatabase>();
        var logger = new ListLogger<AutoMaintenanceService>();
        var vacuum = new VacuumResult
        {
            Mode = VacuumMode.Quick,
            Success = true,
            BytesReclaimed = 128,
        };
        db.SetupGet(d => d.StorageMode).Returns(StorageMode.SingleFile);
        db.SetupGet(d => d.IsBatchUpdateActive).Returns(false);
        db.Setup(d => d.GetStorageStatistics()).Returns(Stats());
        db.Setup(d => d.VacuumAsync(It.IsAny<VacuumMode>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(vacuum);

        using var service = new AutoMaintenanceService(
            db.Object,
            intervalSeconds: 3600,
            writeThreshold: 10,
            logger: logger,
            options: new AutoMaintenanceServiceOptions { MinimumInterval = TimeSpan.Zero });

        var ran = await service.RunMaintenanceAsync();

        Assert.True(ran);
        db.Verify(d => d.Flush(), Times.Once);
        db.Verify(d => d.ClearQueryCache(), Times.AtLeast(2));
        db.Verify(d => d.VacuumAsync(VacuumMode.Quick, It.IsAny<CancellationToken>()), Times.Once);
        Assert.NotNull(service.LastResult);
        Assert.Equal(128, service.LastResult?.VacuumResult?.BytesReclaimed ?? 0);
        Assert.NotNull(service.LastStatistics);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("completed", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AutoMaintenanceService_ConcurrentTriggers_RunSingleFlight()
    {
        var db = new Mock<IDatabase>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<VacuumResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        db.SetupGet(d => d.StorageMode).Returns(StorageMode.SingleFile);
        db.SetupGet(d => d.IsBatchUpdateActive).Returns(false);
        db.Setup(d => d.GetStorageStatistics()).Returns(Stats());
        db.Setup(d => d.VacuumAsync(It.IsAny<VacuumMode>(), It.IsAny<CancellationToken>()))
            .Returns((VacuumMode _, CancellationToken _) =>
            {
                entered.TrySetResult();
                return release.Task;
            });

        using var service = new AutoMaintenanceService(
            db.Object,
            intervalSeconds: 3600,
            writeThreshold: 10,
            options: new AutoMaintenanceServiceOptions { MinimumInterval = TimeSpan.Zero });
        var first = service.RunMaintenanceAsync();
        await entered.Task;
        var second = await service.RunMaintenanceAsync();
        release.SetResult(new VacuumResult { Mode = VacuumMode.Quick, Success = true });

        Assert.False(second);
        Assert.True(await first);
        db.Verify(d => d.VacuumAsync(It.IsAny<VacuumMode>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AutoMaintenanceService_DisposeDuringRun_CancelsWithoutThrowing()
    {
        var db = new Mock<IDatabase>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = new TaskCompletionSource<VacuumResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        db.SetupGet(d => d.StorageMode).Returns(StorageMode.SingleFile);
        db.SetupGet(d => d.IsBatchUpdateActive).Returns(false);
        db.Setup(d => d.GetStorageStatistics()).Returns(Stats());
        db.Setup(d => d.VacuumAsync(It.IsAny<VacuumMode>(), It.IsAny<CancellationToken>()))
            .Returns((VacuumMode _, CancellationToken ct) =>
            {
                entered.TrySetResult();
                return pending.Task.WaitAsync(ct);
            });

        var service = new AutoMaintenanceService(
            db.Object,
            intervalSeconds: 3600,
            writeThreshold: 10,
            options: new AutoMaintenanceServiceOptions { MinimumInterval = TimeSpan.Zero });
        var run = service.RunMaintenanceAsync();
        await entered.Task;
        await service.DisposeAsync();
        var result = await run;

        Assert.False(result);
    }

    [Fact]
    public async Task AutoMaintenanceService_VacuumFailure_IsLoggedAndHostContinues()
    {
        var db = new Mock<IDatabase>();
        var logger = new ListLogger<AutoMaintenanceService>();
        db.SetupGet(d => d.StorageMode).Returns(StorageMode.SingleFile);
        db.SetupGet(d => d.IsBatchUpdateActive).Returns(false);
        db.Setup(d => d.GetStorageStatistics()).Returns(Stats());
        db.Setup(d => d.VacuumAsync(It.IsAny<VacuumMode>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));

        using var service = new AutoMaintenanceService(
            db.Object,
            intervalSeconds: 3600,
            writeThreshold: 10,
            logger: logger,
            options: new AutoMaintenanceServiceOptions { MinimumInterval = TimeSpan.Zero });
        var result = await service.RunMaintenanceAsync();

        Assert.False(result);
        Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("failed", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AdaptiveIndexManager_DefaultOptions_ProduceNoRebuildOrDropCandidates()
    {
        using var manager = new AdaptiveIndexManager();
        manager.RecordIndexHealth("ix_hot", liveEntries: 10, deletedEntries: 90, fragmentationPercent: 80);

        var plan = manager.PlanMaintenance(TimeSpan.Zero);

        Assert.Empty(plan.RebuildCandidates);
        Assert.Empty(plan.DropCandidates);
        Assert.Contains("ix_hot", plan.UnusedIndexes);
        Assert.False(plan.HasActions);
    }

    [Fact]
    public void AdaptiveIndexManager_AutoRebuildAndDrop_AreExplicitOptIn()
    {
        using var enabled = new AdaptiveIndexManager(new AdaptiveIndexOptions
        {
            AutoRebuildIndexes = true,
            AutoDropUnusedIndexes = true,
            IndexFragmentationThreshold = 30,
            IndexDeleteRatioThreshold = 0.30,
            InactivityThreshold = TimeSpan.FromHours(1),
        });
        enabled.RecordIndexHealth("ix_frag", liveEntries: 50, deletedEntries: 50, fragmentationPercent: 10, lastUsedUtc: DateTime.UtcNow.AddDays(-1));
        enabled.RecordIndexHealth("ix_clean", liveEntries: 90, deletedEntries: 0, fragmentationPercent: 5, lastUsedUtc: DateTime.UtcNow);

        var plan = enabled.PlanMaintenance(TimeSpan.FromHours(1));
        var calls = new List<string>();
        var result = enabled.ExecuteMaintenancePlan(plan, calls.Add, calls.Add);

        Assert.Contains("ix_frag", plan.RebuildCandidates);
        Assert.DoesNotContain("ix_clean", plan.RebuildCandidates);
        Assert.Contains("ix_frag", plan.DropCandidates);
        Assert.Equal(1, result.Rebuilt);
        Assert.Equal(1, result.Dropped);
        Assert.Contains("ix_frag", calls);
        Assert.DoesNotContain("ix_clean", calls);
    }

    [Fact]
    public void AutoIndexMaintenance_RebuildPreservesFullScanEquivalenceAndReopen()
    {
        var root = Path.Combine(Path.GetTempPath(), $"SCDB_AutoMaint_indexmaint_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        _paths.Add(root);
        var db = _factory.Create(root, "pw");
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
            for (var i = 0; i < 120; i++)
            {
                db.ExecuteSQL($"INSERT INTO t VALUES ({i}, 'v{i % 12}')");
            }

            db.ExecuteSQL("CREATE INDEX ix_v ON t(v)");
            Assert.True(db.TryGetTable("t", out var table));
            var expected = table.Select()
                .Where(row => Convert.ToString(row["v"]) == "v5")
                .Select(row => Convert.ToInt64(row["id"]))
                .OrderBy(id => id)
                .ToArray();

            var before = db.ExecuteQuery("SELECT id FROM t WHERE v = 'v5' ORDER BY id")
                .Select(row => Convert.ToInt64(row["id"])).ToArray();
            Assert.Equal(expected, before);

            Assert.True(table.RebuildIndexForMaintenance("ix_v"));
            var after = db.ExecuteQuery("SELECT id FROM t WHERE v = 'v5' ORDER BY id")
                .Select(row => Convert.ToInt64(row["id"])).ToArray();
            Assert.Equal(expected, after);

            db.ExecuteSQL("INSERT INTO t VALUES (500, 'v5')");
            Assert.True(table.RebuildIndexForMaintenance("ix_v"));
            var withNewRow = db.ExecuteQuery("SELECT id FROM t WHERE v = 'v5' ORDER BY id")
                .Select(row => Convert.ToInt64(row["id"])).ToArray();
            Assert.Contains(500L, withNewRow);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        var reopened = _factory.Create(root, "pw");
        try
        {
            var reopenedRows = reopened.ExecuteQuery("SELECT id FROM t WHERE v = 'v5' ORDER BY id")
                .Select(row => Convert.ToInt64(row["id"])).ToArray();
            Assert.Equal(11, reopenedRows.Length);
            Assert.Contains(500L, reopenedRows);
            Assert.True(reopened.TryGetTable("t", out var reopenedTable));
            Assert.Equal(reopenedTable.Select().Count(row => Convert.ToString(row["v"]) == "v5"), reopenedRows.Length);
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public async Task IndexRebuild_WithConcurrentInserts_PreservesFullScanEquivalenceAfterReopen()
    {
        var root = Path.Combine(Path.GetTempPath(), $"SCDB_AutoMaint_concurrent_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        _paths.Add(root);
        var db = _factory.Create(root, "pw");
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
            for (var i = 0; i < 80; i++)
            {
                db.ExecuteSQL($"INSERT INTO t VALUES ({i}, 'v{i % 8}')");
            }

            db.ExecuteSQL("CREATE INDEX ix_v ON t(v)");
            Assert.True(db.TryGetTable("t", out var table));
            var writes = Task.Run(() =>
            {
                for (var i = 80; i < 160; i++)
                {
                    table.Insert(new Dictionary<string, object> { ["id"] = i, ["v"] = $"v{i % 8}" });
                }
            });
            var rebuilds = Task.Run(() =>
            {
                for (var i = 0; i < 8; i++)
                {
                    Assert.True(table.RebuildIndexForMaintenance("ix_v"));
                }
            });
            await Task.WhenAll(writes, rebuilds);
            db.Flush();
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        var reopened = _factory.Create(root, "pw");
        try
        {
            Assert.True(reopened.TryGetTable("t", out var reopenedTable));
            var fullScan = reopenedTable.Select()
                .Where(row => Convert.ToString(row["v"]) == "v5")
                .Select(row => Convert.ToInt64(row["id"]))
                .OrderBy(id => id)
                .ToArray();
            var indexed = reopened.ExecuteQuery("SELECT id FROM t WHERE v = 'v5' ORDER BY id")
                .Select(row => Convert.ToInt64(row["id"])).ToArray();
            Assert.Equal(20, fullScan.Length);
            Assert.Equal(fullScan, indexed);
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public async Task AutoMaintenanceService_IndexMaintenance_RebuildsFragmentedIndexAndPreservesResults()
    {
        var root = Path.Combine(Path.GetTempPath(), $"SCDB_AutoMaint_svcindex_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        _paths.Add(root);
        var db = _factory.Create(root, "pw");
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
            for (var i = 0; i < 100; i++)
            {
                db.ExecuteSQL($"INSERT INTO t VALUES ({i}, 'v{i % 5}')");
            }

            db.ExecuteSQL("CREATE INDEX ix_v ON t(v)");
            var expected = db.ExecuteQuery("SELECT id FROM t WHERE v = 'v2' ORDER BY id")
                .Select(row => Convert.ToInt64(row["id"])).ToArray();

            var indexOptions = new AdaptiveIndexOptions
            {
                AutoRebuildIndexes = true,
                IndexFragmentationThreshold = 30,
                IndexDeleteRatioThreshold = 0.25,
            };
            using var service = new AutoMaintenanceService(
                db,
                intervalSeconds: 3600,
                writeThreshold: 1000,
                options: new AutoMaintenanceServiceOptions
                {
                    MinimumInterval = TimeSpan.Zero,
                    IndexOptions = indexOptions,
                });
            service.IndexManager!.RecordIndexHealth(
                "ix_v",
                liveEntries: 50,
                deletedEntries: 50,
                fragmentationPercent: 60,
                lastUsedUtc: DateTime.UtcNow);

            await service.RunMaintenanceAsync();

            Assert.NotNull(service.LastIndexMaintenance);
            Assert.True(service.LastIndexMaintenance!.Rebuilt >= 1);
            Assert.Equal(expected, db.ExecuteQuery("SELECT id FROM t WHERE v = 'v2' ORDER BY id")
                .Select(row => Convert.ToInt64(row["id"])).ToArray());
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void AlterIndex_Rebuild_RebuildsDirectoryIndexesAndKeepsQueryResults()
    {
        var root = Path.Combine(Path.GetTempPath(), $"SCDB_AutoMaint_alterindex_{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        _paths.Add(root);
        var db = _factory.Create(root, "pw");
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
            for (var i = 0; i < 40; i++)
            {
                db.ExecuteSQL($"INSERT INTO t VALUES ({i}, 'v{i % 4}')");
            }

            db.ExecuteSQL("CREATE INDEX ix_v ON t(v)");
            db.ExecuteSQL("DELETE FROM t WHERE id >= 20");
            var expected = db.ExecuteQuery("SELECT id FROM t WHERE v = 'v1' ORDER BY id")
                .Select(row => Convert.ToInt64(row["id"])).ToArray();

            db.ExecuteSQL("ALTER INDEX ALL ON t REBUILD");
            db.ExecuteSQL("ALTER INDEX ix_v ON t REORGANIZE");

            var actual = db.ExecuteQuery("SELECT id FROM t WHERE v = 'v1' ORDER BY id")
                .Select(row => Convert.ToInt64(row["id"])).ToArray();
            Assert.Equal(expected, actual);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        internal List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }
}

public sealed class VacuumCrashProbe
{
    [Fact]
    public async Task KillDuringFullVacuum()
    {
        var path = Environment.GetEnvironmentVariable("SCDB_VACUUM_KILL_PATH");
        var sentinel = Environment.GetEnvironmentVariable("SCDB_VACUUM_KILL_SENTINEL");
        var phase = Environment.GetEnvironmentVariable("SCDB_VACUUM_KILL_PHASE");
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(sentinel) || string.IsNullOrEmpty(phase))
        {
            return;
        }

        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<DatabaseFactory>();
        SingleFileStorageProvider.VacuumPhaseObserver = current =>
        {
            if (!string.Equals(current, phase, StringComparison.Ordinal))
            {
                return;
            }

            File.WriteAllText(sentinel, current);
            System.Diagnostics.Process.GetCurrentProcess().Kill();
            new ManualResetEventSlim(false).Wait();
        };

        var options = new DatabaseOptions
        {
            StorageMode = StorageMode.SingleFile,
            EnableEncryption = false,
            EnableMemoryMapping = false,
            CreateImmediately = true,
        };
        var db = factory.CreateWithOptions(path, "pw", options);
        try
        {
            await db.VacuumAsync(VacuumMode.Full);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }
}
