// <copyright file="AutoMaintenanceService.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Indexing;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Storage;

/// <summary>
/// Additional policy for <see cref="AutoMaintenanceService"/>. All values have safe opt-in defaults.
/// </summary>
public sealed record AutoMaintenanceServiceOptions
{
    /// <summary>Gets the minimum interval between two maintenance starts.</summary>
    public TimeSpan MinimumInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets the maximum time budget for one maintenance run.</summary>
    public TimeSpan TimeBudget { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Gets the fragmentation threshold override, or null to use the database options (default 25).</summary>
    public int? FragmentationThreshold { get; init; }

    /// <summary>Gets the effective mode override, or null to use the database options.</summary>
    public VacuumMode? VacuumMode { get; init; }

    /// <summary>
    /// Gets the optional index-maintenance policy. When set, the manager is driven with its
    /// <see cref="AdaptiveIndexOptions.AutoRebuildIndexes"/> / <see cref="AdaptiveIndexOptions.AutoDropUnusedIndexes"/>
    /// switches (both off by default). When null, no index maintenance is performed.
    /// </summary>
    public AdaptiveIndexOptions? IndexOptions { get; init; }

    /// <summary>
    /// Gets an optional index-health provider used to refresh measured health before planning. Receives the table
    /// and index name and returns the snapshot to record, or null to leave the previously recorded health intact.
    /// </summary>
    public Func<ITable, string, IndexHealthSnapshot?>? IndexHealthProvider { get; init; }
}

/// <summary>Result of the optional index-maintenance part of one maintenance run.</summary>
public sealed record AutoIndexMaintenanceResult
{
    /// <summary>Gets the plan that was evaluated.</summary>
    public required IndexMaintenancePlan Plan { get; init; }
    /// <summary>Gets the number of rebuild candidates processed.</summary>
    public int Rebuilt { get; init; }
    /// <summary>Gets the number of indexes dropped.</summary>
    public int Dropped { get; init; }
}

/// <summary>
/// Result of one maintenance attempt.
/// </summary>
public sealed record AutoMaintenanceRunResult
{
    /// <summary>Gets the UTC time the attempt started.</summary>
    public required DateTime StartedUtc { get; init; }

    /// <summary>Gets whether maintenance was skipped before VACUUM.</summary>
    public bool Skipped { get; init; }

    /// <summary>Gets the diagnostic reason (policy reason, skip reason or success).</summary>
    public required string Reason { get; init; }

    /// <summary>Gets the policy decision when evaluated.</summary>
    public AutoVacuumDecision? Decision { get; init; }

    /// <summary>Gets the VACUUM result when one ran.</summary>
    public VacuumResult? VacuumResult { get; init; }

    /// <summary>Gets the storage statistics after the attempt.</summary>
    public StorageStatistics? Statistics { get; init; }
}

/// <summary>
/// Runs opt-in background maintenance for a database: durable flush/checkpoint, threshold-gated VACUUM and statistics
/// refresh. Uses <see cref="ILogger"/> instead of <c>Console</c>, serializes runs, honours a minimum interval, cancels
/// on dispose and never lets a maintenance failure crash the host.
/// </summary>
public sealed class AutoMaintenanceService : IDisposable, IAsyncDisposable
{
    private readonly IDatabase _database;
    private readonly ILogger<AutoMaintenanceService> _logger;
    private readonly AutoMaintenanceServiceOptions _options;
    private readonly AdaptiveIndexManager? _indexManager;
    private readonly PeriodicTimer _timer;
    private readonly TimeSpan _interval;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly Lock _stateLock = new();
    private readonly Task _backgroundTask;
    private readonly int _writeThreshold;
    private int _writeCount;
    private DateTime _lastRunStartedUtc = DateTime.MinValue;
    private DateTime? _nextScheduledRunUtc;
    private bool _disposed;
    private Task _activeRun = Task.CompletedTask;

