
using Serilog;
using Serilog.Configuration;
using Serilog.Events;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services;
using Microsoft.Extensions.DependencyInjection;

namespace SharpCoreDB.Serilog.Sinks;

/// Michel Posseth
/// <summary>
/// Extension methods for configuring the SharpCoreDB sink with Serilog.
/// Provides three overloads: database instance, connection string, and options object.
/// </summary>
public static class LoggerConfigurationExtensions
{
    private const int DefaultBatchPostingLimit = 50;
    private static readonly TimeSpan DefaultPeriod = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Writes log events to a SharpCoreDB database using the provided database instance.
    /// </summary>
    /// <param name="loggerSinkConfiguration">The logger sink configuration.</param>
    /// <param name="database">The SharpCoreDB database instance to write to.</param>
    /// <param name="tableName">The name of the table to write logs to (default: "Logs").</param>
    /// <param name="restrictedToMinimumLevel">The minimum log level (default: Verbose).</param>
    /// <param name="batchPostingLimit">The maximum number of events to include in a single batch (default: 50).</param>
    /// <param name="period">The time to wait between checking for event batches (default: 2 seconds).</param>
    /// <param name="autoCreateTable">Whether to automatically create the table if it doesn't exist (default: true).</param>
    /// <param name="storageEngine">The storage engine to use (default: "AppendOnly").</param>
    /// <returns>Logger configuration, allowing chaining.</returns>
    public static LoggerConfiguration SharpCoreDB(
        this LoggerSinkConfiguration loggerSinkConfiguration,
        IDatabase database,
        string tableName = "Logs",
        LogEventLevel restrictedToMinimumLevel = LogEventLevel.Verbose,
        int batchPostingLimit = DefaultBatchPostingLimit,
        TimeSpan? period = null,
        bool autoCreateTable = true,
        string storageEngine = "AppendOnly")
    {
        ArgumentNullException.ThrowIfNull(loggerSinkConfiguration);
        ArgumentNullException.ThrowIfNull(database);

        var actualPeriod = period ?? DefaultPeriod;

        var sink = new SharpCoreDBSink(
            database,
            tableName,
            autoCreateTable,
            storageEngine);

        // Serilog 4.x batches natively (Serilog.Core.IBatchedLogEventSink + BatchingOptions), which is why the
        // Serilog.Sinks.PeriodicBatching package this used to wrap is deprecated. Same options, one less dependency.
        var batchingOptions = new BatchingOptions
        {
            BatchSizeLimit = batchPostingLimit,
            BufferingTimeLimit = actualPeriod,
            EagerlyEmitFirstEvent = true,
            QueueLimit = 10000
        };

        return loggerSinkConfiguration.Sink(sink, batchingOptions, restrictedToMinimumLevel);
    }

