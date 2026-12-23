// <copyright file="SqlParser.DML.Parameters.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System.Globalization;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;

/// <summary>
/// SqlParser partial — issue #674, step 2: an <c>INSERT … VALUES</c> or <c>UPDATE … SET … [WHERE …]</c> whose values are
/// parameters (or literals) builds its row / its SET values from the parameter objects instead of rendering them into
/// the statement text. Every other shape — <c>INSERT … SELECT</c>, <c>ON CONFLICT</c>, <c>INSERT OR …</c>,
/// <c>RETURNING</c>, a computed SET value, a value that is an expression, a keyless table for an UPDATE with a WHERE, or
/// anything the strict parser cannot read in full — returns <see langword="false"/> and keeps the binder, which is the
/// documented fallback.
/// </summary>
public partial class SqlParser
{
    /// <summary>
    /// Executes a parameterised <c>INSERT</c> / <c>UPDATE</c> from its parsed tree and the parameter dictionary.
    /// </summary>
    /// <param name="sql">The statement with its <c>@name</c> / <c>:name</c> placeholders.</param>
    /// <param name="parameters">The parameter dictionary the caller passed.</param>
    /// <param name="wal">The write-ahead log, when the caller keeps one.</param>
    /// <returns><see langword="true"/> when the statement was executed without rendering a value into the text.</returns>
    private bool TryExecuteDmlWithParameters(string sql, Dictionary<string, object?> parameters, IWAL? wal)
    {
        // A positional `?` placeholder is the binder's: it numbers the placeholders. The whole statement keeps the binder
        // then (a `?` inside a string literal costs the fast path, not correctness).
        if (sql.Contains('?', StringComparison.Ordinal))
        {
            return false;
        }

        SqlNode ast;
        try
        {
            ast = ParseStrictWithEnhancedParser(sql);
        }
        catch (SqlSyntaxException)
        {
            return false;
        }

        return ast switch
        {
            InsertNode insert => ExecuteInsertWithParameters(sql, insert, parameters, wal),
            UpdateNode update => ExecuteUpdateWithParameters(sql, update, parameters, wal),
            _ => false,
        };
    }
    /// <summary>
    /// Executes an <c>INSERT … VALUES</c> whose every value is a parameter or a literal: the row dictionary is built
    /// from the parameter objects and handed to <c>ITable.Insert</c> — the same call, triggers, change counters and
    /// <c>last_insert_rowid</c> rule the text path applies in its per-row loop.
    /// </summary>
    /// <param name="sql">The statement (for the WAL entry).</param>
    /// <param name="node">The parsed INSERT.</param>
    /// <param name="parameters">The parameter dictionary.</param>
    /// <param name="wal">The write-ahead log, when the caller keeps one.</param>
    /// <returns><see langword="true"/> when the row was inserted; <see langword="false"/> keeps the binder.</returns>
    private bool ExecuteInsertWithParameters(
        string sql, InsertNode node, Dictionary<string, object?> parameters, IWAL? wal)
    {
        if (this.isReadOnly)
            throw new ReadOnlyDatabaseException("Cannot insert in readonly mode");

        // INSERT INTO t DEFAULT VALUES: one row built from the column defaults and the generated primary key. The
        // parsed node now carries the clause; the bound text path must not treat it as an empty VALUES list.
        if (node.DefaultValues)
        {
            if (!this.tables.TryGetValue(node.TableName, out var defaultTable))
                return false;

            _lastChanges = 0;
            var defaultRow = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            FireTriggers(node.TableName, TriggerTiming.Before, TriggerEvent.Insert, newRow: defaultRow);
            defaultTable.Insert(defaultRow);
            FireTriggers(node.TableName, TriggerTiming.After, TriggerEvent.Insert, newRow: defaultRow);
            _lastChanges = 1;
            _totalChanges += 1;

            int defaultIntColumn = -1;
            for (int i = 0; i < defaultTable.ColumnTypes.Count; i++)
            {
                if (defaultTable.ColumnTypes[i] is DataType.Integer or DataType.Long)
                {
                    defaultIntColumn = i;
                    break;
                }
            }

            if (defaultIntColumn >= 0
                && defaultRow.TryGetValue(defaultTable.Columns[defaultIntColumn], out var defaultId)
                && defaultId is not null and not DBNull)
            {
                _lastInsertRowId = Convert.ToInt64(defaultId);
            }
            else
            {
                _lastInsertRowId++;
            }

            wal?.Log(sql);
            return true;
        }

        // Shapes that keep the binder: INSERT … SELECT, ON CONFLICT / INSERT OR …, RETURNING (its projection lives on the
        // text path), an empty VALUES list.
        if (node.SelectStatement is not null
            || node.Values.Count == 0
            || node.OnConflictAction != InsertOnConflictAction.None
            || node.ConflictPolicy != InsertConflictPolicy.None
            || node.ReturningColumns.Count > 0)
        {
            return false;
        }

        if (!this.tables.TryGetValue(node.TableName, out var table))
            return false;   // the bound path reports the missing table with its own message

        // A table with a generated column keeps the bound path: its column list is checked there, and its implicit
        // column list (without one) leaves the generated columns out (SqlParser.GeneratedColumns).
        if (GeneratedColumnWrites.HasWriteRestrictedColumns(table))
            return false;

        bool skipInternalRowId = node.Columns.Count == 0;

        List<string> columns;
        if (node.Columns.Exists(Constants.PersistenceConstants.IsVirtualRowIdColumnName))
        {
            return false;   // a statement that sets the rowid itself: the bound path checks it for uniqueness
        }

        if (node.Columns.Count > 0)
        {
            columns = node.Columns;
        }
        else
        {
            columns = [.. table.Columns];
            if (skipInternalRowId)
                columns.RemoveAll(c => IsHiddenStorageColumn(table, c));
        }

        // A tuple that does not line up with the columns keeps the bound path, so the arity rule (and its message) stays
        // in one place.
        if (node.Values.Count != columns.Count)
            return false;

        var row = new Dictionary<string, object>(columns.Count);
        for (int i = 0; i < columns.Count; i++)
        {
            var colIndex = table.Columns.IndexOf(columns[i]);
            if (colIndex < 0)
                return false;   // unknown column — the bound path reports it

            if (!TryResolveDmlValue(node.Values[i], parameters, out var value))
                return false;   // an expression (NOW(), @a + 1, …) — the bound path evaluates it

            row[columns[i]] = ConvertParameterValue(value, table.ColumnTypes[colIndex]);
        }

        _lastChanges = 0;
        FireTriggers(node.TableName, TriggerTiming.Before, TriggerEvent.Insert, newRow: row);
        SqlForeignKeyEnforcement.ValidateInsert(tables, table, row);
        table.Insert(row);
        FireTriggers(node.TableName, TriggerTiming.After, TriggerEvent.Insert, newRow: row);

        _lastChanges = 1;
        _totalChanges += 1;

        // SQLite compatibility, the rule ExecuteInsert applies: last_insert_rowid reports the first INTEGER/Long column of
        // the inserted row, else it advances by one.
        int firstIntColIdx = LastInsertRowIdColumn(table);

        if (firstIntColIdx >= 0
            && row.TryGetValue(table.Columns[firstIntColIdx], out var idVal)
            && idVal is not null and not DBNull)
        {
            _lastInsertRowId = Convert.ToInt64(idVal);
        }
        else
        {
            _lastInsertRowId++;
        }

        wal?.Log(sql);
        return true;
    }
    /// <summary>
    /// Executes an <c>UPDATE</c> whose SET values are parameters or literals: the assignments are converted to their
    /// columns' storage types straight from the parameter objects, and the WHERE (when present) is evaluated per row by
    /// the AST evaluator with the same dictionary — the predicate evaluation a parameterised <c>SELECT</c> uses — and
    /// handed to <c>ITable.UpdateAffectedCount(Func&lt;…&gt;, updates)</c>, the table's own position-aware, constraint
    /// checking update path.
    /// </summary>
    /// <param name="sql">The statement (for the WAL entry).</param>
    /// <param name="node">The parsed UPDATE.</param>
    /// <param name="parameters">The parameter dictionary.</param>
    /// <param name="wal">The write-ahead log, when the caller keeps one.</param>
    /// <returns><see langword="true"/> when the update ran; <see langword="false"/> keeps the binder.</returns>
    private bool ExecuteUpdateWithParameters(
        string sql, UpdateNode node, Dictionary<string, object?> parameters, IWAL? wal)
    {
        if (this.isReadOnly)
            throw new ReadOnlyDatabaseException("Cannot update in readonly mode");

        // RETURNING (projected on the text path) and an empty SET list keep the binder.
        if (node.ReturningColumns.Count > 0 || node.Assignments.Count == 0)
            return false;

        if (!this.tables.TryGetValue(node.TableName, out var table))
            return false;

        // A table with a generated column keeps the bound path, which refuses a SET of a generated column.
        if (GeneratedColumnWrites.HasWriteRestrictedColumns(table))
            return false;

        var updates = new Dictionary<string, object>(node.Assignments.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (column, expression) in node.Assignments)
        {
            var colIndex = table.Columns.IndexOf(column);
            if (colIndex < 0)
                return false;   // no such column — the bound path reports it

            if (!TryResolveDmlValue(expression, parameters, out var value))
                return false;   // SET n = n + 1, upper(name), … — the bound path computes them per row

            updates[column] = ConvertParameterValue(value, table.ColumnTypes[colIndex]);
        }

        _lastChanges = 0;

        int affected;
        if (node.Where?.Condition is null)
        {
            affected = table.UpdateAffectedCount(where: null, updates);
        }
        else
        {
            // The predicate form: the table runs its usual two-phase update (position-aware, in-place when the record
            // fits, the same constraint checks) and only the row match comes from the AST with the parameter dictionary.
            var executor = new AstExecutor(this.tables, noEncrypt: false, parameters) { ReadsHiddenColumns = _readsHiddenColumns };
            affected = table.UpdateAffectedCount(
                row => executor.MatchesWhere(node.Where, row, node.TableName), updates);
        }

        _lastChanges = affected;
        _totalChanges += affected;
        wal?.Log(sql);
        return true;
    }