    /// <summary>
    /// Initializes a new instance of the <see cref="AutoMaintenanceService"/> class with the default logger,
    /// maintenance guards and no index manager. Kept for binary compatibility with the published 2.3.22 API.
    /// </summary>
    /// <param name="database">The database instance to maintain.</param>
    /// <param name="intervalSeconds">Interval in seconds for automatic maintenance (default 300 = 5 minutes).
    /// For read-heavy workloads, consider increasing this interval (e.g., 1800 = 30 minutes) to reduce checkpoint frequency.</param>
    /// <param name="writeThreshold">Number of writes before triggering maintenance (default 1000).</param>
    public AutoMaintenanceService(IDatabase database, int intervalSeconds = 300, int writeThreshold = 1000)
        : this(database, intervalSeconds, writeThreshold, null, null, null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AutoMaintenanceService"/> class.
    /// </summary>
    /// <param name="database">The database instance to maintain.</param>
    /// <param name="intervalSeconds">Interval in seconds for automatic maintenance (default 300 = 5 minutes).
    /// For read-heavy workloads, consider increasing this interval (e.g., 1800 = 30 minutes) to reduce checkpoint frequency.</param>
    /// <param name="writeThreshold">Number of writes before triggering maintenance (default 1000).</param>
    /// <param name="logger">Optional logger; defaults to a no-op logger.</param>
    /// <param name="options">Optional extra maintenance guards.</param>
    /// <param name="indexManager">Optional adaptive index manager; also created from <see cref="AutoMaintenanceServiceOptions.IndexOptions"/> when provided.</param>
    public AutoMaintenanceService(
        IDatabase database,
        int intervalSeconds = 300,
        int writeThreshold = 1000,
        ILogger<AutoMaintenanceService>? logger = null,
        AutoMaintenanceServiceOptions? options = null,
        AdaptiveIndexManager? indexManager = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(intervalSeconds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(writeThreshold);

        _database = database;
        _writeThreshold = writeThreshold;
        _logger = logger ?? NullLogger<AutoMaintenanceService>.Instance;
        _options = options ?? new AutoMaintenanceServiceOptions();
        _indexManager = indexManager ?? (_options.IndexOptions is { } indexOptions ? new AdaptiveIndexManager(indexOptions) : null);
        if (_options.TimeBudget <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "TimeBudget must be positive.");
        }

        if (_options.MinimumInterval < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "MinimumInterval must not be negative.");
        }

        _interval = TimeSpan.FromSeconds(intervalSeconds);
        _timer = new PeriodicTimer(_interval);
        UpdateNextScheduledRun(DateTime.UtcNow + _interval);
        _backgroundTask = RunTimerLoopAsync(_cts.Token);
    }

    /// <summary>Gets the current write count.</summary>
    public int WriteCount => Volatile.Read(ref _writeCount);

    /// <summary>Gets the next scheduled timer-driven maintenance run, when the service is active.</summary>
    public DateTime? NextScheduledRunUtc
    {
        get
        {
            lock (_stateLock)
            {
                return _nextScheduledRunUtc;
            }
        }
    }

    /// <summary>Gets the last completed or skipped run, when one ran.</summary>
    public AutoMaintenanceRunResult? LastResult { get; private set; }

    /// <summary>Gets the latest storage statistics observed after maintenance, when one ran.</summary>
    public StorageStatistics? LastStatistics => LastResult?.Statistics;

    /// <summary>Gets the last optional index-maintenance result, when index maintenance is enabled and ran.</summary>
    public AutoIndexMaintenanceResult? LastIndexMaintenance { get; private set; }

    /// <summary>Gets the adaptive index manager used by optional index maintenance, if any.</summary>
    public AdaptiveIndexManager? IndexManager => _indexManager;

    /// <summary>
    /// Increments the write count and schedules maintenance when the threshold is reached.
    /// </summary>
    public void IncrementWriteCount()
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        var current = Interlocked.Increment(ref _writeCount);
        if (current >= _writeThreshold)
        {
            Interlocked.Exchange(ref _writeCount, 0);
            ScheduleMaintenance();
        }
    }