    /// <summary>
    /// Writes log events to a SharpCoreDB database using a connection string.
    /// Creates a database instance internally with logging-optimized configuration.
    /// </summary>
    /// <param name="loggerSinkConfiguration">The logger sink configuration.</param>
    /// <param name="path">The path to the .scdb file.</param>
    /// <param name="password">The encryption password for the database.</param>
    /// <param name="tableName">The name of the table to write logs to (default: "Logs").</param>
    /// <param name="restrictedToMinimumLevel">The minimum log level (default: Verbose).</param>
    /// <param name="batchPostingLimit">The maximum number of events to include in a single batch (default: 50).</param>
    /// <param name="period">The time to wait between checking for event batches (default: 2 seconds).</param>
    /// <param name="autoCreateTable">Whether to automatically create the table if it doesn't exist (default: true).</param>
    /// <param name="storageEngine">The storage engine to use (default: "AppendOnly").</param>
    /// <param name="serviceProvider">Optional service provider for resolving dependencies. If null, creates a new instance.</param>
    /// <returns>Logger configuration, allowing chaining.</returns>
    public static LoggerConfiguration SharpCoreDB(
        this LoggerSinkConfiguration loggerSinkConfiguration,
        string path,
        string password,
        string tableName = "Logs",
        LogEventLevel restrictedToMinimumLevel = LogEventLevel.Verbose,
        int batchPostingLimit = DefaultBatchPostingLimit,
        TimeSpan? period = null,
        bool autoCreateTable = true,
        string storageEngine = "AppendOnly",
        IServiceProvider? serviceProvider = null)
    {
        ArgumentNullException.ThrowIfNull(loggerSinkConfiguration);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(password);

        // Create or use provided service provider
        var services = serviceProvider ?? CreateDefaultServiceProvider();
        var factory = services.GetRequiredService<DatabaseFactory>();

        // Create database with config optimized for logging workloads
        var config = new DatabaseConfig
        {
            EnableQueryCache = false, // Logs are typically write-once
            EnablePageCache = true,
            PageCacheCapacity = 1024,
            UseGroupCommitWal = true,
            WalDurabilityMode = DurabilityMode.Async,
            // This sink is the append-only shape buffered appends were designed for — logs are written and not
            // read back in the hot path — so it opts in explicitly, which is the only way to get buffering
            // since 2026-09-16 (Async no longer implies it).
            EnableBufferedAppends = true,
            WalMaxBatchSize = batchPostingLimit,
            WalMaxBatchDelayMs = (int)period.GetValueOrDefault(DefaultPeriod).TotalMilliseconds
        };

        var database = factory.Create(path, password, isReadOnly: false, config: config);

        return SharpCoreDBWithOwnership(
            loggerSinkConfiguration,
            database,
            tableName,
            restrictedToMinimumLevel,
            batchPostingLimit,
            period,
            autoCreateTable,
            storageEngine,
            ownsDatabase: true);
    }

    private static LoggerConfiguration SharpCoreDBWithOwnership(
        LoggerSinkConfiguration loggerSinkConfiguration,
        IDatabase database,
        string tableName,
        LogEventLevel restrictedToMinimumLevel,
        int batchPostingLimit,
        TimeSpan? period,
        bool autoCreateTable,
        string storageEngine,
        bool ownsDatabase)
    {
        var actualPeriod = period ?? DefaultPeriod;
        var sink = new SharpCoreDBSink(database, tableName, autoCreateTable, storageEngine, ownsDatabase);
        var batchingOptions = new BatchingOptions
        {
            BatchSizeLimit = batchPostingLimit,
            BufferingTimeLimit = actualPeriod,
            EagerlyEmitFirstEvent = true,
            QueueLimit = 10000
        };

        return loggerSinkConfiguration.Sink(sink, batchingOptions, restrictedToMinimumLevel);
    }

    /// <summary>
    /// Writes log events to a SharpCoreDB database using an options object.
    /// </summary>
    /// <param name="loggerSinkConfiguration">The logger sink configuration.</param>
    /// <param name="options">The sink options.</param>
    /// <returns>Logger configuration, allowing chaining.</returns>
    public static LoggerConfiguration SharpCoreDB(
        this LoggerSinkConfiguration loggerSinkConfiguration,
        SharpCoreDBSinkOptions options)
    {
        ArgumentNullException.ThrowIfNull(loggerSinkConfiguration);
        ArgumentNullException.ThrowIfNull(options);

        if (options.Database is not null)
        {
            return SharpCoreDB(
                loggerSinkConfiguration,
                options.Database,
                options.TableName,
                options.RestrictedToMinimumLevel,
                options.BatchPostingLimit,
                options.Period,
                options.AutoCreateTable,
                options.StorageEngine);
        }

        if (!string.IsNullOrWhiteSpace(options.Path))
        {
            return SharpCoreDB(
                loggerSinkConfiguration,
                options.Path,
                options.Password ?? string.Empty,
                options.TableName,
                options.RestrictedToMinimumLevel,
                options.BatchPostingLimit,
                options.Period,
                options.AutoCreateTable,
                options.StorageEngine,
                options.ServiceProvider);
        }

        throw new ArgumentException("Either Database or Path must be specified in options.", nameof(options));
    }

    private static IServiceProvider CreateDefaultServiceProvider()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        return services.BuildServiceProvider();
    }
}
