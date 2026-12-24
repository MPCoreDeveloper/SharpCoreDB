using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.Internal;
using Microsoft.EntityFrameworkCore.Update;
using SharpCoreDB.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace SharpCoreDB.EntityFrameworkCore.Infrastructure;

/// <summary>
/// Database provider implementation for SharpCoreDB.
/// Follows the standard EF Core relational provider pattern (same as SQLite).
/// </summary>
public class SharpCoreDBDatabaseProvider : RelationalDatabase
{
    private readonly IRelationalConnection _connection;

    private const string DmlProviderLogPath = @"D:\ef_dml_provider.log";

    public SharpCoreDBDatabaseProvider(
        DatabaseDependencies databaseDependencies,
        RelationalDatabaseDependencies relationalDatabaseDependencies,
        IRelationalConnection connection)
        : base(databaseDependencies, relationalDatabaseDependencies)
    {
        _connection = connection;
    }

    public override int SaveChanges(IList<IUpdateEntry> entries)
    {
        if (_connection.DbConnection.State != System.Data.ConnectionState.Open)
            _connection.Open();

        foreach (var entry in entries)
            ExecuteUpdateEntry(entry);

        // ✅ FIX: Only flush when NOT inside an explicit transaction.
        // Inside a transaction, defer flush so Rollback() can cancel unflushed writes.
        // After commit, the transaction's own Commit() calls Flush().
        if (_connection.DbConnection is SharpCoreDBConnection conn)
        {
            var isInTransaction = conn.DbInstance?.IsBatchUpdateActive ?? false;
            if (!isInTransaction)
            {
                conn.DbInstance?.Flush();
            }
        }

        return entries.Count;
    }

    public override async Task<int> SaveChangesAsync(IList<IUpdateEntry> entries, CancellationToken cancellationToken = default)
    {
        if (_connection.DbConnection.State != System.Data.ConnectionState.Open)
            await _connection.OpenAsync(cancellationToken);

        SharpCoreDBDebugLog.TryAppend(@"D:\sfd_batch.log", 
            $"[{DateTime.Now:HH:mm:ss.fff}] SaveChangesAsync: Processing {entries.Count} entries\n");

        foreach (var entry in entries)
            ExecuteUpdateEntry(entry);

        // ✅ FIX: Only flush when NOT inside an explicit transaction.
        // Inside a transaction, defer flush so Rollback() can cancel unflushed writes.
        // After commit, the transaction's own Commit() calls Flush().
        if (_connection.DbConnection is SharpCoreDBConnection conn)
        {
            var isInTransaction = conn.DbInstance?.IsBatchUpdateActive ?? false;
            SharpCoreDBDebugLog.TryAppend(@"D:\sfd_batch.log", 
                $"[{DateTime.Now:HH:mm:ss.fff}] SaveChangesAsync: IsInTransaction = {isInTransaction}\n");
            if (!isInTransaction)
            {
                conn.DbInstance?.Flush();
            }
        }

        return entries.Count;
    }

