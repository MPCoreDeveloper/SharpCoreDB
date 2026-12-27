// <copyright file="LogicalDatabaseCopy.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB;

using System;
using System.Collections.Generic;
using System.Linq;
using SharpCoreDB.Services;

/// <summary>
/// Copies a database into another one **logically**: schema through the engine's own DDL, rows through SQL, and the
/// catalogue (views, declared indexes, stored procedures) replayed as statements.
/// <para>
/// This is the only faithful way to move data between the directory (multi-file) and single-file (<c>.scdb</c>) layouts,
/// and it is also how a directory database gets a new master password (its records are encrypted with a key derived from
/// the password, so the data has to be rewritten; a <c>.scdb</c> only re-wraps its data key and needs none of this).
/// </para>
/// <para>
/// Why not copy blocks: the layouts are not block-compatible — see <see cref="SharpCoreDB.Storage.Scdb.ScdbMigrator"/>.
/// Why through DDL instead of a binary format: <c>IMetadataProvider.GetCreateTableScript</c> already reproduces keys,
/// uniques, foreign keys, <c>CHECK</c> constraints and defaults, so a copy cannot quietly drop a constraint, and the rows
/// arrive through the same coercion every client uses.
/// </para>
/// </summary>
internal static class LogicalDatabaseCopy
{
    /// <summary>What a copy moved.</summary>
    /// <param name="Tables">Tables created and filled.</param>
    /// <param name="Rows">Rows inserted.</param>
    /// <param name="Views">Views recreated.</param>
    /// <param name="Indexes">Declared indexes recreated.</param>
    /// <param name="Procedures">Stored procedures recreated.</param>
    internal sealed record CopyStatistics(int Tables, long Rows, int Views, int Indexes, int Procedures, bool Users, int Counters)
    {
        /// <inheritdoc/>
        public override string ToString() =>
            $"{Tables} table(s), {Rows} row(s), {Views} view(s), {Indexes} index(es), {Procedures} procedure(s)"
            + (Users ? ", user store" : string.Empty)
            + (Counters > 0 ? $", {Counters} sequence(s)" : string.Empty);
    }

    /// <summary>
    /// Copies <paramref name="source"/> into the empty <paramref name="target"/>.
    /// </summary>
    /// <param name="source">The database to read; opened with whatever password it needs.</param>
    /// <param name="target">The database to fill; must not already hold tables.</param>
    /// <param name="progress">Optional progress sink for long copies.</param>
    /// <returns>What was copied.</returns>
    internal static CopyStatistics Copy(IDatabase source, IDatabase target, IProgress<string>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);

        var sourceMetadata = (IMetadataProvider)source;
        var targetMetadata = (IMetadataProvider)target;

        if (targetMetadata.GetTables().Count > 0)
        {
            throw new InvalidOperationException(
                "The target database is not empty: a logical copy fills a fresh database, so an existing one is never overwritten.");
        }

        // Views are catalogued by GetTables with Type = VIEW; they are recreated last, once their base tables exist.
        var tables = sourceMetadata.GetTables()
            .Where(static table => !string.Equals(table.Type, "VIEW", StringComparison.OrdinalIgnoreCase))
            .Select(static table => table.Name)
            .ToList();

        int indexes = 0;
        long rows = 0;
        int counters = 0;

        foreach (var tableName in tables)
        {
            progress?.Report($"Copying {tableName}: schema");

            var script = sourceMetadata.GetCreateTableScript(tableName)
                ?? throw new InvalidOperationException($"The source cannot describe table '{tableName}'.");

            target.ExecuteSQL(script);

            rows += CopyRows(source, target, sourceMetadata, tableName, progress);

            if (source.TryGetTable(tableName, out var sourceTable) &&
                sourceTable.RegisteredIndexDefinitions.Count > 0)
            {
                indexes += RecreateIndexes(target, tableName, sourceTable.RegisteredIndexDefinitions);
            }

            // The sequence belongs to the data, not only to the rows: a key the source retired must stay retired in the
            // target, which replaying rows alone cannot reproduce once the retired keys were above the surviving maximum.
            counters += CopyAutoIncrementCounters(source, target, tableName);
        }

        var views = 0;
        foreach (var view in sourceMetadata.GetViews())
        {
            progress?.Report($"Copying view {view.Name}");
            var keyword = view.IsMaterialized ? "CREATE MATERIALIZED VIEW" : "CREATE VIEW";
            target.ExecuteSQL($"{keyword} {Quote(view.Name)} AS {view.Definition}");
            views++;
        }

        var procedures = CopyProcedures(source, target, progress);
        var users = CopyUserStore(source, target, progress);

