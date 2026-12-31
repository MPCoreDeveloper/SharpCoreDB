// <copyright file="ConnectionStringBuilder.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

/// <summary>
/// Parses and builds connection strings for SharpCoreDB.
/// </summary>
public class ConnectionStringBuilder
{
    /// <summary>
    /// Gets or sets the data source (database path).
    /// </summary>
    public string DataSource { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the password for database encryption.
    /// </summary>
    public string Password { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether gets or sets whether the database should be opened in read-only mode.
    /// </summary>
    public bool ReadOnly { get; set; } = false;

    /// <summary>
    /// Gets or sets the cache mode (Shared or Private).
    /// </summary>
    public string Cache { get; set; } = "Private";

    /// <summary>
    /// Gets or sets the SQL dialect profile (spec 010). Default: <see cref="SqlDialectKind.Native"/>.
    /// Accepted values: Native, Sqlite, Postgres (PostgreSQL), TSql (SQL Server).
    /// </summary>
    public SqlDialectKind Dialect { get; set; } = SqlDialectKind.Native;

    /// <summary>
    /// Gets or sets the SQLite rowid compatibility mode (spec 010). Default: <see cref="SqliteRowIdMode.NativeUlid"/>.
    /// Accepted values: NativeUlid, VirtualInteger (aliases native/ulid and virtual/integer).
    /// </summary>
    public SqliteRowIdMode SqliteRowIdMode { get; set; } = SqliteRowIdMode.NativeUlid;

    /// <summary>
    /// Gets or sets how the database admits writer transactions (requirement R-CW). Default:
    /// <see cref="SharpCoreDB.ConcurrencyMode.SingleWriter"/>; accepted values: SingleWriter (aliases single, default)
    /// and MultiWriter (alias multi).
    /// </summary>
    public ConcurrencyMode ConcurrencyMode { get; set; } = ConcurrencyMode.SingleWriter;

    /// <summary>
    /// Initializes a new instance of the <see cref="ConnectionStringBuilder"/> class.
    /// </summary>
    public ConnectionStringBuilder()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ConnectionStringBuilder"/> class with a connection string.
    /// </summary>
    /// <param name="connectionString">The connection string to parse.</param>
    public ConnectionStringBuilder(string connectionString)
    {
        this.ParseConnectionString(connectionString);
    }

    /// <summary>
    /// Parses a connection string and sets the properties.
    /// </summary>
    /// <param name="connectionString">The connection string to parse.</param>
    public void ParseConnectionString(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return;
        }

        var parts = connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var part in parts)
        {
            var keyValue = part.Split('=', 2);
            if (keyValue.Length != 2)
            {
                continue;
            }

            var key = keyValue[0].Trim();
            var value = keyValue[1].Trim();

            switch (key.ToLowerInvariant())
            {
                case "data source":
                case "datasource":
                case "path":
                case "filename":
                    this.DataSource = value;
                    break;
                case "password":
                case "pwd":
                    this.Password = value;
                    break;
                case "readonly":
                case "read only":
                    this.ReadOnly = bool.TryParse(value, out var ro) && ro;
                    break;
                case "cache":
                    this.Cache = value;
                    break;
                case "dialect":
                case "sql dialect":
                case "sqldialect":
                    this.Dialect = ParseDialect(value);
                    break;
                case "sqliterowidmode":
                case "rowidmode":
                case "sqlite rowid mode":
                    this.SqliteRowIdMode = ParseSqliteRowIdMode(value);
                    break;
                case "concurrencymode":
                case "concurrency":
                case "concurrency mode":
                    this.ConcurrencyMode = ParseConcurrencyMode(value);
                    break;
            }
        }
    }

    /// <summary>
    /// Builds a connection string from the current properties.
    /// </summary>
    /// <returns>The connection string.</returns>
    public string BuildConnectionString()
    {
        var parts = new List<string>();

        if (!string.IsNullOrEmpty(this.DataSource))
        {
            parts.Add($"Data Source={this.DataSource}");
        }

        if (!string.IsNullOrEmpty(this.Password))
        {
            parts.Add($"Password={this.Password}");
        }

        if (this.ReadOnly)
        {
            parts.Add("ReadOnly=True");
        }

        if (!string.IsNullOrEmpty(this.Cache))
        {
            parts.Add($"Cache={this.Cache}");
        }

        if (this.Dialect != SqlDialectKind.Native)
        {
            parts.Add($"Dialect={this.Dialect}");
        }

        if (this.SqliteRowIdMode != SqliteRowIdMode.NativeUlid)
        {
            parts.Add($"SqliteRowIdMode={this.SqliteRowIdMode}");
        }

        if (this.ConcurrencyMode != ConcurrencyMode.SingleWriter)
        {
            parts.Add($"ConcurrencyMode={this.ConcurrencyMode}");
        }

        return string.Join(";", parts);
    }

    /// <summary>Parses a dialect name from a connection string into its profile kind.</summary>
    /// <param name="value">The connection-string value.</param>
    /// <returns>The dialect kind.</returns>
    /// <exception cref="ArgumentException">The value names no known dialect.</exception>
    private static SqlDialectKind ParseDialect(string value) => value.Trim().ToLowerInvariant() switch
    {
        "native" or "sharpcoredb" or "sharpcore" => SqlDialectKind.Native,
        "sqlite" => SqlDialectKind.Sqlite,
        "postgres" or "postgresql" or "pgsql" => SqlDialectKind.Postgres,
        "tsql" or "sqlserver" or "sql server" or "mssql" => SqlDialectKind.TSql,
        _ => throw new ArgumentException(
            $"Unknown Dialect '{value}'. Supported values: Native, Sqlite, Postgres, TSql."),
    };

    /// <summary>Parses a SQLite rowid compatibility mode name from a connection string.</summary>
    /// <param name="value">The connection-string value.</param>
    /// <returns>The rowid mode.</returns>
    /// <exception cref="ArgumentException">The value names no known rowid mode.</exception>
    private static SqliteRowIdMode ParseSqliteRowIdMode(string value) => value.Trim().ToLowerInvariant() switch
    {
        "nativeulid" or "native" or "ulid" => SqliteRowIdMode.NativeUlid,
        "virtualinteger" or "virtual" or "integer" => SqliteRowIdMode.VirtualInteger,
        _ => throw new ArgumentException(
            $"Unknown SqliteRowIdMode '{value}'. Supported values: NativeUlid, VirtualInteger."),
    };

    /// <summary>Parses a writer concurrency mode name from a connection string.</summary>
    /// <param name="value">The connection-string value.</param>
    /// <returns>The concurrency mode.</returns>
    /// <exception cref="ArgumentException">The value names no known concurrency mode.</exception>
    private static ConcurrencyMode ParseConcurrencyMode(string value) => value.Trim().ToLowerInvariant() switch
    {
        "singlewriter" or "single" or "default" => ConcurrencyMode.SingleWriter,
        "multiwriter" or "multi" => ConcurrencyMode.MultiWriter,
        _ => throw new ArgumentException(
            $"Unknown ConcurrencyMode '{value}'. Supported values: SingleWriter, MultiWriter."),
    };

    /// <summary>
    /// Returns the connection string representation.
    /// </summary>
    /// <returns>The connection string.</returns>
    public override string ToString() => this.BuildConnectionString();
}
