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

        bool truth = SqlBooleanValue.IsNameTrue(row, column);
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

    private const int WherePartsCacheCapacity = 4096;

    /// <summary>
    /// Memoizes the row-independent WHERE pre-parse — the outer-parenthesis strip and the top-level
    /// whitespace tokenization — keyed by the exact WHERE text. <c>EvaluateWhere</c> runs per row on the
    /// directory scan and StructRow paths, and <c>SplitTopLevelWhitespace</c> allocates a List plus one
    /// substring per token on every call, so this turns per-row allocations into per-unique-WHERE ones.
    /// Bounded the same way as the plan-cache memos (a volatile counter that only ever over-clears).
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Where, List<string> Parts)> _wherePartsCache =
        new(StringComparer.Ordinal);

    private static int _wherePartsCacheCount;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static (string Where, List<string> Parts) GetWhereParts(string where)
    {
        if (_wherePartsCache.TryGetValue(where, out var cached))
        {
            return cached;
        }

        var stripped = SqlInPredicate.StripOuterParentheses(where);
        var parts = SqlLiteralScanner.SplitTopLevelWhitespace(stripped);

        if (System.Threading.Volatile.Read(ref _wherePartsCacheCount) >= WherePartsCacheCapacity)
        {
            _wherePartsCache.Clear();
            System.Threading.Interlocked.Exchange(ref _wherePartsCacheCount, 0);
        }

        if (_wherePartsCache.TryAdd(where, (stripped, parts)))
        {
            System.Threading.Interlocked.Increment(ref _wherePartsCacheCount);
        }

        return (stripped, parts);
    }

    /// <summary>Sentinel stored for a WHERE the compiler does not support, so it is not recompiled per row.</summary>
    private static readonly Func<StructRow, bool> CompiledPredicateFallback = static _ => false;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Func<StructRow, bool>> _compiledWherePredicates =
        new(StringComparer.Ordinal);

    /// <summary>
    /// Returns a compiled <see cref="StructRow"/> predicate for <paramref name="where"/>, memoized per unique
    /// WHERE text, or <see langword="null"/> when the clause is not a supported shape (the caller then runs the
    /// general per-row evaluator).
    /// </summary>
    internal Func<StructRow, bool>? GetCompiledWherePredicate(string where)
    {
        var predicate = this._compiledWherePredicates.GetOrAdd(
            where,
            static (w, table) => CompiledWherePredicate.TryCompile(w, (Table)table) ?? CompiledPredicateFallback,
            this);

        return ReferenceEquals(predicate, CompiledPredicateFallback) ? null : predicate;
    }

    private bool EvaluateWhere(Dictionary<string, object> row, string? where)
    {
        if (string.IsNullOrEmpty(where)) return true;

        // Strip outer parentheses and tokenize on top-level whitespace once per unique WHERE (memoized
        // above) instead of on every row: SplitTopLevelWhitespace allocates a List + one substring per token.
        (string Where, List<string> Parts) parsed = GetWhereParts(where);
        where = parsed.Where;
        var parts = parsed.Parts;

        // SQL three-valued NOT: NOT (comparison) is UNKNOWN when the comparison meets a NULL, so the row is not
        // returned — not the boolean complement of a NULL-as-false comparison. `NOT IN` / `NOT LIKE` and a bare
        // `NOT col` truth test keep their own paths (TryParseNot only matches the parenthesised whole form).
        if (SqlInPredicate.TryParseNot(where, out var negatedInner))
        {
            return !SqlInPredicate.IsUnknown(row, negatedInner) && !EvaluateWhere(row, negatedInner);
        }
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
        var rawValueToken = parts[2];
        var value = SqlLiteralScanner.Unquote(rawValueToken);

        // Handle multi-word operators: NOT REGEXP, NOT LIKE, NOT IN (4 tokens: col NOT OP val)
        if (parts.Count >= 4
            && parts[1].Equals("NOT", StringComparison.OrdinalIgnoreCase)
            && (parts[2].Equals("REGEXP", StringComparison.OrdinalIgnoreCase)
                || parts[2].Equals("LIKE", StringComparison.OrdinalIgnoreCase)
                || parts[2].Equals("IN", StringComparison.OrdinalIgnoreCase)))
        {
            op = $"NOT {parts[2].ToUpperInvariant()}";
            rawValueToken = parts[3];
            value = SqlLiteralScanner.Unquote(rawValueToken);
        }

        var literal = SqlScalarExpression.ParseComparisonLiteral(rawValueToken);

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

            return EvaluateConditionWithCollation(row, columnName, op, SqlScalarExpression.ToText(literal));
        }

        // SQLite's comparison rules with the column's affinity: a numeric column converts a numeric-looking text
        // literal ('7.0' is the real 7.0, so an integer 7 equals it), while a text column converts a number to text.
        if (!SqlScalarExpression.TryCompareWithAffinity(
                rowValue,
                SqlScalarExpression.InferAffinityFromValue(rowValue),
                literal,
                SqlScalarExpression.CompareAffinity.None,
                false,
                out var comparison))
        {
            return false;
        }

        return op switch
        {
            "=" => comparison == 0,
            "!=" or "<>" => comparison != 0,
            ">" => comparison > 0,
            "<" => comparison < 0,
            ">=" => comparison >= 0,
            "<=" => comparison <= 0,
            _ => true, // Unsupported operator - don't filter
        };
    }
}