        return new CopyStatistics(tables.Count, rows, views, indexes, procedures, users, counters);
    }

    /// <summary>
    /// Carries a table's auto-increment sequences from the source to the target — the last value each generated column has
    /// used — so a key the source retired is not handed out again after the copy.
    /// </summary>
    /// <param name="source">The database being read.</param>
    /// <param name="target">The database being filled.</param>
    /// <param name="tableName">The table.</param>
    /// <returns>The number of sequences carried.</returns>
    private static int CopyAutoIncrementCounters(IDatabase source, IDatabase target, string tableName)
    {
        if (!source.TryGetTable(tableName, out var sourceTable) || !target.TryGetTable(tableName, out var targetTable))
        {
            return 0;
        }

        int carried = 0;
        for (int i = 0; i < sourceTable.Columns.Count && i < sourceTable.ColumnTypes.Count; i++)
        {
            var generated = (sourceTable.IsAuto.Count > i && sourceTable.IsAuto[i]) || i == sourceTable.PrimaryKeyIndex;
            if (!generated)
            {
                continue;
            }

            long? lastUsed = sourceTable switch
            {
                Table directoryTable => directoryTable.GetAutoIncrementLastUsed(i),

                // Single-file storage keeps one generator per table; it reports the highest value it has handed out.
                SingleFileTable singleFileTable => singleFileTable.AutoIncrementLastUsed > 0
                    ? singleFileTable.AutoIncrementLastUsed
                    : null,
                _ => null,
            };

            if (lastUsed is not { } value)
            {
                continue;
            }

            switch (targetTable)
            {
                case Table targetDirectory:
                    targetDirectory.ApplyAutoIncrementLastUsed(i, value);
                    carried++;
                    break;

                case SingleFileTable targetSingleFile:
                    targetSingleFile.ApplyAutoIncrementLastUsed(value);
                    carried++;
                    break;
            }
        }

        return carried;
    }

    /// <summary>
    /// Carries the user store, when both sides have one: <c>users.json</c> between directory databases, the
    /// <c>sys:users</c> block between single-file ones, and across the layouts either way. The document is layout-neutral
    /// (a JSON map of user to salt and derived key), so it moves verbatim and every user keeps the password it had.
    /// </summary>
    /// <returns>Whether a store was carried.</returns>
    private static bool CopyUserStore(IDatabase source, IDatabase target, IProgress<string>? progress)
    {
        if (source is not IUserStoreHost sourceHost || target is not IUserStoreHost targetHost)
        {
            return false;
        }

        var json = sourceHost.ReadUserStoreJson();
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        progress?.Report("Copying the user store");
        targetHost.WriteUserStoreJson(json);
        return true;
    }

    /// <summary>
    /// Copies a table's rows with bound parameters, so every value goes through the target's own coercion instead of
    /// being re-parsed from SQL text.
    /// </summary>
    private static long CopyRows(
        IDatabase source,
        IDatabase target,
        IMetadataProvider sourceMetadata,
        string tableName,
        IProgress<string>? progress)
    {
        // A computed column is not copied: the target recomputes it from the copied row, and an INSERT naming it is
        // refused (SQLite's "cannot INSERT into generated column").
        var described = sourceMetadata.GetColumns(tableName);
        var columns = described
            .Where(static column => !column.IsHidden && !column.IsGenerated)
            .Select(static column => column.Name)
            .ToList();

        var overriding = OverridingClause(described);

        // A keyless table's identity lives in the injected `_rowid`; leaving it out would give every row a new ULID and
        // break anything that referenced it. It is a hidden column, so it is added back explicitly.
        var rowIdColumn = sourceMetadata.GetTables()
            .FirstOrDefault(table => string.Equals(table.Name, tableName, StringComparison.OrdinalIgnoreCase))
            ?.RowIdColumn;
        if (!string.IsNullOrWhiteSpace(rowIdColumn) &&
            !columns.Contains(rowIdColumn, StringComparer.OrdinalIgnoreCase))
        {
            columns.Insert(0, rowIdColumn);
        }

        if (columns.Count == 0)
        {
            return 0;
        }

        var columnList = string.Join(", ", columns.Select(Quote));
        var sourceRows = source.ExecuteQuery($"SELECT {columnList} FROM {Quote(tableName)}");

        long copied = 0;
        foreach (var row in sourceRows)
        {
            var parameters = new Dictionary<string, object?>(columns.Count, StringComparer.OrdinalIgnoreCase);
            var placeholders = new List<string>(columns.Count);
            for (int i = 0; i < columns.Count; i++)
            {
                var parameter = "@p" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
                placeholders.Add(parameter);
                var value = row.TryGetValue(columns[i], out var found) ? found : null;
                parameters[parameter] = value is DBNull ? null : value;
            }

            target.ExecuteSQL(
                $"INSERT INTO {Quote(tableName)} ({columnList}){overriding} VALUES ({string.Join(", ", placeholders)})",
                parameters);

            copied++;
            if (copied % 1_000 == 0)
            {
                progress?.Report($"Copying {tableName}: {copied} row(s)");
            }
        }

        return copied;
    }

    /// <summary>Quotes an identifier for the DDL/DML the engine parses.</summary>
    private static string Quote(string identifier) => SharpCoreDB.DataStructures.TableDdlGenerator.QuoteIdentifier(identifier);

    /// <summary>
    /// <c> OVERRIDING SYSTEM VALUE</c> when the table has a <c>GENERATED ALWAYS</c> identity column, else nothing: the copy
    /// keeps the source's identity values, as pg_dump writes them, and an INSERT that names such a column is refused
    /// without the clause.
    /// </summary>
    private static string OverridingClause(IReadOnlyList<ColumnInfo> columns) =>
        columns.Any(static column => column.IsIdentity &&
            string.Equals(column.IdentityGeneration, "ALWAYS", StringComparison.OrdinalIgnoreCase))
            ? " OVERRIDING SYSTEM VALUE"
            : string.Empty;

    /// <summary>
    /// Recreates a table's declared indexes from the persisted definitions.
    /// </summary>
    /// <remarks>
    /// A <c>UNIQUE</c> index is recreated as a <c>UNIQUE</c> index in either layout: single-file storage enforces it through
    /// the table's unique-key sets (it has no index objects), and it refuses the statement when the rows it copied already
    /// violate the constraint — which cannot happen for a faithful copy of a database that enforced it.
    /// </remarks>
    private static int RecreateIndexes(
        IDatabase target,
        string tableName,
        IReadOnlyList<PersistedIndexDto> definitions)
    {
        int recreated = 0;

        foreach (var definition in definitions)
        {
            if (string.IsNullOrWhiteSpace(definition.Name) || definition.Columns is not { Count: > 0 } columns)
            {
                continue;
            }

            try
            {
                if (definition.Kind == PersistedIndexDto.VectorKind)
                {
                    var algorithm = string.IsNullOrWhiteSpace(definition.Algorithm)
                        ? string.Empty
                        : $" USING {definition.Algorithm}";

                    // Issue #960: the graph parameters are part of the definition — a copy that dropped them would
                    // declare a different index than the source (the same reason the INCLUDE list below is replayed).
                    var parameters = DiskAnnParameters.FormatClause(definition.Parameters);
                    target.ExecuteSQL(
                        $"CREATE VECTOR INDEX {definition.Name} ON {tableName}({string.Join(", ", columns.Select(Quote))}){algorithm}{parameters}");
                }
                else
                {
                    var unique = definition.IsUnique ? "UNIQUE " : string.Empty;
                    var usingClause = definition.Kind == PersistedIndexDto.BTreeKind ? " USING BTREE" : string.Empty;

                    // Issue #931: a covering index's INCLUDE list is part of the definition; rebuilding the statement
                    // from the DTO without it made the copy describe a different index than the source.
                    var includeClause = definition.IncludedColumns is { Count: > 0 } included
                        ? $" INCLUDE ({string.Join(", ", included.Select(Quote))})"
                        : string.Empty;
                    target.ExecuteSQL(
                        $"CREATE {unique}INDEX {definition.Name} ON {tableName}({string.Join(", ", columns.Select(Quote))}){usingClause}{includeClause}");
                }
            }
            catch (Exception exception)
            {
                throw new InvalidOperationException(
                    $"Copying index '{definition.Name}' on table '{tableName}' failed: {exception.Message}", exception);
            }

            recreated++;
        }

        return recreated;
    }

    /// <summary>
    /// Recreates the source's stored procedures from its registry.
    /// </summary>
    /// <remarks>
    /// Only the two concrete databases expose their procedure definitions; another <see cref="IDatabase"/> implementation
    /// carries none, which the statistics report.
    /// </remarks>
    private static int CopyProcedures(IDatabase source, IDatabase target, IProgress<string>? progress)
    {
        IReadOnlyList<SharpCoreDB.Services.StoredProcedureDefinition> procedures = source switch
        {
            Database database => database.GetRegisteredProcedureDefinitions(),
            SingleFileDatabase singleFileDatabase => singleFileDatabase.GetRegisteredProcedureDefinitions(),
            _ => [],
        };

        int copied = 0;
        foreach (var procedure in procedures)
        {
            progress?.Report($"Copying procedure {procedure.Name}");

            var parameters = string.Join(
                ", ",
                procedure.Parameters.Select(static parameter => $"{parameter.Name} {parameter.TypeName}"));

            var header = string.IsNullOrWhiteSpace(parameters)
                ? $"CREATE PROCEDURE {procedure.Name}"
                : $"CREATE PROCEDURE {procedure.Name} {parameters}";

            target.ExecuteSQL($"{header} BEGIN {procedure.Body} END");
            copied++;
        }

        return copied;
    }
}
