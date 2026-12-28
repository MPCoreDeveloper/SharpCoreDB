using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Update;
using SharpCoreDB.EntityFrameworkCore.Storage;

// Issue #1035: the provider's own plumbing of the experimental vector API (SCDB9105) - the opt-in warning is for the
// consumer, not for the code that implements the API.
#pragma warning disable SCDB9105

namespace SharpCoreDB.EntityFrameworkCore.Infrastructure;

/// <summary>
/// The actual database implementation for SharpCoreDB.
/// Contains SaveChanges logic, key propagation, and DML execution.
/// Follows the same pattern as SqliteRelationalDatabase / RelationalDatabase.
/// </summary>
public class SharpCoreDBRelationalDatabase : RelationalDatabase
{
    private readonly IRelationalConnection _connection;

    public SharpCoreDBRelationalDatabase(
        DatabaseDependencies dependencies,
        RelationalDatabaseDependencies relationalDependencies,
        IRelationalConnection connection)
        : base(dependencies, relationalDependencies)
    {
        _connection = connection;
    }

    public override int SaveChanges(IList<IUpdateEntry> entries)
    {
        if (_connection.DbConnection.State != System.Data.ConnectionState.Open)
            _connection.Open();

        foreach (var entry in entries)
            ExecuteUpdateEntry(entry);

        if (_connection.DbConnection is SharpCoreDBConnection c && !(c.DbInstance?.IsBatchUpdateActive ?? false))
            c.DbInstance?.Flush();

        return entries.Count;
    }

    public override async Task<int> SaveChangesAsync(IList<IUpdateEntry> entries, CancellationToken cancellationToken = default)
    {
        if (_connection.DbConnection.State != System.Data.ConnectionState.Open)
            await _connection.OpenAsync(cancellationToken);

        foreach (var entry in entries)
            ExecuteUpdateEntry(entry);

        if (_connection.DbConnection is SharpCoreDBConnection c && !(c.DbInstance?.IsBatchUpdateActive ?? false))
            c.DbInstance?.Flush();

        return entries.Count;
    }

