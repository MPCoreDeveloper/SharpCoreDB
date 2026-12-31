using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.Internal;
using Microsoft.EntityFrameworkCore.Update;
using SharpCoreDB.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Infrastructure;

// Issue #1035: the provider's own plumbing of the experimental vector API (SCDB9105) - the opt-in warning is for the
// consumer, not for the code that implements the API.
#pragma warning disable SCDB9105

namespace SharpCoreDB.EntityFrameworkCore.Infrastructure;

/// <summary>
/// Database provider implementation for SharpCoreDB.
/// Follows the standard EF Core relational provider pattern (same as SQLite).
/// </summary>
public class SharpCoreDBDatabaseProvider : RelationalDatabase
{
    private readonly IRelationalConnection _connection;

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

    private void ExecuteUpdateEntry(IUpdateEntry entry)
    {
        if (_connection.DbConnection is not SharpCoreDBConnection conn || conn.DbInstance is null)
            return;

        // Issue #927/#929: a SaveChanges inside a multi-writer transaction must run in the connection's MVCC scope —
        // this path writes straight through DbInstance.ExecuteSQL and bypasses SharpCoreDBCommand (no scope, so the
        // INSERT autocommitted and the transaction's rollback undid nothing).
        using var mvccScope = conn.EnterMvccScope();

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

            // Issue #1082: a complex type mapped to JSON (ToJson()) is the one `json` column its document lives in
            // and has no flattened properties, so the document is written here.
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
            foreach (var prop in entry.EntityType.EnumerateFlattenedProperties().Cast<IProperty>())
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

                if (!prop.IsPrimaryKey() && prop.IsConcurrencyToken)
                    whereClauses.Add($"{col} = {FormatSqlValue(entry.GetOriginalValue(prop))}");
            }

            // Issue #1082: the JSON document of a complex type mapped with ToJson(). The whole document is rewritten
            // from the entry's current state, so a change to any member of the complex type lands in the column.
            foreach (var jsonComplexProperty in entry.EntityType.EnumerateJsonComplexProperties())
            {
                setClauses.Add(
                    $"{jsonComplexProperty.ComplexType.GetContainerColumnName()} = " +
                    FormatSqlValue(SharpCoreDBJsonColumns.Serialize(entry, jsonComplexProperty)));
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

            if (historySql is not null)
            {
                conn.DbInstance.ExecuteSQL(historySql);
            }

            conn.DbInstance.ExecuteSQL(sql);
            EnsureConcurrencyMatch(conn, entry);
        }
        else if (state == EntityState.Deleted)
        {
            var whereClauses = new List<string>();
            foreach (var prop in entry.EntityType.FindPrimaryKey()?.Properties ?? [])
            {
                // ✅ FIX: Remove quotes from column names
                whereClauses.Add($"{prop.GetColumnName()} = {FormatSqlValue(entry.GetCurrentValue(prop))}");
            }

            foreach (var prop in entry.EntityType.EnumerateFlattenedProperties().Cast<IProperty>())
            {
                if (!prop.IsPrimaryKey() && prop.IsConcurrencyToken)
                    whereClauses.Add($"{prop.GetColumnName()} = {FormatSqlValue(entry.GetOriginalValue(prop))}");
            }
            if (whereClauses.Count == 0) return;

            // ✅ FIX: Remove quotes from table name
            var sql = $"DELETE FROM {tableName} WHERE {string.Join(" AND ", whereClauses)}";

            if (isTemporal)
            {
                conn.DbInstance.ExecuteSQL(
                    BuildHistoryInsertSql(conn.DbInstance, entry, tableName, periodStart!, periodEnd!, now));
            }

            conn.DbInstance.ExecuteSQL(sql);
            EnsureConcurrencyMatch(conn, entry);
        }
    }

    private static void EnsureConcurrencyMatch(SharpCoreDBConnection conn, IUpdateEntry entry)
    {
        if (conn.DbInstance is not null && conn.DbInstance.GetLastChanges() == 0)
        {
            throw new DbUpdateConcurrencyException(
                "The database operation was expected to affect 1 row(s), but actually affected 0 row(s); " +
                "data may have been modified or deleted since entities were loaded.");
        }
    }

    private static IProperty? FindPeriodProperty(IEntityType entityType, string period) =>
        entityType.EnumerateFlattenedProperties().Cast<IProperty>()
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
        foreach (var prop in entry.EntityType.EnumerateFlattenedProperties().Cast<IProperty>())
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

        // Issue #1082: a JSON-mapped complex type's document is a column of the history table too, copied from the
        // row's original state like every other column here.
        foreach (var jsonComplexProperty in entry.EntityType.EnumerateJsonComplexProperties())
        {
            cols.Add(jsonComplexProperty.ComplexType.GetContainerColumnName()!);
            vals.Add(FormatSqlValue(SharpCoreDBJsonColumns.Serialize(entry, jsonComplexProperty, original: true)));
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
        float[] vector => FloatArrayVectorTypeMapping.FormatVector(vector),
        // Issue #944: a byte[] goes in as its hex blob literal (the engine reads X'…' beside base64 and 0x…). The
        // fallback arm formatted it with ToString() — the text "System.Byte[]" — and the INSERT refused it with
        // "Invalid value 'System.Byte[]' for data type Blob".
        byte[] blob => $"X'{Convert.ToHexString(blob)}'",
        DateTime dt => $"'{dt:O}'",
        Guid g => $"'{g}'",
        // Issue #924: the temporal types beside DateTime, written as the quoted ISO text their value converter reads
        // back. The fallback arm below formatted them with the culture's own ToString() and no quotes: a DateOnly
        // went into the VALUES tuple as 06/01/2026, which the parser evaluated as a division (0), a TimeOnly as 12:30,
        // and a DateTimeOffset as 06/01/2026 09:00:00 +00:00 — milliseconds and offset lost.
        DateTimeOffset dto => $"'{dto.UtcDateTime:O}'",
        DateOnly day => $"'{day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)}'",
        TimeOnly time => $"'{time.ToString("HH:mm:ss.fffffff", System.Globalization.CultureInfo.InvariantCulture)}'",
        TimeSpan span => $"'{span.ToString("c", System.Globalization.CultureInfo.InvariantCulture)}'",
        // Issue #948: Half has no IFormattable form, so the fallback arm wrote the current culture's text ("0,5" on a
        // comma-decimal machine split the VALUES tuple); it is a REAL and goes in as the invariant real it equals.
        // A UInt128 goes in as the zero-padded 39-digit TEXT its mapping stores, so SQL orders it like the number.
        Half half => HalfTypeMapping.FormatHalf(half),
        UInt128 number => $"'{UInt128TypeMapping.Format(number)}'",
        _ => value is IFormattable formattable
            ? formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture)
            : value.ToString()
    };
}

