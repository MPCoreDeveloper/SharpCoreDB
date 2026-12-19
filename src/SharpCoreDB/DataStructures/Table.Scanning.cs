namespace SharpCoreDB.DataStructures;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using SharpCoreDB.Services;

/// <summary>
/// Query scanning methods for Table - SIMD-accelerated row scanning.
/// </summary>
public partial class Table
{
    /// <summary>
    /// SIMD-accelerated row scanning for full table scans.
    /// FIXED: Now correctly handles length-prefixed records written by AppendBytes.
    /// Previously used legacy BinaryReader which didn't handle length prefixes.
    /// ✅ OPTIMIZED: Early WHERE predicate push-down skips full deserialization for non-matching rows.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private List<Dictionary<string, object>> ScanRowsWithSimd(byte[] data, string? where)
    {
        var results = new List<Dictionary<string, object>>();

        // ✅ PERF: Pre-parse a simple "col = 'val'" WHERE once so non-matching records
        // are skipped without deserializing unused columns. Only for STRING columns with
        // Binary collation — other collations require collation-aware EvaluateWhere.
        int earlyWhereColIdx = -1;
        string? earlyWhereValue = null;
        if (!string.IsNullOrEmpty(where) &&
            TryParseSimpleWhereClause(where, out var ewCol, out var ewValObj) &&
            ewValObj is string ewStr)
        {
            int idx = this.Columns.IndexOf(ewCol);
            if (idx >= 0 && idx < this.ColumnTypes.Count && this.ColumnTypes[idx] == DataType.String)
            {
                var collation = idx < this.ColumnCollations.Count
                    ? this.ColumnCollations[idx]
                    : CollationType.Binary;

                if (collation == CollationType.Binary)
                {
                    earlyWhereColIdx = idx;
                    earlyWhereValue = ewStr;
                }
            }
        }

        // CRITICAL FIX: Use same length-prefixed reading logic as ReadRowAtPosition
        // Storage.AppendBytes writes: [4-byte length][data]
        // So we need to read length prefix, then data, then repeat
        
        int filePosition = 0;
        ReadOnlySpan<byte> dataSpan = data.AsSpan();
        
        while (filePosition < dataSpan.Length)
        {
            // Read length prefix (4 bytes)
            if (filePosition + 4 > dataSpan.Length)
            {
                // Not enough bytes for length prefix - end of file
                break;
            }
            
            // ✅ C# 15: Range operator - extract length prefix span first
            var lengthSpan = dataSpan[filePosition..(filePosition + 4)];
            int recordLength = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(lengthSpan);

            if (recordLength < 0)
            {
                // Tombstoned (deleted) record: the prefix stores the negative slot size to skip.
                int slotSize = -recordLength;
                if (slotSize < 4)
                {
                    break;
                }

                filePosition += slotSize;
                continue;
            }

            // Sanity check: record length must be reasonable
            const int MaxRecordSize = 1_000_000_000; // 1 GB max per record
            if (recordLength > MaxRecordSize)
            {
                break;
            }
            
            if (recordLength == 0)
            {
                // Empty record (all NULL fields) - skip length prefix and continue
                filePosition += 4;
                continue;
            }
            
            // Check if we have enough data for the record
            if (filePosition + 4 + recordLength > dataSpan.Length)
            {
                // Incomplete record - end of file
                break;
            }
            
            // ✅ C# 15: Range operator for record data extraction
            int dataOffset = filePosition + 4;
            ReadOnlySpan<byte> recordData = dataSpan[dataOffset..(dataOffset + recordLength)];

            // ✅ PERF: Early WHERE check — read only columns 0..whereColIdx, then check predicate
            // before allocating a Dictionary. Saves ~4 column reads for non-matching rows.
            if (earlyWhereColIdx >= 0 && earlyWhereValue != null)
            {
                bool earlyMismatch = false;
                int checkOffset = 0;
                for (int ci = 0; ci <= earlyWhereColIdx && checkOffset < recordData.Length; ci++)
                {
                    try
                    {
                        var val = ReadTypedValueFromSpan(recordData[checkOffset..], this.ColumnTypes[ci], out int br);
                        checkOffset += br;
                        if (ci == earlyWhereColIdx)
                        {
                            var vs = val == DBNull.Value ? null : val?.ToString();
                            if (!string.Equals(vs, earlyWhereValue, StringComparison.Ordinal))
                                earlyMismatch = true;
                        }
                    }
                    catch
                    {
                        earlyMismatch = true;
                        break;
                    }
                }

                if (earlyMismatch)
                {
                    filePosition += 4 + recordLength;
                    continue;
                }
            }

            // Parse the record into a row (only for WHERE-matching or no-simple-WHERE records)
            var row = new Dictionary<string, object>();
            bool valid = true;
            int offset = 0;
            
            for (int i = 0; i < this.Columns.Count; i++)
            {
                try
                {
                    // ✅ C# 15: Range operator for typed value parsing
                    var value = ReadTypedValueFromSpan(recordData[offset..], this.ColumnTypes[i], out int bytesRead);
                    row[this.Columns[i]] = value;
                    offset += bytesRead;
                }
                catch
                {
                    valid = false;
                    break;
                }
            }
            
            // Add row to results if valid and matches WHERE clause
            if (valid && (string.IsNullOrEmpty(where) || EvaluateWhere(row, where)))
            {
                results.Add(row);
            }
            
            // Move to next record (skip length prefix + data)
            filePosition += 4 + recordLength;
        }
        
        return results;
    }

