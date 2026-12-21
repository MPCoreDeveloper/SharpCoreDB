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
    private readonly Dictionary<string, object?> _tsqlVariables = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Regex TsqlIdentityPattern = new(
        @"\bIDENTITY\s*\(\s*-?\d+\s*,\s*-?\d+\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex TsqlConvertPattern = new(
        @"\bCONVERT\s*\(\s*(?<type>[A-Za-z]+)\s*(?:\([^)]*\))?\s*,\s*(?<expr>(?:[^()]|\([^()]*\))+?)(?:\s*,\s*(?:[^()]|\([^()]*\))+?)?\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex TsqlSystemVariablePattern = new(
        @"@@(?<name>IDENTITY|ROWCOUNT)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex TsqlDatePartArgumentPattern = new(
        @"\b(?<fn>DATEADD|DATEDIFF)\s*\(\s*(?<unit>[A-Za-z]+)\s*,",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static string RewriteTsqlDatePartArguments(string sql) =>
        sql.Contains("DATE", StringComparison.OrdinalIgnoreCase)
            ? TsqlDatePartArgumentPattern.Replace(sql, static match =>
                $"{match.Groups["fn"].Value}('{match.Groups["unit"].Value}',")
            : sql;

    private static string RewriteTsqlIdentityClause(string sql) =>
        sql.Contains("IDENTITY", StringComparison.OrdinalIgnoreCase)
            ? TsqlIdentityPattern.Replace(sql, "AUTO")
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
            return $"CAST({match.Groups["expr"].Value.Trim()} AS {type})";
        });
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
            match.Groups["name"].Value.Equals("IDENTITY", StringComparison.OrdinalIgnoreCase)
                ? "LAST_INSERT_ROWID()"
                : "changes()");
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
            int equals = FindTsqlAssignmentEquals(rest);
            string expression = equals >= 0 ? rest[(equals + 1)..].Trim() : string.Empty;
            _tsqlVariables[name] = EvaluateTsqlExpression(expression);
        }
    }

    private void AssignTsqlVariable(string assignment)
    {
        int equals = FindTsqlAssignmentEquals(assignment);
        if (equals < 0)
        {
            throw new InvalidOperationException($"Invalid T-SQL SET statement: {assignment}");
        }

        string name = assignment[..equals].Trim();
        if (!name.StartsWith('@') || name.Length < 2)
        {
            throw new InvalidOperationException($"Invalid T-SQL set variable: {name}");
        }

        _tsqlVariables[name[1..]] = EvaluateTsqlExpression(assignment[(equals + 1)..].Trim());
    }

    private static int FindTsqlAssignmentEquals(string text)
    {
        int depth = 0;
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c is '\'' or '"')
            {
                i = SkipTsqlQuoted(text, i, c);
                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth--;
            }
            else if (c == '=' && depth == 0)
            {
                return i;
            }

            i++;
        }

        return -1;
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
        if (_tsqlVariables.Count == 0 || !sql.Contains('@', StringComparison.Ordinal))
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
        if (!_tsqlVariables.TryGetValue(name, out var value))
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