    /// <summary>
    /// Converts a parameter value to the column's storage type. A value that already is the column's own CLR type is
    /// kept as it is (a <c>float[]</c> for a VECTOR, a <c>byte[]</c> for a BLOB, a <c>Guid</c>); everything else goes
    /// through <see cref="ConvertComputedSetValue"/>, which is the converter the computed-SET path uses. SQL NULL
    /// becomes <see cref="DBNull.Value"/>, which is what the text path stores for a NULL literal.
    /// </summary>
    /// <param name="value">The parameter (or literal) value.</param>
    /// <param name="type">The column's declared storage type.</param>
    /// <returns>The value to store.</returns>
    private static object ConvertParameterValue(object? value, DataType type)
    {
        if (value is null or DBNull)
        {
            return DBNull.Value;
        }

        return type switch
        {
            // A vector parameter reaches the column as the float[] the storage keeps: the codec coerces float[],
            // double[], Memory<float>, ReadOnlyMemory<float>, IEnumerable<float> and byte[] the way ParameterBinder
            // renders them for the text path.
            DataType.Vector => VectorBinaryCodec.TryToVector(value, out var vector)
                ? vector
                : ConvertComputedSetValue(value, type) ?? DBNull.Value,
            DataType.Blob when value is byte[] => value,
            DataType.Guid when value is Guid => value,
            DataType.DateTime when value is DateTime => value,
            // A TEXT column holds the invariant literal text the binder would have rendered — the temporal formats are
            // the ones SqlLiteralFormatter writes (a culture-formatted date in a TEXT column is what that replaces),
            // a bool is 1/0, a byte[] its hex literal, and anything else its invariant text.
            DataType.String => value switch
            {
                string text => text,
                DateTime dateTime => dateTime.ToString(SqlLiteralFormatter.DateTimeFormat, CultureInfo.InvariantCulture),
                DateTimeOffset offset => offset.ToString(SqlLiteralFormatter.DateTimeOffsetFormat, CultureInfo.InvariantCulture),
                DateOnly day => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                TimeOnly clock => clock.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture),
                bool flag => flag ? "1" : "0",
                byte[] bytes => "0x" + Convert.ToHexString(bytes),
                _ => SqlLiteralFormatter.Invariant(value),
            },
            _ => ConvertComputedSetValue(value, type) ?? DBNull.Value,
        };
    }

    /// <summary>
    /// Resolves a DML value expression to its CLR value: a <see cref="ParameterNode"/> from the dictionary (the key may
    /// be written <c>@name</c>, <c>:name</c> or <c>name</c>, as <c>ParameterBinder</c> normalises them) or a
    /// <see cref="LiteralNode"/>. Anything else — a function call, arithmetic, a column reference, a positional <c>?</c>
    /// placeholder — is not resolvable here and keeps the binder.
    /// </summary>
    /// <param name="expression">The value expression.</param>
    /// <param name="parameters">The parameter dictionary.</param>
    /// <param name="value">The resolved value.</param>
    /// <returns><see langword="true"/> when the expression was a parameter or a literal.</returns>
    private static bool TryResolveDmlValue(
        ExpressionNode expression, Dictionary<string, object?> parameters, out object? value)
    {
        switch (expression)
        {
            case ParameterNode parameter:
                value = LookupDmlParameter(parameters, parameter.ParameterName);
                return true;
            case LiteralNode literal when !(literal.Value is string text && text == "?"):
                value = literal.Value;
                return true;
            default:
                value = null;
                return false;
        }
    }

    /// <summary>
    /// Looks a placeholder up in the parameter dictionary by its name without the <c>@</c> / <c>:</c> marker — the
    /// normalisation <c>ParameterBinder.Bind</c> applies to its keys — and reports a missing parameter the way the
    /// binder does.
    /// </summary>
    /// <param name="parameters">The parameter dictionary.</param>
    /// <param name="parameterName">The placeholder's name (without marker).</param>
    /// <returns>The parameter's value.</returns>
    private static object? LookupDmlParameter(Dictionary<string, object?> parameters, string parameterName)
    {
        if (parameters.TryGetValue(parameterName, out var value))
            return value;

        var cleanName = parameterName.TrimStart('@', ':');
        foreach (var (key, candidate) in parameters)
        {
            if (key.TrimStart('@', ':').Equals(cleanName, StringComparison.Ordinal))
                return candidate;
        }

        throw new ArgumentException($"Missing required parameter: @{cleanName}");
    }
}
