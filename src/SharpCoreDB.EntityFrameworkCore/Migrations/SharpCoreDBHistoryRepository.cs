using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;

namespace SharpCoreDB.EntityFrameworkCore.Migrations;

/// <summary>
/// The migrations history table (<c>__EFMigrationsHistory</c>) of the SharpCoreDB provider (issue #1079).
/// <para>
/// The provider registered no <see cref="IHistoryRepository"/> before, so <c>Database.Migrate()</c> failed while the
/// migrator was being activated ("Unable to resolve service for type
/// 'Microsoft.EntityFrameworkCore.Migrations.IHistoryRepository'"). The history table, the applied-migration rows and
/// the insert/delete scripts are the base class's; what this type supplies is the engine's existence probe
/// (<c>information_schema.tables</c>), the <c>IF NOT EXISTS</c> spelling of the create script, and the named refusals
/// for the <c>IF … END IF</c> block scripts the engine has no syntax for.
/// </para>
/// </summary>
public class SharpCoreDBHistoryRepository : HistoryRepository
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SharpCoreDBHistoryRepository"/> class.
    /// </summary>
    public SharpCoreDBHistoryRepository(HistoryRepositoryDependencies dependencies)
        : base(dependencies)
    {
    }

    /// <inheritdoc />
    protected override string ExistsSql
    {
        get
        {
            var stringTypeMapping = Dependencies.TypeMappingSource.GetMapping(typeof(string));

            return "SELECT COUNT(*) FROM information_schema.tables WHERE table_name = "
                + stringTypeMapping.GenerateSqlLiteral(TableName)
                + ";";
        }
    }

    /// <inheritdoc />
    protected override bool InterpretExistsResult(object? value)
        => value is not null && Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture) != 0L;

    /// <inheritdoc />
    public override string GetCreateIfNotExistsScript()
    {
        var script = GetCreateScript();
        var index = script.IndexOf("CREATE TABLE", StringComparison.Ordinal);
        return index < 0
            ? script
            : script.Insert(index + "CREATE TABLE".Length, " IF NOT EXISTS");
    }

    /// <inheritdoc />
    public override string GetBeginIfNotExistsScript(string migrationId)
        => throw NamedScriptRefusal("IF NOT EXISTS … END IF");

    /// <inheritdoc />
    public override string GetBeginIfExistsScript(string migrationId)
        => throw NamedScriptRefusal("IF EXISTS … END IF");

    /// <inheritdoc />
    public override string GetEndIfScript()
        => throw NamedScriptRefusal("IF … END IF");

    /// <inheritdoc />
    public override LockReleaseBehavior LockReleaseBehavior
        => LockReleaseBehavior.Explicit;

    /// <inheritdoc />
    public override IMigrationsDatabaseLock AcquireDatabaseLock()
    {
        Dependencies.MigrationsLogger.AcquiringMigrationLock();
        return new SharpCoreDBMigrationDatabaseLock(this);
    }

    /// <inheritdoc />
    public override Task<IMigrationsDatabaseLock> AcquireDatabaseLockAsync(
        CancellationToken cancellationToken = default)
    {
        Dependencies.MigrationsLogger.AcquiringMigrationLock();
        return Task.FromResult<IMigrationsDatabaseLock>(new SharpCoreDBMigrationDatabaseLock(this));
    }

    private static NotSupportedException NamedScriptRefusal(string block)
        => new(
            $"SharpCoreDB does not support the '{block}' block scripts a migrations script needs: the engine has no "
            + "IF … END IF statement. Use 'dotnet ef database update' (Database.Migrate) instead of the idempotent "
            + "script writer.");
}

/// <summary>
/// The provider's migrations database lock (issue #1079). SharpCoreDB is an embedded engine whose connections share one
/// engine instance per database file per process (issue #918), so the migrator's history lock needs no lock table (the
/// one the SQLite provider creates). The type still releases explicitly: it exists so the migrator's
/// <see cref="IHistoryRepository.LockReleaseBehavior"/> contract is honoured without adding a table to every database.
/// </summary>
public sealed class SharpCoreDBMigrationDatabaseLock(IHistoryRepository historyRepository) : IMigrationsDatabaseLock
{
    /// <inheritdoc />
    public IHistoryRepository HistoryRepository { get; } = historyRepository;

    /// <inheritdoc />
    public void Dispose()
    {
        // Nothing to release: no lock table is created.
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
