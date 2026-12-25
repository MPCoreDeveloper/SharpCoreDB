using System.Data.Common;
using SharpCoreDB;

namespace SharpCoreDB.Data.Provider;

/// <summary>
/// Connection string builder for SharpCoreDB.
/// Supported properties: Path (Data Source), Password, ReadOnly, Cache, Dialect, SqliteRowIdMode and ConcurrencyMode.
/// </summary>
public sealed class SharpCoreDBConnectionStringBuilder : DbConnectionStringBuilder
{
    private const string PathKey = "Path";
    private const string PasswordKey = "Password";
    private const string DataSourceKey = "Data Source";
    private const string ReadOnlyKey = "ReadOnly";
    private const string CacheKey = "Cache";
    private const string DialectKey = "Dialect";
    private const string SqliteRowIdModeKey = "SqliteRowIdMode";
    private const string ConcurrencyModeKey = "ConcurrencyMode";

    /// <summary>
    /// Gets or sets the database file path.
    /// </summary>
    public string? Path
    {
        get
        {
            if (ContainsKey(PathKey))
                return this[PathKey]?.ToString();
            if (ContainsKey(DataSourceKey))
                return this[DataSourceKey]?.ToString();
            return null;
        }
        set => this[PathKey] = value;
    }

    /// <summary>
    /// Gets or sets the master password for the database.
    /// </summary>
    public string? Password
    {
        get => ContainsKey(PasswordKey) ? this[PasswordKey]?.ToString() : null;
        set => this[PasswordKey] = value;
    }

    /// <summary>
    /// Gets or sets the data source (alias for Path).
    /// </summary>
    public string? DataSource
    {
        get => Path;
        set => Path = value;
    }

    /// <summary>
    /// Gets or sets a value indicating whether the database should be opened in read-only mode.
    /// </summary>
    public bool ReadOnly
    {
        get => ContainsKey(ReadOnlyKey) && bool.TryParse(this[ReadOnlyKey]?.ToString(), out var ro) && ro;
        set => this[ReadOnlyKey] = value;
    }

    /// <summary>
    /// Gets or sets the cache mode (Shared or Private).
    /// </summary>
    public string Cache
    {
        get => ContainsKey(CacheKey) ? this[CacheKey]?.ToString() ?? "Private" : "Private";
        set => this[CacheKey] = value;
    }

    /// <summary>
    /// Gets or sets the SQL dialect profile (spec 010). Default: <see cref="SqlDialectKind.Native"/>.
    /// Accepted values: Native, Sqlite, Postgres (aliases postgresql/pgsql), TSql (aliases sqlserver/mssql).
    /// </summary>
    public SqlDialectKind Dialect
    {
        get => ParseDialect(this.GetOption(DialectKey, "Sql Dialect", "SqlDialect"));
        set => this[DialectKey] = value.ToString();
    }

    /// <summary>
    /// Gets or sets the SQLite rowid compatibility mode for keyless tables (spec 010).
    /// Default: <see cref="SqliteRowIdMode.NativeUlid"/>; accepted values: NativeUlid, VirtualInteger.
    /// </summary>
    public SqliteRowIdMode SqliteRowIdMode
    {
        get => ParseRowIdMode(this.GetOption(SqliteRowIdModeKey, "RowIdMode", "Sqlite RowId Mode"));
        set => this[SqliteRowIdModeKey] = value.ToString();
    }

    /// <summary>
    /// Gets or sets how the database admits writer transactions (requirement R-CW, SharpCoreDB 2.3.18).
    /// Default: <see cref="SharpCoreDB.ConcurrencyMode.SingleWriter"/>; accepted values: SingleWriter
    /// (aliases single, default) and MultiWriter (alias multi). <see cref="SharpCoreDB.ConcurrencyMode.MultiWriter"/>
    /// puts the database's tables on the MVCC row store with overlapping writers — directory layout only, so a
    /// single-file <c>.scdb</c> path refuses the mode.
    /// </summary>
    public ConcurrencyMode ConcurrencyMode
    {
        get => ParseConcurrencyMode(this.GetOption(ConcurrencyModeKey, "Concurrency", "Concurrency Mode"));
        set => this[ConcurrencyModeKey] = value.ToString();
    }

    private string? GetOption(params string[] keys)
    {
        foreach (var key in keys)
        {
            if (ContainsKey(key) && this[key] is { } value)
            {
                var text = value.ToString();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }
        }

        return null;
    }

    private static SqlDialectKind ParseDialect(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return SqlDialectKind.Native;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "native" or "sharpcoredb" or "sharpcore" => SqlDialectKind.Native,
            "sqlite" => SqlDialectKind.Sqlite,
            "postgres" or "postgresql" or "pgsql" => SqlDialectKind.Postgres,
            "tsql" or "sqlserver" or "sql server" or "mssql" => SqlDialectKind.TSql,
            _ => throw new ArgumentException(
                $"Unknown Dialect '{value}'. Supported values: Native, Sqlite, Postgres, TSql."),
        };
    }

    private static SqliteRowIdMode ParseRowIdMode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return SqliteRowIdMode.NativeUlid;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "nativeulid" or "native" or "ulid" => SqliteRowIdMode.NativeUlid,
            "virtualinteger" or "virtual" or "integer" => SqliteRowIdMode.VirtualInteger,
            _ => throw new ArgumentException(
                $"Unknown SqliteRowIdMode '{value}'. Supported values: NativeUlid, VirtualInteger."),
        };
    }

    private static ConcurrencyMode ParseConcurrencyMode(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return ConcurrencyMode.SingleWriter;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "singlewriter" or "single" or "default" => ConcurrencyMode.SingleWriter,
            "multiwriter" or "multi" => ConcurrencyMode.MultiWriter,
            _ => throw new ArgumentException(
                $"Unknown ConcurrencyMode '{value}'. Supported values: SingleWriter, MultiWriter."),
        };
    }

}