    /// <summary>
    /// Compares two rows for equality using SIMD-accelerated byte comparison.
    /// Used for duplicate detection and WHERE clause evaluation.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private bool CompareRows(Dictionary<string, object> row1, Dictionary<string, object> row2)
    {
        if (row1.Count != row2.Count)
            return false;

        foreach (var kvp in row1)
        {
            if (!row2.TryGetValue(kvp.Key, out var value2))
                return false;

            // SIMD: Use vectorized comparison for byte arrays
            if (kvp.Value is byte[] bytes1 && value2 is byte[] bytes2)
            {
                if (!SimdHelper.SequenceEqual(bytes1, bytes2))
                    return false;
            }
            else if (!Equals(kvp.Value, value2))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Searches for a pattern in serialized row data using SIMD acceleration.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private int FindPatternInRowData(ReadOnlySpan<byte> rowData, byte pattern)
    {
        return SimdHelper.IndexOf(rowData, pattern);
    }

    /// <summary>
    /// Evaluates a WHERE clause against a row.
    /// Supports operators: equals, not equals, greater than, less than, greater or equal, less or equal,
    /// IS NULL, IS NOT NULL, AND, OR.
    /// </summary>
    /// <summary>
    /// Evaluates a WHERE clause that is a bare column reference, or <c>NOT</c> followed by one — SQLite's truth
    /// test. Returns <c>false</c> when the tokens are not of that shape, so the caller keeps its own handling.
    /// </summary>
    /// <param name="row">The row being tested.</param>
    /// <param name="parts">The tokenized condition.</param>
    /// <param name="result">The truth value, when the shape matched.</param>
    /// <returns><c>true</c> when the condition was a truth test.</returns>
    private static bool TryEvaluateTruthTest(Dictionary<string, object> row, List<string> parts, out bool result)
    {
        result = false;
        bool negate = false;
        string? reference = null;

        if (parts.Count == 1)
        {
            reference = parts[0];
        }
        else if (parts.Count == 2 && parts[0].Equals("NOT", StringComparison.OrdinalIgnoreCase))
        {
            negate = true;
            reference = parts[1];
        }

        if (reference is null)
        {
            return false;
        }

        var text = reference.Trim();
        if (text.Length == 0 || text.Any(char.IsWhiteSpace))
        {
            return false;
        }

        var qualifier = text.LastIndexOf('.');
        var column = (qualifier > 0 ? text[(qualifier + 1)..] : text).Trim('"', '[', ']', '`');
        if (column.Length == 0 || char.IsDigit(column[0]))
        {
            return false;
        }

        bool truth = row.TryGetValue(column, out var value) && SqlBooleanValue.IsTrue(value);
        result = negate ? !truth : truth;
        return true;
    }

    /// <summary>
    /// Evaluates <paramref name="where"/> against a row with this table's WHERE semantics — the evaluator
    /// <c>ExecuteQuery</c> uses. <c>Database.ExecuteQueryFast</c> calls it for its StructRow scan.
    /// </summary>
    internal bool MatchesWhere(Dictionary<string, object> row, string? where) => EvaluateWhere(row, where);

    /// <summary>
    /// Public predicate evaluator for the server-side read-through overlay (issue #613): evaluates
    /// <paramref name="where"/> against <paramref name="row"/> with the same semantics as <c>ExecuteQuery</c>.
    /// </summary>
    /// <param name="row">The candidate row (column name → value).</param>
    /// <param name="where">The SQL WHERE clause, or <c>null</c>/empty to match every row.</param>
    /// <returns><c>true</c> when the row satisfies the predicate.</returns>
    public bool MatchesPredicate(Dictionary<string, object> row, string? where) => EvaluateWhere(row, where);

    private bool EvaluateWhere(Dictionary<string, object> row, string? where)
    {
        if (string.IsNullOrEmpty(where)) return true;

        // ✅ Issue #348: strip redundant outer parentheses so "(a = 1 OR b = 2)" and
        // "(a = 1 AND b = 2)" evaluate like their unparenthesized forms (the legacy
        // split-based evaluator treats a leading "(" as part of the column name).
        where = SqlInPredicate.StripOuterParentheses(where);

        // SQL three-valued NOT: NOT (comparison) is UNKNOWN when the comparison meets a NULL, so the row is not
        // returned — not the boolean complement of a NULL-as-false comparison. `NOT IN` / `NOT LIKE` and a bare
        // `NOT col` truth test keep their own paths (TryParseNot only matches the parenthesised whole form).
        if (SqlInPredicate.TryParseNot(where, out var negatedInner))
        {
            return !SqlInPredicate.IsUnknown(row, negatedInner) && !EvaluateWhere(row, negatedInner);
        }

        // Tokenised on top-level whitespace (SqlLiteralScanner): a quoted value keeps its spaces and its doubled
        // quotes, so 'it''s fine, really' is one token and compares as it''s→it's after Unquote. Splitting on ' '
        // truncated such a value at its first space and the row could never match (known issue 7's shape).
        var parts = SqlLiteralScanner.SplitTopLevelWhitespace(where);
        if (parts.Count < 3)
        {
            // A single column reference is SQLite's truth test (`WHERE is_active`), optionally negated
            // (`WHERE NOT is_active`) — both are the shapes linq2db's SQLite dialect emits for a boolean property
            // used as a predicate. Treating it as "no condition" returned every row.
            if (TryEvaluateTruthTest(row, parts, out var truth))
            {
                return truth;
            }

            // A predicate this evaluator cannot split — `MATCH(title) AGAINST('engine')` is two tokens — used to fall
            // through to `return true` and match every row, so a filter the engine cannot answer returned the whole
            // table: a wrong answer, not a missing feature. Evaluate it as a boolean expression and refuse anything
            // else, the way SQLite reports "no such function" instead of ignoring the clause.
            // A computed value or a literal is SQLite's truth test: glob('a*', name) is 1 or 0, not a bool, and
            // WHERE 1 matches every row.
            if (SqlScalarExpression.TryParse(where, out var predicate)
                && (!SqlScalarExpression.IsColumn(predicate) || SqlScalarExpression.Evaluate(predicate, row) is bool))
            {
                return SqlBooleanValue.IsTrue(SqlScalarExpression.Evaluate(predicate, row));
            }

            throw new InvalidOperationException($"WHERE predicate is not supported: {where}");
        }

        // ✅ Issue #348: split compound conditions on top-level AND/OR and evaluate each
        // operand recursively (via the full single-condition evaluator below). The previous
        // delegation to SqlParser.EvaluateJoinWhere was a space-token walker that could not
        // handle parenthesized sub-expressions such as "a = 1 AND (b = 2 OR c = 3)".
        // BETWEEN contains "AND" as part of its syntax, so it is excluded from the split
        // (same guard as SingleFileTable.EvaluateCondition).
        bool hasBetween = where.Contains("BETWEEN", StringComparison.OrdinalIgnoreCase);
        if (!hasBetween)
        {
            var orParts = SqlInPredicate.SplitTopLevelLogical(where, "OR");
            if (orParts.Count > 1)
            {
                return orParts.Any(part => EvaluateWhere(row, part));
            }

            var andParts = SqlInPredicate.SplitTopLevelLogical(where, "AND");
            if (andParts.Count > 1)
            {
                return andParts.All(part => EvaluateWhere(row, part));
            }
        }

        // A computed operand — strftime('%Y', at) = '2026', length(name) > 3, CAST(… AS INTEGER) = 5 — is evaluated
        // by the shared scalar evaluator. Below, the left token is read as a column name, so such a condition used to
        // match no row: every date filter linq2db's SQLite dialect writes takes this shape.
        if (SqlScalarExpression.TryEvaluateCondition(row, where, out var computedMatch))
        {
            return computedMatch;
        }

        // ✅ Issue #339/#340: support IN / NOT IN lists for all column types, including
        // SQLite VALUES forms and tuple predicates. Previously the list was split on spaces
        // (losing everything after the first comma when the SQL contains spaces, e.g.
        // IN ('a', 'b')), and non-string columns fell through the switch's default →
        // accept-all. Parsing is shared via SqlInPredicate so every path evaluates the full
        // parenthesized list.
        if (SqlInPredicate.TryParsePredicate(where, out var inPredicate))
        {
            return SqlInPredicate.MatchesWhere(row, inPredicate);
        }

        // ✅ Parity: delegate LIKE / NOT LIKE / BETWEEN (single-condition form) to the shared
        // SqlParser evaluator, which now implements SQL-correct semantics (NULL never matches
        // LIKE, %/_ patterns, BETWEEN as inclusive range). Previously these fell through the
        // switch's default → return true (no filtering) in this directory-mode scan path.
        var columnName = parts[0].Trim('"', '[', ']', '`');

        // ✅ FIX: Strip table alias prefix from column names (e.g., "u"."Username" → Username)
        // EF Core generates SQL with aliased column references like "u"."ColumnName".
        // After splitting on spaces and trimming quotes, the column reference becomes u"."ColumnName
        // We need to extract just the column name after the last dot-quote separator.
        var dotIdx = columnName.LastIndexOf('.');
        if (dotIdx >= 0 && dotIdx < columnName.Length - 1)
        {
            columnName = columnName[(dotIdx + 1)..].Trim('"', '[', ']', '`');
        }

        if (parts.Count >= 2 &&
            (parts[1].Equals("LIKE", StringComparison.OrdinalIgnoreCase) ||
             parts[1].Equals("NOT LIKE", StringComparison.OrdinalIgnoreCase) ||
             parts[1].Equals("BETWEEN", StringComparison.OrdinalIgnoreCase)))
        {
            // The shared evaluator looks the column up as written, so it is handed the bare name: linq2db's
            // `[n].[body] LIKE 'two%' ESCAPE '~'` (and `n.body LIKE ...`) matched no row in directory storage.
            return SqlParser.EvaluateJoinWhere(row, string.Join(' ', parts.Skip(1).Prepend(columnName)));
        }

        // col [NOT] GLOB pattern: answered by the shared evaluator. It reached the comparison below, which has no GLOB,
        // and matched no row.
        if (parts.Count >= 3 &&
            (parts[1].Equals("GLOB", StringComparison.OrdinalIgnoreCase) ||
             (parts[1].Equals("NOT", StringComparison.OrdinalIgnoreCase) && parts[2].Equals("GLOB", StringComparison.OrdinalIgnoreCase))) &&
            SqlScalarExpression.TryEvaluateAnyCondition(row, string.Join(' ', parts.Skip(1).Prepend(columnName)), out var globMatch))
        {
            return globMatch;
        }

        // Handle IS NOT NULL (4 tokens: column IS NOT NULL)
        if (parts.Count >= 4
            && parts[1].Equals("IS", StringComparison.OrdinalIgnoreCase)
            && parts[2].Equals("NOT", StringComparison.OrdinalIgnoreCase)
            && parts[3].Equals("NULL", StringComparison.OrdinalIgnoreCase))
        {
            return row.TryGetValue(columnName, out var v) && v is not null && v is not DBNull;
        }

        // Handle IS NULL (3 tokens: column IS NULL)
        if (parts[1].Equals("IS", StringComparison.OrdinalIgnoreCase)
            && parts[2].Equals("NULL", StringComparison.OrdinalIgnoreCase))
        {
            return !row.TryGetValue(columnName, out var v) || v is null || v is DBNull;
        }

        var op = parts[1];
        var value = SqlLiteralScanner.Unquote(parts[2]);

        // Handle multi-word operators: NOT REGEXP, NOT LIKE, NOT IN (4 tokens: col NOT OP val)
        if (parts.Count >= 4
            && parts[1].Equals("NOT", StringComparison.OrdinalIgnoreCase)
            && (parts[2].Equals("REGEXP", StringComparison.OrdinalIgnoreCase)
                || parts[2].Equals("LIKE", StringComparison.OrdinalIgnoreCase)
                || parts[2].Equals("IN", StringComparison.OrdinalIgnoreCase)))
        {
            op = $"NOT {parts[2].ToUpperInvariant()}";
            value = SqlLiteralScanner.Unquote(parts[3]);
        }

        // A NULL (DBNull) never satisfies a comparison: =, <>, != and the orderings are all UNKNOWN, so the row is
        // excluded. IS NULL / IS NOT NULL are handled above and keep working.
        if (!row.TryGetValue(columnName, out var rowValue) || rowValue is null or DBNull)
            return false;

        if (rowValue is string)
        {
            var colIdx = this.Columns.IndexOf(columnName);
            var collation = colIdx >= 0 && colIdx < this.ColumnCollations.Count
                ? this.ColumnCollations[colIdx]
                : CollationType.Binary;
            var localeName = colIdx >= 0 && colIdx < this.ColumnLocaleNames.Count
                ? this.ColumnLocaleNames[colIdx]
                : null;

            if (collation == CollationType.Locale && !string.IsNullOrWhiteSpace(localeName))
            {
                return EvaluateConditionWithLocale(row, columnName, op, value, localeName);
            }

            return EvaluateConditionWithCollation(row, columnName, op, value);
        }

        // Handle different operators for non-string values
        switch (op)
        {
            case "=":
                return ValuesEqual(rowValue, value);

            case "!=":
            case "<>":
                return !ValuesEqual(rowValue, value);

            case ">":
                return CompareValues(rowValue, value) > 0;

            case "<":
                return CompareValues(rowValue, value) < 0;

            case ">=":
                return CompareValues(rowValue, value) >= 0;

            case "<=":
                return CompareValues(rowValue, value) <= 0;

            default:
                return true; // Unsupported operator - don't filter
        }
    }

    
    /// <summary>
    /// Equality for a non-string row value. Numbers are compared NUMERICALLY against an
    /// invariant-culture parse of the literal; comparing textual forms made <c>score = 5.0</c> miss a
    /// stored 5.0 (double.ToString() yields "5") and made the outcome depend on the machine's culture
    /// (a decimal literal does not survive a comma-decimal culture). Non-numeric values keep the
    /// historical string comparison.
    /// </summary>
    private static bool ValuesEqual(object rowValue, string literal) =>
        TryCompareNumeric(rowValue, literal, out int comparison)
            ? comparison == 0
            : rowValue.ToString() == literal;

    /// <summary>
    /// Compares two values for ordering (numbers numerically with an invariant-culture parse of the
    /// literal, everything else as strings).
    /// </summary>
    private static int CompareValues(object rowValue, string compareValue) =>
        TryCompareNumeric(rowValue, compareValue, out int comparison)
            ? comparison
            : string.Compare(rowValue.ToString(), compareValue, StringComparison.Ordinal);

    /// <summary>
    /// Numeric comparison of a row value against a SQL literal. Returns false when the row value is not
    /// numeric or the literal does not parse with invariant culture (the SQL literal format), so the
    /// caller can fall back to its string comparison.
    /// </summary>
    private static bool TryCompareNumeric(object rowValue, string literal, out int comparison)
    {
        comparison = 0;
        switch (rowValue)
        {
            case int intValue when int.TryParse(literal, NumberStyles.Integer, CultureInfo.InvariantCulture, out int intLiteral):
                comparison = intValue.CompareTo(intLiteral);
                return true;
            case long longValue when long.TryParse(literal, NumberStyles.Integer, CultureInfo.InvariantCulture, out long longLiteral):
                comparison = longValue.CompareTo(longLiteral);
                return true;
            case short shortValue when short.TryParse(literal, NumberStyles.Integer, CultureInfo.InvariantCulture, out short shortLiteral):
                comparison = shortValue.CompareTo(shortLiteral);
                return true;
            case byte byteValue when byte.TryParse(literal, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte byteLiteral):
                comparison = byteValue.CompareTo(byteLiteral);
                return true;
            case double doubleValue when double.TryParse(literal, NumberStyles.Float, CultureInfo.InvariantCulture, out double doubleLiteral):
                comparison = doubleValue.CompareTo(doubleLiteral);
                return true;
            case float floatValue when float.TryParse(literal, NumberStyles.Float, CultureInfo.InvariantCulture, out float floatLiteral):
                comparison = floatValue.CompareTo(floatLiteral);
                return true;
            case decimal decimalValue when decimal.TryParse(literal, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal decimalLiteral):
                comparison = decimalValue.CompareTo(decimalLiteral);
                return true;
            default:
                return false;
        }
    }
}
