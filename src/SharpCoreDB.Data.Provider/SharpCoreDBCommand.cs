using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Services;

namespace SharpCoreDB.Data.Provider;

/// <summary>
/// Represents a SQL command to execute against a SharpCoreDB database.
/// Modern C# 15 implementation with pattern matching and improved null handling.
/// </summary>
public sealed class SharpCoreDBCommand : DbCommand
{
    private int _commandTimeout = 30;
    private readonly SharpCoreDBParameterCollection _parameters;

    /// <summary>
    /// Initializes a new instance of the <see cref="SharpCoreDBCommand"/> class.
    /// </summary>
    public SharpCoreDBCommand()
    {
        _parameters = [];
        CommandType = CommandType.Text;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SharpCoreDBCommand"/> class with command text.
    /// </summary>
    public SharpCoreDBCommand(string commandText) : this()
    {
        CommandText = commandText;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SharpCoreDBCommand"/> class with command text and connection.
    /// </summary>
    public SharpCoreDBCommand(string commandText, SharpCoreDBConnection connection) : this(commandText)
    {
        Connection = connection;
    }

    /// <summary>
    /// Gets or sets the SQL command text.
    /// </summary>
    [AllowNull]
    public override string CommandText { get; set; }

    /// <summary>
    /// Gets or sets the command timeout in seconds.
    /// </summary>
    public override int CommandTimeout
    {
        get => _commandTimeout;
        set => _commandTimeout = value >= 0 ? value : throw new ArgumentException("Timeout must be non-negative.");
    }

    /// <summary>
    /// Gets or sets the command type. Only CommandType.Text is supported.
    /// </summary>
    public override CommandType CommandType { get; set; }

    /// <summary>
    /// Gets or sets how command results are applied to the DataRow.
    /// </summary>
    public override UpdateRowSource UpdatedRowSource { get; set; }

    /// <summary>
    /// Gets or sets the connection used by this command.
    /// </summary>
    protected override DbConnection? DbConnection
    {
        get => Connection;
        set => Connection = (SharpCoreDBConnection?)value;
    }

    /// <summary>
    /// Gets or sets the connection used by this command (typed).
    /// </summary>
    public new SharpCoreDBConnection? Connection { get; set; }

    /// <summary>
    /// Gets the parameter collection.
    /// </summary>
    protected override DbParameterCollection DbParameterCollection => _parameters;

    /// <summary>
    /// Gets the parameter collection (typed).
    /// </summary>
    public new SharpCoreDBParameterCollection Parameters => _parameters;

    /// <summary>
    /// Gets or sets the transaction for this command.
    /// </summary>
    protected override DbTransaction? DbTransaction
    {
        get => Transaction;
        set => Transaction = (SharpCoreDBTransaction?)value;
    }

    /// <summary>
    /// Gets or sets the transaction for this command (typed).
    /// </summary>
    public new SharpCoreDBTransaction? Transaction { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the command is design-time visible.
    /// </summary>
    public override bool DesignTimeVisible { get; set; }

    /// <summary>
    /// Cancels the command execution. Not supported.
    /// </summary>
    public override void Cancel()
    {
        // SharpCoreDB doesn't support cancellation
    }

    /// <summary>
    /// Prepares the command for execution.
    /// </summary>
    public override void Prepare()
    {
        // SharpCoreDB handles optimization internally
    }

    /// <summary>
    /// Executes a SQL statement and returns the number of rows affected.
    /// </summary>
    public override int ExecuteNonQuery()
    {
        ValidateCommand();

        try
        {
            var db = Connection.DbInstance;
            var parameters = BuildParameterDictionary();

            if (parameters.Count > 0)
                db.ExecuteSQL(CommandText, parameters);
            else
                db.ExecuteSQL(CommandText);

            // ? CRITICAL FIX: Flush data after non-query commands to ensure persistence!
            // Without this, INSERT/UPDATE/DELETE data only lives in memory until connection close.
            if (IsWriteStatement(CommandText))
            {
                db.Flush();
            }

            // ✅ Issue #340: return the real affected-row count (SQLite changes() parity).
            // For INSERT/UPDATE/DELETE this is the number of rows written/changed; for DDL
            // it is 0. Previously the provider always returned -1 / 1, breaking callers that
            // depend on ExecuteNonQuery's return value (e.g. EF Core SaveChanges).
            return db.GetLastChanges();
        }
        catch (Exception ex)
        {
            // A refused write is the one command failure a host branches on (issue #676 item 5): it means the connection
            // was opened read-only, not that the statement was wrong.
            if (ex is ReadOnlyDatabaseException readOnly)
            {
                throw new SharpCoreDBException(readOnly.Message, SharpCoreDBErrorCode.ReadOnlyViolation, readOnly);
            }

            throw new SharpCoreDBException("Error executing non-query command.", ex);
        }
    }

    /// <summary>
    /// Executes a SQL statement and returns a data reader.
    /// </summary>
    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior)
    {
        ValidateCommand();

        try
        {
            var db = Connection.DbInstance;
            var parameters = BuildParameterDictionary();

            // 🔧 FIX: Intercept SQLite system table queries and redirect to IMetadataProvider
            // v2: span-based check avoids a per-call ToUpperInvariant() allocation; the
            // uppercase string is only materialized for the rare sqlite_master path.
            var commandSpan = CommandText.AsSpan();
            if (commandSpan.Contains("SQLITE_MASTER", StringComparison.OrdinalIgnoreCase) ||
                commandSpan.Contains("SQLITE_SCHEMA", StringComparison.OrdinalIgnoreCase))
            {
                return ExecuteSystemTableQuery(CommandText.ToUpperInvariant().Trim(), behavior);
            }

            List<Dictionary<string, object>> results;
            if (parameters.Count > 0)
                results = db.ExecuteQuery(CommandText, parameters);
            else
                results = db.ExecuteQuery(CommandText);

            var optionalProjection = IsOptionalProjectionQuery(CommandText);
            return new SharpCoreDBDataReader(results, behavior, optionalProjection);
        }
        catch (Exception ex)
        {
            throw new SharpCoreDBException("Error executing data reader command.", ex);
        }
    }

    private static bool IsOptionalProjectionQuery(string sql)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sql);

        // v2 fast path: the OPTIONALLY keyword is what makes a projection optional, so a cheap
        // text scan avoids a full SQL parse on every ExecuteReader call. When the keyword is
        // present we still run the full parse to preserve exact semantics.
        if (!sql.Contains("OPTIONALLY", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            var ast = SqlParser.ParseWithEnhancedParser(sql);
            return ast is SelectNode selectNode && selectNode.IsOptionalProjection;
        }
        catch (InvalidOperationException)
        {
            return sql.Contains("OPTIONALLY", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// Determines whether a SQL statement is a write statement (INSERT/UPDATE/DELETE)
    /// without allocating an upper-cased copy of the command text.
    /// </summary>
    private static bool IsWriteStatement(string sql)
    {
        var span = sql.AsSpan().TrimStart();
        return span.StartsWith("INSERT", StringComparison.OrdinalIgnoreCase) ||
               span.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase) ||
               span.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Executes queries against SQLite system tables (sqlite_master) by redirecting to IMetadataProvider.
    /// </summary>
    private DbDataReader ExecuteSystemTableQuery(string commandTextUpper, CommandBehavior behavior)
    {
#if DEBUG
        System.Diagnostics.Debug.WriteLine($"[ExecuteSystemTableQuery] Query: {CommandText}");
        System.Diagnostics.Debug.WriteLine($"[ExecuteSystemTableQuery] Command (upper): {commandTextUpper}");
#endif
        
        try
        {
            var db = Connection.DbInstance;
            
            // Check if this is a table list query
            if (commandTextUpper.Contains("SELECT") && commandTextUpper.Contains("NAME"))
            {
#if DEBUG
                System.Diagnostics.Debug.WriteLine($"[ExecuteSystemTableQuery] Detected table list query");
                System.Diagnostics.Debug.WriteLine($"[ExecuteSystemTableQuery] Database type: {db.GetType().Name}");
#endif

                var tables = db.GetTables();

#if DEBUG
                System.Diagnostics.Debug.WriteLine($"[ExecuteSystemTableQuery] GetTables() returned {tables?.Count ?? 0} tables");
#endif

                var results = new List<Dictionary<string, object>>();

                if (tables != null && tables.Count > 0)
                {
                    foreach (var table in tables)
                    {
#if DEBUG
                        System.Diagnostics.Debug.WriteLine($"[ExecuteSystemTableQuery] Table: {table.Name}, Type: {table.Type}");
#endif
                        results.Add(new Dictionary<string, object>
                        {
                            ["name"] = table.Name ?? string.Empty,
                            ["type"] = table.Type ?? "TABLE"
                        });
                    }
                }

#if DEBUG
                System.Diagnostics.Debug.WriteLine($"[ExecuteSystemTableQuery] Returning {results.Count} rows");
#endif

                return new SharpCoreDBDataReader(results, behavior);
            }

            // Check if this is a column list query (pragma_table_info or similar)
            if (commandTextUpper.Contains("PRAGMA") || commandTextUpper.Contains("TABLE_INFO"))
            {
                var tableName = ExtractTableNameFromPragma(CommandText);

                if (!string.IsNullOrEmpty(tableName))
                {
                    var columns = db.GetColumns(tableName);

                    var results = new List<Dictionary<string, object>>();
                    foreach (var column in columns)
                    {
                        results.Add(new Dictionary<string, object>
                        {
                            ["cid"] = column.Ordinal,
                            ["name"] = column.Name,
                            ["type"] = column.DataType,
                            ["notnull"] = !column.IsNullable ? 1 : 0,
                            ["dflt_value"] = DBNull.Value,
                            ["pk"] = 0
                        });
                    }

                    return new SharpCoreDBDataReader(results, behavior);
                }
            }
            
            // Fallback: Return empty result set for unsupported system queries
            // This is valid - don't throw an exception
            return new SharpCoreDBDataReader([], behavior);
        }
        catch (Exception ex)
        {
            // Log the error but return empty result set instead of crashing
            System.Diagnostics.Debug.WriteLine($"[SharpCoreDB] System table query failed: {ex.Message}");
            return new SharpCoreDBDataReader([], behavior);
        }
    }

    /// <summary>
    /// Extracts table name from PRAGMA table_info() or similar queries.
    /// </summary>
    private static string? ExtractTableNameFromPragma(string sql)
    {
        try
        {
            // Simple regex to extract table name from PRAGMA table_info('tablename')
            var match = System.Text.RegularExpressions.Regex.Match(
                sql, 
                @"table_info\s*\(\s*['""]?(\w+)['""]?\s*\)", 
                System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
            
            if (match.Success && match.Groups.Count > 1)
            {
                return match.Groups[1].Value;
            }
            
            // Try to extract from SELECT * FROM pragma_table_info('tablename')
            match = System.Text.RegularExpressions.Regex.Match(
                sql,
                @"pragma_table_info\s*\(\s*['""]?(\w+)['""]?\s*\)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
            
            if (match.Success && match.Groups.Count > 1)
            {
                return match.Groups[1].Value;
            }
        }
        catch
        {
            // Ignore parsing errors
        }
        
        return null;
    }

    /// <summary>
    /// Executes a SQL statement and returns the first column of the first row.
    /// </summary>
    public override object? ExecuteScalar()
    {
        ValidateCommand();

        try
        {
            var db = Connection.DbInstance;
            var parameters = BuildParameterDictionary();

            List<Dictionary<string, object>> results;
            if (parameters.Count > 0)
                results = db.ExecuteQuery(CommandText, parameters);
            else
                results = db.ExecuteQuery(CommandText);

            if (results.Count == 0)
                return null;

            var firstRow = results[0];
            if (firstRow.Count == 0)
                return null;

            return firstRow.Values.First();
        }
        catch (Exception ex)
        {
            throw new SharpCoreDBException("Error executing scalar command.", ex);
        }
    }

    /// <summary>
    /// Asynchronously executes a SQL statement and returns the number of rows affected.
    /// </summary>
    public override async Task<int> ExecuteNonQueryAsync(CancellationToken cancellationToken)
    {
        ValidateCommand();

        try
        {
            var db = Connection.DbInstance;
            var parameters = BuildParameterDictionary();

            if (parameters.Count > 0)
                await db.ExecuteSQLAsync(CommandText, parameters, cancellationToken);
            else
                await db.ExecuteSQLAsync(CommandText, cancellationToken);

            // ? CRITICAL FIX: Flush data after non-query commands to ensure persistence!
            // Without this, INSERT/UPDATE/DELETE data only lives in memory until connection close.
            // This is essential for data durability - we want data on disk IMMEDIATELY.
            if (IsWriteStatement(CommandText))
            {
                db.Flush();
            }

            // ✅ Issue #340: return the real affected-row count (SQLite changes() parity).
            return db.GetLastChanges();
        }
        catch (Exception ex)
        {
            throw new SharpCoreDBException("Error executing non-query command asynchronously.", ex);
        }
    }

    /// <summary>
    /// Asynchronously executes a SQL statement and returns the first column of the first row.
    /// </summary>
    public override async Task<object?> ExecuteScalarAsync(CancellationToken cancellationToken)
    {
        ValidateCommand();

        try
        {
            var db = Connection.DbInstance;
            var parameters = BuildParameterDictionary();

            // ExecuteQuery doesn't have async version, so use Task.Run
            List<Dictionary<string, object>> results = await Task.Run(() =>
            {
                if (parameters.Count > 0)
                    return db.ExecuteQuery(CommandText, parameters);
                else
                    return db.ExecuteQuery(CommandText);
            }, cancellationToken);

            if (results.Count == 0)
                return null;

            var firstRow = results[0];
            if (firstRow.Count == 0)
                return null;

            return firstRow.Values.First();
        }
        catch (Exception ex)
        {
            throw new SharpCoreDBException("Error executing scalar command asynchronously.", ex);
        }
    }

    /// <summary>
    /// Asynchronously executes a SQL statement and returns a data reader.
    /// </summary>
    protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken)
    {
        ValidateCommand();

        try
        {
            var db = Connection.DbInstance;
            var parameters = BuildParameterDictionary();

            // ? FIX: Intercept SQLite system table queries and redirect to IMetadataProvider
            // v2: span-based check avoids a per-call ToUpperInvariant() allocation.
            var commandSpan = CommandText.AsSpan();
            if (commandSpan.Contains("SQLITE_MASTER", StringComparison.OrdinalIgnoreCase) ||
                commandSpan.Contains("SQLITE_SCHEMA", StringComparison.OrdinalIgnoreCase))
            {
                return ExecuteSystemTableQuery(CommandText.ToUpperInvariant().Trim(), behavior);
            }

            // ExecuteQuery doesn't have async version, so use Task.Run
            var results = await Task.Run(() =>
            {
                if (parameters.Count > 0)
                    return db.ExecuteQuery(CommandText, parameters);
                else
                    return db.ExecuteQuery(CommandText);
            }, cancellationToken);

            return new SharpCoreDBDataReader(results, behavior);
        }
        catch (Exception ex)
        {
            throw new SharpCoreDBException("Error executing data reader command asynchronously.", ex);
        }
    }

    /// <summary>
    /// Creates a new parameter.
    /// </summary>
    protected override DbParameter CreateDbParameter()
    {
        return new SharpCoreDBParameter();
    }

    /// <summary>
    /// Executes the command and returns a typed <see cref="SharpCoreDBDataReader"/>.
    /// </summary>
    /// <returns>A data reader for iterating over the results.</returns>
    public new SharpCoreDBDataReader ExecuteReader()
    {
        return (SharpCoreDBDataReader)ExecuteDbDataReader(CommandBehavior.Default);
    }

    /// <summary>
    /// Executes the command with the specified behavior and returns a typed <see cref="SharpCoreDBDataReader"/>.
    /// </summary>
    /// <param name="behavior">The command behavior.</param>
    /// <returns>A data reader for iterating over the results.</returns>
    public new SharpCoreDBDataReader ExecuteReader(CommandBehavior behavior)
    {
        return (SharpCoreDBDataReader)ExecuteDbDataReader(behavior);
    }

    /// <summary>
    /// Asynchronously executes the command and returns a typed <see cref="SharpCoreDBDataReader"/>.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task containing the data reader.</returns>
    public new async Task<SharpCoreDBDataReader> ExecuteReaderAsync(CancellationToken cancellationToken = default)
    {
        return (SharpCoreDBDataReader)await ExecuteDbDataReaderAsync(CommandBehavior.Default, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronously executes the command with the specified behavior and returns a typed <see cref="SharpCoreDBDataReader"/>.
    /// </summary>
    /// <param name="behavior">The command behavior.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task containing the data reader.</returns>
    public new async Task<SharpCoreDBDataReader> ExecuteReaderAsync(CommandBehavior behavior, CancellationToken cancellationToken = default)
    {
        return (SharpCoreDBDataReader)await ExecuteDbDataReaderAsync(behavior, cancellationToken).ConfigureAwait(false);
    }

    private void ValidateCommand()
    {
        if (Connection is null)
            throw new InvalidOperationException("Connection property has not been initialized.");

        if (Connection.State != ConnectionState.Open)
            throw new InvalidOperationException($"Connection must be Open. Current state: {Connection.State}");

        if (string.IsNullOrWhiteSpace(CommandText))
            throw new InvalidOperationException("CommandText property has not been initialized.");

        if (CommandType != CommandType.Text)
            throw new NotSupportedException($"CommandType {CommandType} is not supported. Only CommandType.Text is supported.");
    }

    private Dictionary<string, object?> BuildParameterDictionary()
    {
        var dict = new Dictionary<string, object?>();
        foreach (var p in _parameters.Cast<SharpCoreDBParameter>())
        {
            var name = p.ParameterName?.TrimStart('@') ?? string.Empty;
            var value = p.Value;

            // Normalize Guid to canonical string for reliable round-tripping,
            // especially when used as foreign keys. Matches the handling in the
            // EF Core command for consistency across the stack.
            value = value switch
            {
                Guid g => g.ToString("D"),
                _ => value
            };

            dict[name] = value;
        }
        return dict;
    }

    /// <summary>
    /// Disposes the command.
    /// </summary>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _parameters?.Clear();
        }
        base.Dispose(disposing);
    }
}

