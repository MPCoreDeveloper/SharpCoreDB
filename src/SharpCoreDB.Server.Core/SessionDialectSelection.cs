// <copyright file="SessionDialectSelection.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.Core;

/// <summary>Parses the optional per-session dialect selection carried by gRPC properties, startup parameters and REST.</summary>
public static class SessionDialectSelection
{
    /// <summary>Parses a dialect name; accepts the same aliases as connection strings.</summary>
    public static SqlDialectKind Parse(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        return value.Trim().ToLowerInvariant() switch
        {
            "native" or "sharpcoredb" or "sharpcore" => SqlDialectKind.Native,
            "sqlite" or "sqlite3" => SqlDialectKind.Sqlite,
            "postgres" or "postgresql" or "pgsql" => SqlDialectKind.Postgres,
            "tsql" or "sqlserver" or "sql server" or "mssql" => SqlDialectKind.TSql,
            _ => throw new ArgumentException(
                $"Unknown SQL dialect '{value}'. Supported values: Native, Sqlite, Postgres, TSql.", nameof(value)),
        };
    }

    /// <summary>Tries to parse a dialect name.</summary>
    public static bool TryParse(string? value, out SqlDialectKind dialect)
    {
        dialect = SqlDialectKind.Native;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        try
        {
            dialect = Parse(value);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Reads <c>dialect</c> / <c>sql_dialect</c> from a gRPC connect-property map.</summary>
    public static SqlDialectKind? FromProperties(IEnumerable<KeyValuePair<string, string>>? properties)
    {
        if (properties is null)
        {
            return null;
        }

        foreach (var pair in properties)
        {
            if (IsDialectKey(pair.Key))
            {
                return Parse(pair.Value);
            }
        }

        return null;
    }

    /// <summary>Reads a startup <c>dialect</c> parameter or a <c>dialect=…</c> option in PostgreSQL's <c>options</c>.</summary>
    public static SqlDialectKind? FromStartupParameters(IReadOnlyDictionary<string, string>? parameters)
    {
        if (parameters is null)
        {
            return null;
        }

        foreach (var pair in parameters)
        {
            if (IsDialectKey(pair.Key))
            {
                return Parse(pair.Value);
            }
        }

        if (!parameters.TryGetValue("options", out var options) || string.IsNullOrWhiteSpace(options))
        {
            return null;
        }

        string[] tokens = options.Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        int i = 0;
        while (i < tokens.Length)
        {
            string token = tokens[i].Trim();
            if (token is "-c" or "--command" && i + 1 < tokens.Length)
            {
                i++;
                token = tokens[i];
            }

            if (token.StartsWith("--dialect=", StringComparison.OrdinalIgnoreCase))
            {
                return Parse(token["--dialect=".Length..]);
            }

            if (token.StartsWith("dialect=", StringComparison.OrdinalIgnoreCase))
            {
                return Parse(token["dialect=".Length..]);
            }

            i++;
        }

        return null;
    }

    private static bool IsDialectKey(string key) =>
        key.Equals("dialect", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("sql_dialect", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("sqldialect", StringComparison.OrdinalIgnoreCase);
}
