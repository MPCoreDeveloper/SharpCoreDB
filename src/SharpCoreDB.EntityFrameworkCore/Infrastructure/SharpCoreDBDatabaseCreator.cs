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

        // Issue #946: the vector indexes declared with HasVectorIndex(d => d.Embedding, "HNSW").
        if (entityType.FindAnnotation(SharpCoreDBVectorIndexExtensions.VectorIndexAnnotation)?.Value is string[] vectorIndexes)
        {
            var tableName = entityType.GetTableName();
            foreach (var spec in vectorIndexes)
            {
                var parts = spec.Split('|');
                var column = entityType.FindProperty(parts[0])?.GetColumnName() ?? parts[0];
                yield return $"CREATE VECTOR INDEX IX_{tableName}_{column} ON {tableName}({column}) USING {parts[1]}";
            }
        }

        // Issue #1078: the JSON path indexes declared with HasJsonIndex(d => d.Doc, "$.Address.City") — the engine's
        // CREATE JSON INDEX … FOR ('$.path') of issue #957, the same statement the migrations generator emits.
        if (entityType.GetTableName() is { } jsonTable &&
            entityType.FindAnnotation(SharpCoreDBJsonIndexExtensions.JsonIndexAnnotation)?.Value is string[] jsonIndexes)
        {
            foreach (var spec in jsonIndexes)
            {
                var parts = spec.Split('|', 2);
                var column = entityType.FindProperty(parts[0])?.GetColumnName() ?? parts[0];
                var name = SharpCoreDBJsonIndexExtensions.IndexName(jsonTable, column, parts[1]);
                var literal = parts[1].Replace("'", "''", StringComparison.Ordinal);
                yield return $"CREATE JSON INDEX {name} ON {jsonTable}({column}) FOR ('{literal}')";
            }
        }
    }

    private string BuildHistoryTableSql(IEntityType entityType)
    {
        var tableName = entityType.GetTableName();
        var columns = new List<string>();

        foreach (var property in entityType.EnumerateFlattenedProperties().Cast<IProperty>())
        {
            var columnName = property.GetColumnName();
            var columnType = GetColumnType(property);
            var collation = GetPropertyCollation(entityType, property);
            var collationClause = string.IsNullOrWhiteSpace(collation) ? "" : $" COLLATE {collation}";

            // A history row is a copy of a stored row: every value is present, so no key, identity or NOT NULL rule.
            columns.Add($"{columnName} {columnType}{collationClause}");
        }

        foreach (var (jsonColumn, jsonColumnType, _) in JsonColumns(entityType))
        {
            columns.Add($"{jsonColumn} {jsonColumnType}");
        }

        return $"CREATE TABLE {tableName}{SharpCoreDBTemporalPropertyExtensions.HistoryTableSuffix} ({string.Join(", ", columns)})";
    }

    private string BuildCreateTableSql(IEntityType entityType)
    {
        var tableName = entityType.GetTableName();
        var columns = new List<string>();

        foreach (var property in entityType.EnumerateFlattenedProperties().Cast<IProperty>())
        {
            var columnName = property.GetColumnName();
            var columnType = GetColumnType(property);
            var nullable = property.IsColumnNullable() ? "" : " NOT NULL";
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

        foreach (var (jsonColumn, jsonColumnType, jsonIsNullable) in JsonColumns(entityType))
        {
            columns.Add($"{jsonColumn} {jsonColumnType}{(jsonIsNullable ? "" : " NOT NULL")}");
        }

        return $"CREATE TABLE {tableName} ({string.Join(", ", columns)})";
    }

    /// <summary>
    /// Issue #1082: the JSON columns of one entity — one per complex property mapped with <c>ToJson()</c>. The
    /// flattened property walk leaves the members of a JSON-mapped complex type out (they are JSON properties of this
    /// one document), so the column itself is named here: its name is the container column
    /// (<c>Contact</c>) and its type the engine's declared <c>json</c> column type of issue #957 unless the consumer
    /// configured another one.
    /// </summary>
    /// <param name="entityType">The entity whose JSON columns are wanted.</param>
    /// <returns>The column name, its store type and its nullability.</returns>
    private static IEnumerable<(string ColumnName, string ColumnType, bool IsNullable)> JsonColumns(IEntityType entityType)
    {
        foreach (var complexProperty in entityType.EnumerateJsonComplexProperties())
        {
            yield return (
                complexProperty.ComplexType.GetContainerColumnName()!,
                complexProperty.ComplexType.GetContainerColumnType() ?? SharpCoreDBJsonTypeMapping.StoreTypeName,
                complexProperty.IsNullable);
        }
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
        // Issue #1082: a property inside a structural type mapped to JSON (ToJson()) shares the one column of that
        // container — the engine's declared json column type of issue #957, which validates every write as JSON.
        if (property.DeclaringType.GetContainerColumnName() is not null)
        {
            return property.DeclaringType.GetContainerColumnType() ?? SharpCoreDBJsonTypeMapping.StoreTypeName;
        }

        // Period columns of a temporal entity (issue #802) are stored as ISO-like text
        // ("yyyy-MM-dd HH:mm:ss.fff"): ordered comparisons work as text and EF reads them back as strings for the
        // DateTime value converter.
        if (property.FindAnnotation(SharpCoreDBTemporalPropertyExtensions.PeriodAnnotation)?.Value is not null)
        {
            return "TEXT";
        }

        var clrType = property.ClrType;
        var underlyingType = Nullable.GetUnderlyingType(clrType) ?? clrType;
        if (underlyingType == typeof(float[]))
        {
            return "VECTOR"; // issue #946: a float[] property is the engine's VECTOR column
        }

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
            // Issue #948: Half is the engine's REAL, UInt128 the zero-padded 39-digit TEXT its mapping stores.
            nameof(Half) => "REAL",
            nameof(UInt128) => "TEXT",
            _ when underlyingType == typeof(byte[]) => "BLOB",
            _ when underlyingType == typeof(TimeSpan) => "TEXT",
            _ when underlyingType == typeof(DateOnly) => "TEXT",
            _ when underlyingType == typeof(TimeOnly) => "TEXT",
            _ => "TEXT"
        };
    }
}