    private void ExecuteUpdateEntry(IUpdateEntry entry)
    {
        if (_connection.DbConnection is not SharpCoreDBConnection conn || conn.DbInstance is null)
            return;

        var tableName = entry.EntityType.GetTableName() ?? entry.EntityType.ClrType.Name;
        var state = entry.EntityState;

        // Temporal entities (issue #802): period columns are database-generated — INSERT stamps the new row's
        // open period, UPDATE/DELETE close the current version into the <table>_History table first.
        var isTemporal = entry.EntityType.FindAnnotation(SharpCoreDBTemporalPropertyExtensions.TemporalAnnotation)?.Value is true;
        var periodStart = isTemporal ? FindPeriodProperty(entry.EntityType, SharpCoreDBTemporalPropertyExtensions.PeriodStart) : null;
        var periodEnd = isTemporal ? FindPeriodProperty(entry.EntityType, SharpCoreDBTemporalPropertyExtensions.PeriodEnd) : null;
        isTemporal = isTemporal && periodStart is not null && periodEnd is not null;
        var now = DateTime.UtcNow;
        var maxPeriodEnd = new DateTime(9999, 12, 31, 23, 59, 59, DateTimeKind.Utc);

        if (state == EntityState.Added)
        {
            var cols = new List<string>();
            var vals = new List<string>();
            IProperty? skippedAutoKeyProp = null;
            var isGenerated = SharpCoreDBGeneratedColumns.Of(conn.DbInstance, tableName);

            foreach (var prop in entry.EntityType.GetProperties())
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
                if (isTemporal && prop == periodStart)
                {
                    val = FormatPeriodText(now);
                }
                else if (isTemporal && prop == periodEnd)
                {
                    val = FormatPeriodText(maxPeriodEnd);
                }

                // ✅ FIX: Remove quotes from column names - SharpCoreDB parser doesn't handle them
                cols.Add(col);
                vals.Add(FormatSqlValue(val));
            }
            if (cols.Count == 0) return;

            // ✅ FIX: Remove quotes from table name - SharpCoreDB parser doesn't handle them
            var sql = $"INSERT INTO {tableName} ({string.Join(", ", cols)}) VALUES ({string.Join(", ", vals)})";

            // DEBUG: Log INSERT SQL
            try
            {
                SharpCoreDBDebugLog.TryAppend(DmlProviderLogPath,
                    $"[{DateTime.Now:HH:mm:ss.fff}] INSERT: {sql}\n");
            }
            catch { /* Intentionally empty */ }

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
                    catch { /* Intentionally empty */ }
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
            foreach (var prop in entry.EntityType.GetProperties())
            {
                // ✅ FIX: Remove quotes from column names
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
            if (setClauses.Count == 0 || whereClauses.Count == 0) return;

            string? historySql = null;
            if (isTemporal)
            {
                historySql = BuildHistoryInsertSql(conn.DbInstance, entry, tableName, periodStart!, periodEnd!, now);
                setClauses.Add($"{periodStart!.GetColumnName()} = {FormatPeriodValue(now)}");
                setClauses.Add($"{periodEnd!.GetColumnName()} = {FormatPeriodValue(maxPeriodEnd)}");
            }

            // ✅ FIX: Remove quotes from table name
            var sql = $"UPDATE {tableName} SET {string.Join(", ", setClauses)} WHERE {string.Join(" AND ", whereClauses)}";

            // DEBUG: Log UPDATE SQL
            try
            {
                SharpCoreDBDebugLog.TryAppend(DmlProviderLogPath,
                    $"[{DateTime.Now:HH:mm:ss.fff}] UPDATE: {sql}\n");
            }
            catch { /* Intentionally empty */ }

            if (historySql is not null)
            {
                conn.DbInstance.ExecuteSQL(historySql);
            }

            conn.DbInstance.ExecuteSQL(sql);
        }
        else if (state == EntityState.Deleted)
        {
            var whereClauses = new List<string>();
            foreach (var prop in entry.EntityType.FindPrimaryKey()?.Properties ?? [])
            {
                // ✅ FIX: Remove quotes from column names
                whereClauses.Add($"{prop.GetColumnName()} = {FormatSqlValue(entry.GetCurrentValue(prop))}");
            }
            if (whereClauses.Count == 0) return;

            // ✅ FIX: Remove quotes from table name
            var sql = $"DELETE FROM {tableName} WHERE {string.Join(" AND ", whereClauses)}";

            // DEBUG: Log DELETE SQL
            try
            {
                SharpCoreDBDebugLog.TryAppend(DmlProviderLogPath,
                    $"[{DateTime.Now:HH:mm:ss.fff}] DELETE: {sql}\n");
            }
            catch { /* Intentionally empty */ }

            if (isTemporal)
            {
                conn.DbInstance.ExecuteSQL(
                    BuildHistoryInsertSql(conn.DbInstance, entry, tableName, periodStart!, periodEnd!, now));
            }

            conn.DbInstance.ExecuteSQL(sql);
        }
    }

    private static IProperty? FindPeriodProperty(IEntityType entityType, string period) =>
        entityType.GetProperties()
            .FirstOrDefault(property => string.Equals(
                property.FindAnnotation(SharpCoreDBTemporalPropertyExtensions.PeriodAnnotation)?.Value as string,
                period,
                StringComparison.Ordinal));

