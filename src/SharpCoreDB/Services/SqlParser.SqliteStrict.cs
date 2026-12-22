// <copyright file="SqlParser.SqliteStrict.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using SharpCoreDB.Interfaces;

/// <summary>
/// SqlParser partial: statements SQLite refuses that the <see cref="SqlDialectKind.Native"/> profile reads leniently, refused
/// under the <see cref="SqlDialectKind.Sqlite"/> profile (spec 010: Native is SQLite plus extensions, Sqlite is strict) with
/// SQLite's own message. Native keeps its extensions: a VALUES tuple with fewer values than columns fills the rest with
/// NULL, and an ON CONFLICT target that names no key simply finds no conflict.
/// </summary>
public partial class SqlParser
{
    /// <summary>SQLite's message for an ON CONFLICT target that is no PRIMARY KEY or UNIQUE key of the table.</summary>
    private const string ConflictTargetMatchesNoKey = "ON CONFLICT clause does not match any PRIMARY KEY or UNIQUE constraint";

    /// <summary>Gets whether the active profile refuses what SQLite refuses (the <see cref="SqlDialectKind.Sqlite"/> profile).</summary>
    private bool RefusesWhatSqliteRefuses => config?.SqlDialect == SqlDialectKind.Sqlite;

    /// <summary>
    /// Refuses VALUES rows that SQLite refuses: an empty tuple, tuples of different lengths, or tuples whose length is not
    /// the number of columns the INSERT names (or the table's visible columns, without a column list).
    /// </summary>
    /// <exception cref="InvalidOperationException">A tuple SQLite refuses, with SQLite's message.</exception>
    private void ThrowIfValuesShapeIsRefused(string tableName, List<List<string>> rows, int columnCount, bool hasColumnList)
    {
        if (!RefusesWhatSqliteRefuses || rows.Count == 0)
        {
            return;
        }

        foreach (var row in rows)
        {
            if (row.Count == 0 || (row.Count == 1 && string.IsNullOrWhiteSpace(row[0])))
            {
                throw new InvalidOperationException("near \")\": syntax error");
            }

            if (row.Count != rows[0].Count)
            {
                throw new InvalidOperationException("all VALUES must have the same number of terms");
            }
        }

        ThrowIfValueCountDiffers(tableName, rows[0].Count, columnCount, hasColumnList);
    }

    /// <summary>
    /// Refuses an INSERT whose rows carry <paramref name="valueCount"/> values for <paramref name="columnCount"/> columns,
    /// with SQLite's message for the form: <c>table t has 2 columns but 1 values were supplied</c> without a column list,
    /// <c>1 values for 2 columns</c> with one.
    /// </summary>
    /// <exception cref="InvalidOperationException">The counts differ.</exception>
    private void ThrowIfValueCountDiffers(string tableName, int valueCount, int columnCount, bool hasColumnList)
    {
        if (!RefusesWhatSqliteRefuses || valueCount == columnCount)
        {
            return;
        }

        throw new InvalidOperationException(hasColumnList
            ? $"{valueCount} values for {columnCount} columns"
            : $"table {tableName} has {columnCount} columns but {valueCount} values were supplied");
    }

    /// <summary>
    /// Refuses an ON CONFLICT target that is not the column set of the table's primary key, of one of its UNIQUE
    /// constraints or unique indexes, or its rowid, in any order, as SQLite refuses it when the statement is prepared.
    /// </summary>
    /// <exception cref="InvalidOperationException">The target matches no key.</exception>
    private void ThrowIfConflictTargetMatchesNoKey(ITable table, InsertOnConflictClause? onConflict)
    {
        if (!RefusesWhatSqliteRefuses || onConflict is not { TargetColumns.Count: > 0 } clause)
        {
            return;
        }

        var target = clause.TargetColumns;
        if (target.Find(column => !table.Columns.Contains(column, StringComparer.OrdinalIgnoreCase) &&
                !IsRowIdName(column)) is { } unknown)
        {
            throw new InvalidOperationException($"no such column: {unknown}");
        }

        if (target.Count == 1 &&
            (Constants.PersistenceConstants.IsVirtualRowIdColumnName(target[0]) || IsRowIdName(target[0])))
        {
            return;
        }

        foreach (var key in TableKeys(table))
        {
            if (key.Count == target.Count && key.TrueForAll(column => target.Contains(column, StringComparer.OrdinalIgnoreCase)))
            {
                return;
            }
        }

        throw new InvalidOperationException(ConflictTargetMatchesNoKey);
    }

    /// <summary>
    /// Derives the number of output columns of a SELECT that returns no rows, for SQLite's INSERT ... SELECT arity
    /// check. A wildcard over a single known table expands to its visible columns; anything more complex returns 0
    /// (the caller then leaves the check to the rows path).
    /// </summary>
    private int DeriveSelectOutputCount(string selectSql)
    {
        if (ParseStrictWithEnhancedParser(selectSql) is not SelectNode select)
        {
            return 0;
        }

        int count = 0;
        foreach (var column in select.Columns)
        {
            if (!column.IsWildcard)
            {
                count++;
                continue;
            }

            if (select.From is null || select.From.Joins.Count > 0 ||
                select.From.Subquery is not null || select.From.CompoundSubquery is not null ||
                select.From.WithSubquery is not null ||
                !tables.TryGetValue(select.From.TableName, out var wildcardTable))
            {
                return 0;
            }

            for (int i = 0; i < wildcardTable.Columns.Count; i++)
            {
                string tableColumn = wildcardTable.Columns[i];
                if (i < wildcardTable.ColumnTypes.Count && tableColumn is not null &&
                    !Constants.PersistenceConstants.IsHiddenInternalColumnName(tableColumn))
                {
                    count++;
                }
            }
        }

        return count;
    }

    /// <summary>
    /// The column sets a table keeps unique: its declared primary key (not the hidden ULID key of a table without one),
    /// its UNIQUE constraints, and its unique indexes.
    /// </summary>
    private static IEnumerable<List<string>> TableKeys(ITable table)
    {
        var primaryKey = table.PrimaryKeyOrdinals
            .Select(i => table.Columns[i])
            .Where(static c => !Constants.PersistenceConstants.IsHiddenInternalColumnName(c))
            .ToList();
        if (primaryKey.Count > 0)
        {
            yield return primaryKey;
        }

        foreach (var unique in table.UniqueConstraints)
        {
            yield return unique;
        }

        foreach (var index in table.RegisteredIndexDefinitions.Where(static i => i is { IsUnique: true, Columns.Count: > 0 }))
        {
            yield return index.Columns!;
        }
    }
}