    private void ExecuteUpdateEntry(IUpdateEntry entry)
    {
        if (_connection.DbConnection is not SharpCoreDBConnection conn || conn.DbInstance is null)
            return;

        var tableName = entry.EntityType.GetTableName() ?? entry.EntityType.ClrType.Name;
        var state = entry.EntityState;

        if (state == EntityState.Added)
        {
            var cols = new List<string>();
            var vals = new List<string>();
            IProperty? skippedAutoKeyProp = null;
            var isGenerated = SharpCoreDBGeneratedColumns.Of(conn.DbInstance, tableName);

            foreach (var prop in entry.EntityType.EnumerateFlattenedProperties().Cast<IProperty>())
            {
                var col = prop.GetColumnName();
                if (isGenerated(col))
                {
                    continue; // a computed column: the database computes it and refuses a value for it
                }

                if (prop.ValueGenerated == ValueGenerated.OnAdd &&
                    prop.IsPrimaryKey() &&
                    IsDefaultValue(entry.GetCurrentValue(prop), prop.ClrType))
                {
                    skippedAutoKeyProp = prop;
                    continue;
                }
                var val = entry.GetCurrentValue(prop);
                // ✅ FIX: Remove quotes from column names - SharpCoreDB parser doesn't handle them
                cols.Add(col);
                vals.Add(FormatSqlValue(val));
            }

            // Issue #1082: the JSON document of a complex type mapped with ToJson() — this path has no flattened
            // property for it, so the column is written from the complex property itself.
            foreach (var jsonComplexProperty in entry.EntityType.EnumerateJsonComplexProperties())
            {
                cols.Add(jsonComplexProperty.ComplexType.GetContainerColumnName()!);
                vals.Add(FormatSqlValue(SharpCoreDBJsonColumns.Serialize(entry, jsonComplexProperty)));
            }

            if (cols.Count == 0) return;

            // ✅ FIX: Remove quotes from table name - SharpCoreDB parser doesn't handle them
            var sql = $"INSERT INTO {tableName} ({string.Join(", ", cols)}) VALUES ({string.Join(", ", vals)})";

            conn.DbInstance.ExecuteSQL(sql);

            if (skippedAutoKeyProp != null)
            {
                var rowId = conn.DbInstance.GetLastInsertRowId();

                if (rowId <= 0)
                {
                    try
                    {
                        var rows = conn.DbInstance.ExecuteQuery("SELECT last_insert_rowid() AS rowid");
                        if (rows.Count > 0 && rows[0].TryGetValue("rowid", out var val) && val != null)
                            rowId = Convert.ToInt64(val);
                    }
                    catch
                    {
                        // Intentionally empty: best-effort last-insert-rowid lookup.
                    }
                }

                if (rowId > 0)
                    entry.SetStoreGeneratedValue(skippedAutoKeyProp, Convert.ChangeType(rowId, skippedAutoKeyProp.ClrType));
            }
        }
        else if (state == EntityState.Modified)
        {
            var setClauses = new List<string>();
            var whereClauses = new List<string>();
            var isGeneratedColumn = SharpCoreDBGeneratedColumns.Of(conn.DbInstance, tableName);
            foreach (var prop in entry.EntityType.EnumerateFlattenedProperties().Cast<IProperty>())
            {
                // ✅ FIX: Remove quotes from column names - SharpCoreDB parser doesn't handle them
                var col = prop.GetColumnName();
                if (isGeneratedColumn(col))
                {
                    continue; // a computed column is never assigned: the database recomputes it from the row
                }

                if (prop.IsPrimaryKey())
                    whereClauses.Add($"{col} = {FormatSqlValue(entry.GetCurrentValue(prop))}");
                else if (entry.IsModified(prop))
                    setClauses.Add($"{col} = {FormatSqlValue(entry.GetCurrentValue(prop))}");
            }

            // Issue #1082: the JSON document of a complex type mapped with ToJson().
            foreach (var jsonComplexProperty in entry.EntityType.EnumerateJsonComplexProperties())
            {
                setClauses.Add(
                    $"{jsonComplexProperty.ComplexType.GetContainerColumnName()} = " +
                    FormatSqlValue(SharpCoreDBJsonColumns.Serialize(entry, jsonComplexProperty)));
            }

            if (setClauses.Count == 0 || whereClauses.Count == 0) return;

            // ✅ FIX: Remove quotes from table name - SharpCoreDB parser doesn't handle them
            var sql = $"UPDATE {tableName} SET {string.Join(", ", setClauses)} WHERE {string.Join(" AND ", whereClauses)}";

            conn.DbInstance.ExecuteSQL(sql);
        }
        else if (state == EntityState.Deleted)
        {
            var whereClauses = new List<string>();
            foreach (var prop in entry.EntityType.FindPrimaryKey()?.Properties ?? [])
            {
                // ✅ FIX: Remove quotes from column names - SharpCoreDB parser doesn't handle them
                var colName = prop.GetColumnName();
                whereClauses.Add($"{colName} = {FormatSqlValue(entry.GetCurrentValue(prop))}");
            }
            if (whereClauses.Count == 0) return;

            // ✅ FIX: Remove quotes from table name - SharpCoreDB parser doesn't handle them
            var sql = $"DELETE FROM {tableName} WHERE {string.Join(" AND ", whereClauses)}";

            conn.DbInstance.ExecuteSQL(sql);
        }
    }

    private static bool IsDefaultValue(object? value, Type type)
    {
        if (value is null) return true;
        if (type == typeof(int) || type == typeof(long))
            return Convert.ToInt64(value) <= 0;
        if (type == typeof(Guid)) return (Guid)value == Guid.Empty;
        return false;
    }

    // internal (not private) so SqlValueFormattingTests pins this copy of the formatter too: nothing in the
    // repository instantiates this class, so without the test the identical switch in SharpCoreDBDatabaseProvider
    // is the only one a suite would ever execute.
    internal static string FormatSqlValue(object? value) => value switch
    {
        null => "NULL",
        bool b => b ? "1" : "0",
        string s => $"'{s.Replace("'", "''")}'",
        float[] vector => FloatArrayVectorTypeMapping.FormatVector(vector),
        DateTime dt => $"'{dt:O}'",
        Guid g => $"'{g}'",
        // Issue #924: the temporal types beside DateTime, written as the quoted ISO text their value converter reads
        // back — see the same arm in SharpCoreDBDatabaseProvider.FormatSqlValue.
        DateTimeOffset dto => $"'{dto.UtcDateTime:O}'",
        DateOnly day => $"'{day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)}'",
        TimeOnly time => $"'{time.ToString("HH:mm:ss.fffffff", System.Globalization.CultureInfo.InvariantCulture)}'",
        TimeSpan span => $"'{span.ToString("c", System.Globalization.CultureInfo.InvariantCulture)}'",
        // Issue #948: the Half and UInt128 arms — see the same two in SharpCoreDBDatabaseProvider.FormatSqlValue.
        Half half => HalfTypeMapping.FormatHalf(half),
        UInt128 number => $"'{UInt128TypeMapping.Format(number)}'",
        _ => value is IFormattable formattable
            ? formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture)
            : value.ToString()
    };
}