    /// <summary>
    /// Builds the INSERT that closes the row's current version into the history table: the original column values
    /// with the row's original <c>PeriodStart</c> and <c>PeriodEnd</c> = <paramref name="now"/>.
    /// </summary>
    private static string BuildHistoryInsertSql(
        SharpCoreDB.Interfaces.IDatabase database,
        IUpdateEntry entry,
        string tableName,
        IProperty periodStart,
        IProperty periodEnd,
        DateTime now)
    {
        var cols = new List<string>();
        var vals = new List<string>();
        foreach (var prop in entry.EntityType.GetProperties())
        {
            cols.Add(prop.GetColumnName());
            if (prop == periodStart)
            {
                var originalStart = ToUtc(entry.GetOriginalValue(prop));
                if (originalStart is not { Year: > 1 })
                {
                    // The tracked entity never carried the database-generated start (e.g. inserted through this
                    // provider in the same context): read the row's current period start from the table.
                    originalStart = ReadCurrentPeriodStart(database, entry, tableName, prop);
                }

                vals.Add(FormatPeriodValue(originalStart is { Year: > 1 } start ? start : now));
            }
            else if (prop == periodEnd)
            {
                vals.Add(FormatPeriodValue(now));
            }
            else
            {
                vals.Add(FormatSqlValue(entry.GetOriginalValue(prop)));
            }
        }

        return $"INSERT INTO {tableName}{SharpCoreDBTemporalPropertyExtensions.HistoryTableSuffix} " +
            $"({string.Join(", ", cols)}) VALUES ({string.Join(", ", vals)})";
    }

    /// <summary>
    /// Reads the stored <c>PeriodStart</c> of the row the entry refers to, keyed by the original primary-key values.
    /// </summary>
    private static DateTime? ReadCurrentPeriodStart(
        SharpCoreDB.Interfaces.IDatabase database, IUpdateEntry entry, string tableName, IProperty periodStart)
    {
        var whereClauses = new List<string>();
        foreach (var key in entry.EntityType.FindPrimaryKey()?.Properties ?? [])
        {
            whereClauses.Add($"{key.GetColumnName()} = {FormatSqlValue(entry.GetOriginalValue(key))}");
        }

        if (whereClauses.Count == 0)
        {
            return null;
        }

        var sql = $"SELECT {periodStart.GetColumnName()} FROM {tableName} WHERE {string.Join(" AND ", whereClauses)}";
        try
        {
            var rows = database.ExecuteQuery(sql);
            if (rows.Count == 0 || rows[0].Count == 0)
            {
                return null;
            }

            return ToUtc(rows[0].Values.First());
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static DateTime? ToUtc(object? value) => value switch
    {
        DateTime dt => DateTime.SpecifyKind(dt, dt.Kind == DateTimeKind.Unspecified ? DateTimeKind.Utc : dt.Kind).ToUniversalTime(),
        DateTimeOffset dto => dto.UtcDateTime,
        // Period columns are TEXT: a raw ExecuteQuery returns the stored round-trip ISO-8601 text verbatim.
        string text when DateTime.TryParse(
            text,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.RoundtripKind,
            out var parsed) => DateTime.SpecifyKind(
                parsed,
                parsed.Kind == DateTimeKind.Unspecified ? DateTimeKind.Utc : parsed.Kind).ToUniversalTime(),
        _ => null,
    };

    /// <summary>
    /// Formats a UTC period timestamp as the round-trip ISO-8601 text the model's DateTime value converter reads
    /// and writes. Period columns are TEXT, so the literal is stored verbatim and the lexical order of the stored
    /// values matches the time order (<c>9999-12-31T23:59:59.0000000Z</c> sorts last).
    /// </summary>
    private static string FormatPeriodText(DateTime utc) =>
        utc.ToUniversalTime().ToString("o", System.Globalization.CultureInfo.InvariantCulture);

    private static string FormatPeriodValue(DateTime utc) => $"'{FormatPeriodText(utc)}'";



    private static bool IsDefaultValue(object? value, Type type)
    {
        if (value is null) return true;
        if (type == typeof(int) || type == typeof(long))
            return Convert.ToInt64(value) <= 0;
        if (type == typeof(Guid)) return (Guid)value == Guid.Empty;
        return false;
    }

    // internal (not private) so SqlValueFormattingTests can pin the literal contract for both copies of this
    // switch: SharpCoreDBRelationalDatabase carries the same formatter and no code path reaches that class, so a
    // culture bug fixed in one copy only would sit unnoticed in the other.
    internal static string FormatSqlValue(object? value) => value switch
    {
        null => "NULL",
        bool b => b ? "1" : "0",
        string s => $"'{s.Replace("'", "''")}'",
        DateTime dt => $"'{dt:O}'",
        Guid g => $"'{g}'",
        _ => value is IFormattable formattable
            ? formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture)
            : value.ToString()
    };
}

