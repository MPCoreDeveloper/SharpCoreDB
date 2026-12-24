using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using SharpCoreDB.EntityFrameworkCore.Storage;
using SharpCoreDB.Interfaces;

namespace SharpCoreDB.EntityFrameworkCore.Infrastructure;

/// <summary>
/// Database creator implementation for SharpCoreDB.
/// Handles database and table creation/deletion.
/// </summary>
public class SharpCoreDBDatabaseCreator : RelationalDatabaseCreator
{
    private readonly IRelationalConnection _connection;
    private readonly IModel _model;
    private readonly IModel? _designTimeModel;

    private const string CreateTableLogPath = @"D:\create_table.log";

    /// <summary>
    /// Initializes a new instance of the SharpCoreDBDatabaseCreator class.
    /// </summary>
    public SharpCoreDBDatabaseCreator(
        RelationalDatabaseCreatorDependencies dependencies,
        IRelationalConnection connection,
        IModel model,
        IDesignTimeModel designTimeModel)
        : base(dependencies)
    {
        _connection = connection;
        _model = model;
        _designTimeModel = designTimeModel.Model;
    }

    /// <inheritdoc />
    public override bool Exists()
    {
        try
        {
            _connection.Open();
            _connection.Close();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <inheritdoc />
    public override async Task<bool> ExistsAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _connection.OpenAsync(cancellationToken);
            await _connection.CloseAsync();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <inheritdoc />
    public override void Create()
    {
        // SharpCoreDB creates the database automatically on first connection
        // Just ensure we can connect
        _connection.Open();
        _connection.Close();
    }

    /// <inheritdoc />
    public override async Task CreateAsync(CancellationToken cancellationToken = default)
    {
        // SharpCoreDB creates the database automatically on first connection
        // Just ensure we can connect
        await _connection.OpenAsync(cancellationToken);
        await _connection.CloseAsync();
    }

    /// <inheritdoc />
    public override void Delete()
    {
        // Get the database path from connection and delete it
        if (_connection.DbConnection is SharpCoreDBConnection sharpConnection)
        {
            var dbPath = sharpConnection.DataSource;
            if (!string.IsNullOrEmpty(dbPath) && Directory.Exists(dbPath))
            {
                Directory.Delete(dbPath, true);
            }
        }
    }

    /// <inheritdoc />
    public override Task DeleteAsync(CancellationToken cancellationToken = default)
    {
        Delete();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override bool HasTables()
    {
        try
        {
            _connection.Open();
            try
            {
                if (_connection.DbConnection is SharpCoreDBConnection sharpConnection
                    && sharpConnection.DbInstance is IMetadataProvider metadata)
                {
                    return metadata.GetTables().Count > 0;
                }

                return false;
            }
            finally
            {
                _connection.Close();
            }
        }
        catch
        {
            return false;
        }
    }

    /// <inheritdoc />
    public override async Task<bool> HasTablesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _connection.OpenAsync(cancellationToken);
            try
            {
                if (_connection.DbConnection is SharpCoreDBConnection sharpConnection
                    && sharpConnection.DbInstance is IMetadataProvider metadata)
                {
                    return metadata.GetTables().Count > 0;
                }

                return false;
            }
            finally
            {
                await _connection.CloseAsync();
            }
        }
        catch
        {
            return false;
        }
    }

    /// <inheritdoc />
    public override void CreateTables()
    {
        _connection.Open();

        try
        {
            // Create tables for each entity type in the model
            foreach (var entityType in _model.GetEntityTypes())
            {
                var tableName = entityType.GetTableName();
                if (string.IsNullOrEmpty(tableName))
                    continue;

                // Build CREATE TABLE SQL (the history table follows when the entity is temporal)
                foreach (var sql in BuildCreateTableSqls(entityType))
                {
                    // DEBUG: Log CREATE TABLE
                    try
                    {
                        SharpCoreDBDebugLog.TryAppend(CreateTableLogPath,
                            $"[{DateTime.Now:HH:mm:ss.fff}] {sql}\n");
                    }
                    catch { /* Intentionally empty */ }

                    // Execute via the connection
                    if (_connection.DbConnection is SharpCoreDBConnection sharpConnection &&
                        sharpConnection.DbInstance != null)
                    {
                        sharpConnection.DbInstance.ExecuteSQL(sql);
                    }
                }
            }
        }
        finally
        {
            _connection.Close();
        }
    }

    /// <inheritdoc />
    public override async Task CreateTablesAsync(CancellationToken cancellationToken = default)
    {
        await _connection.OpenAsync(cancellationToken);

        // DEBUG: Log connection info
        try
        {
            var path = _connection.DbConnection is SharpCoreDBConnection sc ? sc.DataSource : "unknown";
            SharpCoreDBDebugLog.TryAppend(CreateTableLogPath,
                $"[{DateTime.Now:HH:mm:ss.fff}] Creating tables for: {path}\n");
        }
        catch { /* Intentionally empty */ }

        try
        {
            // Create tables for each entity type in the model
            foreach (var entityType in _model.GetEntityTypes())
            {
                var tableName = entityType.GetTableName();
                if (string.IsNullOrEmpty(tableName))
                    continue;

                // Build CREATE TABLE SQL (the history table follows when the entity is temporal)
                foreach (var sql in BuildCreateTableSqls(entityType))
                {
                    // DEBUG: Log CREATE TABLE
                    try
                    {
                        SharpCoreDBDebugLog.TryAppend(CreateTableLogPath,
                            $"[{DateTime.Now:HH:mm:ss.fff}] {sql}\n");
                    }
                    catch { /* Intentionally empty */ }

                    // Execute via the connection
                    if (_connection.DbConnection is SharpCoreDBConnection sharpConnection &&
                        sharpConnection.DbInstance != null)
                    {
                        await sharpConnection.DbInstance.ExecuteSQLAsync(sql);
                    }
                }
            }
        }
        finally
        {
            await _connection.CloseAsync();
        }
    }

    /// <summary>
    /// The CREATE TABLE statements of one entity: the table itself and — for a temporal entity (period columns mapped
    /// with <c>HasPeriodStart()</c>/<c>HasPeriodEnd()</c>, issue #802) — its <c>&lt;table&gt;_History</c> table, which
    /// holds the closed row versions with the same column shape and no key or identity.
    /// </summary>
    private IEnumerable<string> BuildCreateTableSqls(IEntityType entityType)
    {
        yield return BuildCreateTableSql(entityType);

        if (entityType.FindAnnotation(SharpCoreDBTemporalPropertyExtensions.TemporalAnnotation)?.Value is true)
        {
            yield return BuildHistoryTableSql(entityType);
        }
    }

    private string BuildHistoryTableSql(IEntityType entityType)
    {
        var tableName = entityType.GetTableName();
        var columns = new List<string>();

        foreach (var property in entityType.GetProperties())
        {
            var columnName = property.GetColumnName();
            var columnType = GetColumnType(property);
            var collation = GetPropertyCollation(entityType, property);
            var collationClause = string.IsNullOrWhiteSpace(collation) ? "" : $" COLLATE {collation}";

            // A history row is a copy of a stored row: every value is present, so no key, identity or NOT NULL rule.
            columns.Add($"{columnName} {columnType}{collationClause}");
        }

        return $"CREATE TABLE {tableName}{SharpCoreDBTemporalPropertyExtensions.HistoryTableSuffix} ({string.Join(", ", columns)})";
    }

    private string BuildCreateTableSql(IEntityType entityType)
    {
        var tableName = entityType.GetTableName();
        var columns = new List<string>();

        foreach (var property in entityType.GetProperties())
        {
            var columnName = property.GetColumnName();
            var columnType = GetColumnType(property);
            var nullable = property.IsNullable ? "" : " NOT NULL";
            var primaryKey = property.IsPrimaryKey() ? " PRIMARY KEY" : "";
            var collation = GetPropertyCollation(entityType, property);
            var collationClause = string.IsNullOrWhiteSpace(collation) ? "" : $" COLLATE {collation}";

            // ✅ FIX: Add AUTOINCREMENT for integer primary keys with ValueGeneratedOnAdd.
            // Without this, EF Core sends Id=0 for all inserts, causing duplicate key conflicts.
            var autoIncrement = "";
            if (property.IsPrimaryKey() && property.ValueGenerated == ValueGenerated.OnAdd &&
                (property.ClrType == typeof(int) || property.ClrType == typeof(long)))
            {
                autoIncrement = " AUTO";
            }

            columns.Add($"{columnName} {columnType}{collationClause}{nullable}{primaryKey}{autoIncrement}");
        }

        return $"CREATE TABLE {tableName} ({string.Join(", ", columns)})";
    }

    private string? GetPropertyCollation(IEntityType entityType, IProperty property)
    {
        // ✅ FIX: Get collation from design-time model first (runtime model doesn't contain this)
        // Design-time model has full metadata including collation settings
        var designEntityType = entityType.ClrType != null
            ? _designTimeModel?.FindEntityType(entityType.ClrType)
            : _designTimeModel?.FindEntityType(entityType.Name);
        var designProperty = designEntityType?.FindProperty(property.Name);

        if (designProperty != null)
        {
            var designCollation = designProperty.GetCollation();
            if (!string.IsNullOrWhiteSpace(designCollation))
            {
                return designCollation;
            }
        }

        // Fallback: Try annotation directly (works for both runtime and design-time models)
        return property.FindAnnotation(RelationalAnnotationNames.Collation)?.Value as string;
    }

    private static string GetColumnType(IProperty property)
    {
        // Period columns of a temporal entity (issue #802) are stored as ISO-like text
        // ("yyyy-MM-dd HH:mm:ss.fff"): ordered comparisons work as text and EF reads them back as strings for the
        // DateTime value converter.
        if (property.FindAnnotation(SharpCoreDBTemporalPropertyExtensions.PeriodAnnotation)?.Value is not null)
        {
            return "TEXT";
        }

        var clrType = property.ClrType;
        var underlyingType = Nullable.GetUnderlyingType(clrType) ?? clrType;

        return underlyingType.Name switch
        {
            nameof(Int32) => "INTEGER",
            nameof(Int64) => "LONG",
            nameof(String) => "TEXT",
            nameof(Boolean) => "BOOLEAN",
            nameof(DateTime) => "DATETIME",
            nameof(DateTimeOffset) => "DATETIME",
            nameof(Decimal) => "DECIMAL",
            nameof(Double) => "REAL",
            nameof(Single) => "REAL",
            nameof(Guid) => "GUID",
            nameof(Byte) => "INTEGER",
            nameof(Int16) => "INTEGER",
            nameof(SByte) => "INTEGER",
            nameof(UInt16) => "INTEGER",
            nameof(UInt32) => "INTEGER",
            nameof(UInt64) => "LONG",
            nameof(Char) => "TEXT",
            _ when underlyingType == typeof(byte[]) => "BLOB",
            _ when underlyingType == typeof(TimeSpan) => "TEXT",
            _ when underlyingType == typeof(DateOnly) => "TEXT",
            _ when underlyingType == typeof(TimeOnly) => "TEXT",
            _ => "TEXT"
        };
    }
}
