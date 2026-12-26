// <copyright file="SqlParser.TSql.Variables.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System.Text;
using System.Text.RegularExpressions;

/// <summary>SqlParser partial: T-SQL variables, DECLARE/SET, IDENTITY(...), CONVERT(...) and @@ system variables.</summary>
public partial class SqlParser
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Dictionary<string, object?>> _tsqlVariableSessions =
        new(StringComparer.Ordinal);

    private Dictionary<string, object?> TsqlVariables =>
        _tsqlVariableSessions.GetOrAdd(
            DialectContext.CurrentSessionKey ?? string.Empty,
            static _ => new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase));

    /// <summary>The table <c>SET IDENTITY_INSERT … ON</c> is in effect for, per session (issue #940).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _tsqlIdentityInsertSessions =
        new(StringComparer.Ordinal);

    private string? TsqlIdentityInsertTable
    {
        get => _tsqlIdentityInsertSessions.TryGetValue(DialectContext.CurrentSessionKey ?? string.Empty, out var table)
            ? table
            : null;
        set
        {
            string key = DialectContext.CurrentSessionKey ?? string.Empty;
            if (value is null)
            {
                _tsqlIdentityInsertSessions.TryRemove(key, out _);
            }
            else
            {
                _tsqlIdentityInsertSessions[key] = value;
            }
        }
    }

    /// <summary>
    /// Whether <c>SET IDENTITY_INSERT &lt;table&gt; ON</c> is in effect for <paramref name="tableName"/> in this
    /// session (issue #940).
    /// </summary>
    /// <param name="tableName">The table the statement writes.</param>
    /// <returns><see langword="true"/> when explicit values may go into that table's identity column.</returns>
    internal bool IsTsqlIdentityInsertOn(string tableName) =>
        IsTSqlProfile
        && TsqlIdentityInsertTable is { } active
        && active.Equals(tableName, StringComparison.OrdinalIgnoreCase);

    /// <summary>The ordinal of the table's identity column (T-SQL <c>IDENTITY(seed, step)</c>), or -1.</summary>
    /// <param name="table">The table.</param>
    /// <returns>The column ordinal, or -1 when the table has no identity column.</returns>
    internal static int IdentityOrdinalOf(Interfaces.ITable table)
    {
        for (int i = 0; i < table.ColumnGenerationKinds.Count; i++)
        {
            if (ColumnGenerationKind.IdentityGenerationOf(ColumnGenerationKind.At(table.ColumnGenerationKinds, i)) is not null)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Applies <c>SET IDENTITY_INSERT &lt;table&gt; ON|OFF</c> (issue #940): the table must exist and have an identity
    /// column, one table may be ON at a time (SQL Server Msg 8107 wording), and <c>OFF</c> with nothing ON is accepted.
    /// </summary>
    /// <param name="requestedTable">The table name as written (optionally schema-qualified).</param>
    /// <param name="on">Whether the statement turns it on.</param>
    private void ApplyTsqlIdentityInsert(string requestedTable, bool on)
    {
        string localName = requestedTable;
        int dot = localName.LastIndexOf('.');
        if (dot >= 0)
        {
            localName = localName[(dot + 1)..];
        }

        var table = SqlForeignKeyEnforcement.FindTable(tables, localName);
        if (table is null || IdentityOrdinalOf(table) < 0)
        {
            throw new InvalidOperationException(
                $"Object '{requestedTable}' does not exist or does not have an identity column.");
        }

        string? active = TsqlIdentityInsertTable;
        if (active is not null && !active.Equals(table.Name, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"IDENTITY_INSERT is already ON for table '{active}'. Cannot perform SET operation for table '{table.Name}'.");
        }

        if (!on)
        {
            // OFF is accepted when nothing is ON, and turns the active table off.
            TsqlIdentityInsertTable = null;
            return;
        }

        TsqlIdentityInsertTable = table.Name;
    }

    private static readonly Regex TsqlConvertPattern = new(
        @"\bCONVERT\s*\(\s*(?<type>[A-Za-z]+)\s*(?:\([^)]*\))?\s*,\s*(?<expr>(?:[^()]|\([^()]*\))+?)(?:\s*,\s*(?<style>(?:[^()]|\([^()]*\))+?))?\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex TsqlTryConvertPattern = new(
        @"\bTRY_CONVERT\s*\(\s*(?<type>[A-Za-z]+)\s*(?:\([^)]*\))?\s*,\s*(?<expr>(?:[^()]|\([^()]*\))+?)\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex TsqlTryCastPattern = new(
        @"\bTRY_CAST\s*\(\s*(?<expr>(?:[^()]|\([^()]*\))+?)\s+AS\s+(?<type>[A-Za-z]+)\s*(?:\([^)]*\))?\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex TsqlSystemVariablePattern = new(
        @"@@(?<name>IDENTITY|ROWCOUNT|TRANCOUNT|ERROR|VERSION|SERVERNAME|SPID)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex TsqlDatePartArgumentPattern = new(
        @"\b(?<fn>DATEADD|DATEDIFF|DATEPART|DATENAME)\s*\(\s*(?<unit>[A-Za-z]+)\s*,",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static string RewriteTsqlDatePartArguments(string sql) =>
        sql.Contains("DATE", StringComparison.OrdinalIgnoreCase)
            ? TsqlDatePartArgumentPattern.Replace(sql, static match =>
                $"{match.Groups["fn"].Value}('{match.Groups["unit"].Value}',")
            : sql;

    private static string RewriteTsqlConvert(string sql)
    {
        if (!sql.Contains("CONVERT", StringComparison.OrdinalIgnoreCase))
        {
            return sql;
        }

        return TsqlConvertPattern.Replace(sql, static match =>
        {
            string type = MapTsqlConvertType(match.Groups["type"].Value);
            string expr = match.Groups["expr"].Value.Trim();
            if (match.Groups["style"].Success)
            {
                // Issue #942: the third argument is SQL Server's style code — answered by TSQLCONVERTSTYLE, which
                // formats a date and passes a plain string through, as SQL Server does.
                return $"TSQLCONVERTSTYLE({expr}, '{type}', {match.Groups["style"].Value.Trim()})";
            }

            return $"CAST({expr} AS {type})";
        });
    }

    /// <summary>
    /// Rewrites <c>TRY_CAST(expr AS type)</c> and <c>TRY_CONVERT(type, expr)</c> into <c>TSQLTRYCAST(expr, 'type')</c>,
    /// which answers NULL where the plain cast would fail (issue #942).
    /// </summary>
    /// <param name="sql">The statement text.</param>
    /// <returns>The statement rewritten.</returns>
    private static string RewriteTsqlTryCast(string sql)
    {
        if (!sql.Contains("TRY_", StringComparison.OrdinalIgnoreCase))
        {
            return sql;
        }

        sql = TsqlTryConvertPattern.Replace(
            sql,
            static match => $"TSQLTRYCAST({match.Groups["expr"].Value.Trim()}, '{match.Groups["type"].Value}')");
        return TsqlTryCastPattern.Replace(
            sql,
            static match => $"TSQLTRYCAST({match.Groups["expr"].Value.Trim()}, '{match.Groups["type"].Value}')");
    }

    private static string MapTsqlConvertType(string type) => type.ToUpperInvariant() switch
    {
        "VARCHAR" or "NVARCHAR" or "CHAR" or "NCHAR" or "TEXT" or "NTEXT" or "UNIQUEIDENTIFIER" => "TEXT",
        "INT" or "INTEGER" or "SMALLINT" or "TINYINT" or "BIT" => "INTEGER",
        "BIGINT" => "INTEGER",
        "FLOAT" or "REAL" or "DECIMAL" or "NUMERIC" or "MONEY" or "SMALLMONEY" => "REAL",
        "DATETIME" or "DATETIME2" or "SMALLDATETIME" or "DATE" or "TIME" => "DATETIME",
        _ => type,
    };

    private static string RewriteTsqlSystemVariables(string sql)
    {
        if (!sql.Contains("@@", StringComparison.Ordinal))
        {
            return sql;
        }

        return TsqlSystemVariablePattern.Replace(sql, static match =>
        {
            // Each system variable becomes a T-SQL profile function the scalar evaluator answers (issue #942):
            // @@IDENTITY/@@ROWCOUNT keep their own paths, the other five are TSQL functions of this engine.
            string name = match.Groups["name"].Value.ToUpperInvariant();
            return name switch
            {
                "IDENTITY" => "LAST_INSERT_ROWID()",
                "ROWCOUNT" => "changes()",
                "TRANCOUNT" => "TRANCOUNT()",
                "ERROR" => "TSQLERROR()",
                "VERSION" => "TSQLVERSION()",
                "SERVERNAME" => "TSQLSERVERNAME()",
                _ => "TSQLSPID()",
            };
        });
    }

    /// <summary>
    /// Executes a T-SQL <c>DECLARE @name [type] [= expr]</c> or <c>SET @name = expr</c> assignment and stores the
    /// value in the parser session's variable table. Returns false when the statement is not a declaration.
    /// </summary>
    internal bool TryExecuteTsqlDeclaration(string sql, IWAL? wal)
    {
        _ = wal;
        if (!IsTSqlProfile)
        {
            return false;
        }

        string trimmed = sql.Trim().TrimEnd(';').Trim();
        if (StartsWithTsqlWord(trimmed, "DECLARE"))
        {
            DeclareTsqlVariables(trimmed["DECLARE".Length..]);
            return true;
        }

        if (StartsWithTsqlWord(trimmed, "SET") && trimmed.Length > 3 && trimmed[3..].TrimStart().StartsWith('@'))
        {
            AssignTsqlVariable(trimmed["SET".Length..]);
            return true;
        }

        // Issue #940: the T-SQL script preamble — `SET <option> ON|OFF`, `SET STATISTICS …`, `SET DATEFORMAT …` and
        // `USE <database>`. Each option is accepted as a documented no-op or refused by name; `SET @var = …`,
        // `SET TRANSACTION ISOLATION LEVEL …` and every other statement are not handled here.
        var preamble = TsqlSessionPreamble.Decide(trimmed, GetTsqlDatabaseName());
        if (preamble.Handled)
        {
            if (preamble.Refusal is { } refusal)
            {
                throw new InvalidOperationException(refusal);
            }

            if (preamble.IdentityInsert is { } identityInsert)
            {
                ApplyTsqlIdentityInsert(identityInsert.Table, identityInsert.On);
            }

            return true;
        }

        return false;
    }

    private void DeclareTsqlVariables(string declarations)
    {
        foreach (string declaration in SqlInPredicate.SplitTopLevelComma(declarations))
        {
            string item = declaration.Trim();
            if (item.Length == 0)
            {
                continue;
            }

            if (!item.StartsWith('@'))
            {
                throw new InvalidOperationException($"Invalid T-SQL DECLARE: {declaration}");
            }

            int nameEnd = 1;
            while (nameEnd < item.Length && IsTsqlVariablePart(item[nameEnd]))
            {
                nameEnd++;
            }

            string name = item[1..nameEnd];
            string rest = item[nameEnd..].Trim();
            int equals = FindTopLevelEquals(rest);
            string expression = equals >= 0 ? rest[(equals + 1)..].Trim() : string.Empty;
            TsqlVariables[name] = EvaluateTsqlExpression(expression);
        }
    }

    private void AssignTsqlVariable(string assignment)
    {
        int equals = FindTopLevelEquals(assignment);
        if (equals < 0)
        {
            throw new InvalidOperationException($"Invalid T-SQL SET statement: {assignment}");
        }

        string name = assignment[..equals].Trim();
        if (!name.StartsWith('@') || name.Length < 2)
        {
            throw new InvalidOperationException($"Invalid T-SQL set variable: {name}");
        }

        TsqlVariables[name[1..]] = EvaluateTsqlExpression(assignment[(equals + 1)..].Trim());
    }

    private object? EvaluateTsqlExpression(string expression)
    {
        if (string.IsNullOrWhiteSpace(expression))
        {
            return null;
        }

        string substituted = RewriteTsqlVariables(expression);
        using var scope = SqlScalarExpression.UseConnection(this, substituted);
        if (SqlScalarExpression.TryParse(substituted, out var node) &&
            !SqlScalarExpression.IsColumn(node))
        {
            return SqlScalarExpression.Evaluate(node, row: null);
        }

        var rows = ExecuteSelectLiteralQuery("SELECT " + substituted);
        return rows.Count > 0 && rows[0].Count > 0 ? rows[0].Values.First() : null;
    }

    private string RewriteTsqlVariables(string sql)
    {
        if (TsqlVariables.Count == 0 || !sql.Contains('@', StringComparison.Ordinal))
        {
            return sql;
        }

        var output = new StringBuilder(sql.Length);
        int i = 0;
        bool changed = false;
        while (i < sql.Length)
        {
            char c = sql[i];
            if (c is '\'' or '"' or '`')
            {
                AppendTsqlQuoted(sql, ref i, output, c);
                continue;
            }

            if (c == '[')
            {
                AppendTsqlQuoted(sql, ref i, output, ']');
                continue;
            }

            if (TryAppendTsqlVariable(sql, ref i, output))
            {
                changed = true;
                continue;
            }

            output.Append(c);
            i++;
        }

        return changed ? output.ToString() : sql;
    }

    private static void AppendTsqlQuoted(string sql, ref int index, StringBuilder output, char closeChar)
    {
        int end = SkipTsqlQuoted(sql, index, closeChar);
        output.Append(sql, index, end - index);
        index = end;
    }

    private bool TryAppendTsqlVariable(string sql, ref int index, StringBuilder output)
    {
        if (sql[index] != '@' || index + 1 >= sql.Length || sql[index + 1] == '@' ||
            !IsTsqlVariableStart(sql[index + 1]))
        {
            return false;
        }

        int end = index + 2;
        while (end < sql.Length && IsTsqlVariablePart(sql[end]))
        {
            end++;
        }

        string name = sql[(index + 1)..end];
        if (!TsqlVariables.TryGetValue(name, out var value))
        {
            return false;
        }

        output.Append(ParameterBinder.FormatParameter(value));
        index = end;
        return true;
    }

    private static bool IsTsqlVariableStart(char c) => char.IsLetter(c) || c is '_' or '#';

    private static bool IsTsqlVariablePart(char c) => char.IsLetterOrDigit(c) || c is '_' or '#' or '$';

    private static bool StartsWithTsqlWord(string text, string word) =>
        text.StartsWith(word, StringComparison.OrdinalIgnoreCase) &&
        (text.Length == word.Length || !char.IsLetterOrDigit(text[word.Length]));

    private static int SkipTsqlQuoted(string sql, int start, char closeChar)
    {
        int i = start + 1;
        while (i < sql.Length)
        {
            if (sql[i] != closeChar)
            {
                i++;
                continue;
            }

            if (closeChar != ']' && i + 1 < sql.Length && sql[i + 1] == closeChar)
            {
                i += 2;
                continue;
            }

            return i + 1;
        }

        return sql.Length;
    }
}