    /// <summary>Manually schedules maintenance without blocking the caller.</summary>
    public void TriggerMaintenance()
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        Interlocked.Exchange(ref _writeCount, 0);
        ScheduleMaintenance();
    }

    /// <summary>
    /// Runs one maintenance attempt asynchronously. Returns false when single-flight or minimum-interval guard
    /// skipped it or when the attempt failed.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>True when maintenance ran successfully; false when skipped or failed.</returns>
    public async Task<bool> RunMaintenanceAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed))
        {
            return false;
        }

        if (!TryReserveRun() || !await _runGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        var task = RunMaintenanceCoreAsync(cancellationToken);
        lock (_stateLock)
        {
            _activeRun = task;
        }

        return await task.ConfigureAwait(false);
    }

    private void ScheduleMaintenance()
    {
        if (!TryReserveRun() || !TryEnterRunGate(_cts.Token))
        {
            return;
        }

        var task = RunMaintenanceCoreAsync(_cts.Token);
        lock (_stateLock)
        {
            _activeRun = task;
        }
    }

    private bool TryEnterRunGate(CancellationToken cancellationToken)
    {
        try
        {
            return _runGate.Wait(0, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private bool TryReserveRun()
    {
        var now = DateTime.UtcNow;
        lock (_stateLock)
        {
            if (_disposed)
            {
                return false;
            }

            if (_options.MinimumInterval > TimeSpan.Zero &&
                now - _lastRunStartedUtc < _options.MinimumInterval)
            {
                return false;
            }

            _lastRunStartedUtc = now;
            return true;
        }
    }

    private async Task<bool> RunMaintenanceCoreAsync(CancellationToken cancellationToken)
    {
        var started = DateTime.UtcNow;
        try
        {
            if (_database.IsBatchUpdateActive)
            {
                return Publish(new AutoMaintenanceRunResult
                {
                    StartedUtc = started,
                    Skipped = true,
                    Reason = "TransactionActive",
                    Statistics = SafeStatistics(),
                });
            }

            // Durable flush also checkpoints the WAL; this is the shared safe boundary before any vacuum.
            _database.Flush();
            _database.ClearQueryCache();

            var statistics = _database.GetStorageStatistics();
            var databaseOptions = ResolveDatabaseOptions();
            var decision = AutoMaintenancePolicy.Evaluate(
                statistics,
                databaseOptions,
                ResolveDatabasePath() is { } path ? AutoMaintenancePolicy.GetFreeDiskBytes(path) : null);

            if (!decision.ShouldRun)
            {
                _logger.LogDebug(
                    "Auto maintenance skipped for database {Database}: {Reason} (fragmentation {Fragmentation:F1}%, free {FreeSpace} bytes)",
                    _database.StorageMode,
                    decision.Reason,
                    statistics.FragmentationPercent,
                    statistics.FreeSpace);
                RunIndexMaintenanceSafe();
                return Publish(new AutoMaintenanceRunResult
                {
                    StartedUtc = started,
                    Skipped = true,
                    Reason = decision.Reason,
                    Decision = decision,
                    Statistics = SafeStatistics(),
                });
            }

            using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
            budgetCts.CancelAfter(_options.TimeBudget);
            VacuumResult? vacuumResult;
            try
            {
                vacuumResult = await _database.VacuumAsync(decision.Mode, budgetCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                vacuumResult = new VacuumResult
                {
                    Mode = decision.Mode,
                    Success = false,
                    ErrorMessage = "Maintenance time budget elapsed.",
                };
            }

            _database.ClearQueryCache();
            var refreshed = SafeStatistics();
            if (vacuumResult is { Success: true })
            {
                _logger.LogInformation(
                    "Auto maintenance completed for database {Database}: mode {Mode}, reclaimed {Reclaimed} bytes, fragmentation {Before:F1}% -> {After:F1}%, next scheduled {Next:O}",
                    _database.StorageMode,
                    vacuumResult.Mode,
                    vacuumResult.BytesReclaimed,
                    vacuumResult.FragmentationBefore,
                    vacuumResult.FragmentationAfter,
                    NextScheduledRunUtc);
            }
            else
            {
                _logger.LogWarning(
                    "Auto maintenance VACUUM failed for database {Database}: {Error}",
                    _database.StorageMode,
                    vacuumResult?.ErrorMessage ?? "unknown error");
            }

            RunIndexMaintenanceSafe();

            return Publish(new AutoMaintenanceRunResult
            {
                StartedUtc = started,
                Skipped = false,
                Reason = vacuumResult is { Success: true } ? decision.Reason : "VacuumFailed",
                Decision = decision,
                VacuumResult = vacuumResult,
                Statistics = refreshed,
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || _cts.IsCancellationRequested)
        {
            _logger.LogDebug("Auto maintenance cancelled for database {Database}", _database.StorageMode);
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Auto maintenance failed for database {Database}; host continues", _database.StorageMode);
            return false;
        }
        finally
        {
            _runGate.Release();
        }
    }

    private bool Publish(AutoMaintenanceRunResult result)
    {
        LastResult = result;
        return !result.Skipped && result.VacuumResult is { Success: true };
    }

    /// <summary>
    /// Runs the optional AdaptiveIndexManager plan after storage maintenance. Rebuild/drop only happen when the
    /// caller supplied explicit opt-in index options; failures are logged and never fail the maintenance run.
    /// </summary>
    private void RunIndexMaintenanceSafe()
    {
        if (_indexManager is null)
        {
            return;
        }

        try
        {
            var tables = new List<ITable>();
            foreach (var tableInfo in _database.GetTables() ?? [])
            {
                if (_database.TryGetTable(tableInfo.Name, out var table))
                {
                    tables.Add(table);
                }
            }

            if (_options.IndexHealthProvider is { } provider)
            {
                foreach (var table in tables)
                {
                    foreach (var index in IndexCatalog.Describe(table))
                    {
                        if (provider(table, index.IndexName) is { } health)
                        {
                            _indexManager.RecordIndexHealth(
                                health.IndexName,
                                health.LiveEntries,
                                health.DeletedEntries,
                                health.FragmentationPercent,
                                health.LastUsedUtc);
                        }
                    }
                }
            }

            var plan = _indexManager.PlanMaintenance();
            var rebuilt = 0;
            var execution = _indexManager.ExecuteMaintenancePlan(
                plan,
                indexName =>
                {
                    foreach (var table in tables)
                    {
                        var index = IndexCatalog.DescribeWithKey(table).FirstOrDefault(candidate =>
                            string.Equals(candidate.IndexName, indexName, StringComparison.OrdinalIgnoreCase));
                        if (string.IsNullOrEmpty(index.IndexName))
                        {
                            continue;
                        }

                        var hook = index.IsPrimaryKey ? "__PRIMARY_KEY__" : index.IndexName;
                        if (table.RebuildIndexForMaintenance(hook))
                        {
                            rebuilt++;
                        }
                    }
                },
                indexName =>
                {
                    foreach (var table in tables)
                    {
                        table.RemoveIndexDefinition(indexName);
                    }
                });
            var dropped = execution.Dropped;

            if (dropped > 0)
            {
                _database.Flush();
                _database.ForceSave();
            }

            LastIndexMaintenance = new AutoIndexMaintenanceResult
            {
                Plan = plan,
                Rebuilt = rebuilt,
                Dropped = dropped,
            };

            if (plan.HasActions)
            {
                _logger.LogInformation(
                    "Auto index maintenance for database {Database}: {RebuildCount} rebuilt, {DropCount} dropped, {UnusedCount} unused reported",
                    _database.StorageMode,
                    rebuilt,
                    dropped,
                    plan.UnusedIndexes.Count);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Auto index maintenance failed for database {Database}; storage maintenance continues", _database.StorageMode);
        }
    }

    private StorageStatistics? SafeStatistics()
    {
        try
        {
            return _database.GetStorageStatistics();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read storage statistics after maintenance");
            return null;
        }
    }

    private DatabaseOptions ResolveDatabaseOptions()
    {
        var baseline = _database is SingleFileDatabase singleFile ? singleFile.Options : new DatabaseOptions();
        return new DatabaseOptions
        {
            AutoVacuum = true,
            AutoVacuumMode = _options.VacuumMode ?? baseline.AutoVacuumMode,
            FragmentationThreshold = _options.FragmentationThreshold ?? baseline.FragmentationThreshold,
            StorageMode = baseline.StorageMode,
        };
    }

    private string? ResolveDatabasePath() =>
        _database is SingleFileDatabase singleFile ? singleFile.DatabasePathForMaintenance : null;

    private async Task RunTimerLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await _timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                UpdateNextScheduledRun(DateTime.UtcNow + _interval);
                if (!TryReserveRun() || !TryEnterRunGate(cancellationToken))
                {
                    continue;
                }

                var task = RunMaintenanceCoreAsync(cancellationToken);
                lock (_stateLock)
                {
                    _activeRun = task;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        Volatile.Write(ref _disposed, true);
        UpdateNextScheduledRun(null);
        _cts.Cancel();
        _timer.Dispose();
        _cts.Dispose();
        _indexManager?.Dispose();
    }

    private void UpdateNextScheduledRun(DateTime? nextUtc)
    {
        lock (_stateLock)
        {
            _nextScheduledRunUtc = nextUtc;
        }

        if (_database is SingleFileDatabase singleFile)
        {
            singleFile.SetNextMaintenanceSchedule(nextUtc);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        Volatile.Write(ref _disposed, true);
        UpdateNextScheduledRun(null);
        await _cts.CancelAsync().ConfigureAwait(false);

        try
        {
            await _backgroundTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }

        Task active;
        lock (_stateLock)
        {
            active = _activeRun;
        }

        try
        {
            await active.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }

        _timer.Dispose();
        _runGate.Dispose();
        _cts.Dispose();
        _indexManager?.Dispose();
    }
}
