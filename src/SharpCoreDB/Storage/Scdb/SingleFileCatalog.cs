// <copyright file="SingleFileCatalog.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Storage.Scdb;

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

/// <summary>
/// The single-file database's catalog objects — views, stored procedures and the table-level <c>CHECK</c> expressions —
/// persisted as one versioned JSON document in the <c>sys:catalog</c> block.
/// <para>
/// The table directory keeps a table's columns, and its per-column tail now carries a column-level CHECK, but it has no
/// slot for a table constraint and no concept of a view or a procedure at all: those live here. The block is written
/// only when there is something to write, so a database without catalog objects keeps the exact file layout it always
/// had, and it is deleted when the last object goes.
/// </para>
/// <para>
/// Writes follow the same durability path as a schema write: <c>WriteBlockAsync</c> (or <c>DeleteBlockAsync</c>)
/// followed by <c>FlushAsync</c>, which is what makes the object survive a crash rather than only the next open.
/// </para>
/// </summary>
internal sealed class SingleFileCatalog
{
    /// <summary>The name of the block holding the catalog document.</summary>
    internal const string BlockName = "sys:catalog";

    private readonly IStorageProvider _provider;
    private readonly DatabaseCatalogDto _document;

    private SingleFileCatalog(IStorageProvider provider, DatabaseCatalogDto document)
    {
        this._provider = provider;
        this._document = document;
    }

    /// <summary>The views as loaded.</summary>
    internal IReadOnlyList<PersistedViewDto> Views => this._document.Views ?? [];

    /// <summary>The procedures as loaded.</summary>
    internal IReadOnlyList<PersistedProcedureDto> Procedures => this._document.Procedures ?? [];

    /// <summary>The triggers as loaded.</summary>
    internal IReadOnlyList<PersistedTriggerDto> Triggers => this._document.Triggers ?? [];

    /// <summary>
    /// Reads the catalog block of a database.
    /// </summary>
    /// <param name="provider">The single-file storage provider.</param>
    /// <returns>The catalog; empty when the file has none, and empty rather than raising when the block cannot be read
    /// — a catalog this build cannot parse must not make the database unopenable.</returns>
    internal static SingleFileCatalog Load(IStorageProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);

        try
        {
            if (!provider.BlockExists(BlockName))
            {
                return new SingleFileCatalog(provider, new DatabaseCatalogDto());
            }

            var bytes = provider.ReadBlockAsync(BlockName).GetAwaiter().GetResult();
            if (bytes is null || bytes.Length == 0)
            {
                return new SingleFileCatalog(provider, new DatabaseCatalogDto());
            }

            var document = JsonSerializer.Deserialize(
                bytes,
                AotJsonSerializer.Options.GetTypeInfo<DatabaseCatalogDto>());

            return new SingleFileCatalog(provider, document ?? new DatabaseCatalogDto());
        }
        catch (Exception exception) when (exception is JsonException or IOException or InvalidOperationException)
        {
            return new SingleFileCatalog(provider, new DatabaseCatalogDto());
        }
    }

    /// <summary>Gets the declared <c>UNIQUE</c> column lists persisted for a table.</summary>
    /// <param name="tableName">The table name.</param>
    /// <returns>One entry per constraint, each listing the constraint's columns; empty when the table declares none.</returns>
    internal IReadOnlyList<List<string>> GetTableUniques(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        return this._document.TableUniques is { } uniques && uniques.TryGetValue(tableName, out var constraints)
            ? constraints
            : [];
    }

    /// <summary>Replaces a table's declared <c>UNIQUE</c> column lists.</summary>
    /// <param name="tableName">The table name.</param>
    /// <param name="constraints">One entry per constraint; empty removes the table's entry.</param>
    internal void SetTableUniques(string tableName, IEnumerable<List<string>> constraints)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(constraints);

        List<List<string>> list = [.. constraints];

        if (list.Count == 0)
        {
            if (this._document.TableUniques is { } existing &&
                existing.Remove(tableName) &&
                existing.Count == 0)
            {
                this._document.TableUniques = null;
            }

            return;
        }

        this._document.TableUniques ??= new Dictionary<string, List<List<string>>>(StringComparer.OrdinalIgnoreCase);
        this._document.TableUniques[tableName] = list;
    }

    /// <summary>Gets a table's stored <c>CREATE TABLE</c> text, or null when none was recorded.</summary>
    /// <param name="tableName">The table name.</param>
    /// <returns>The stored text, or <see langword="null"/>.</returns>
    internal string? GetTableSql(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        return this._document.TableSql is { } texts && texts.TryGetValue(tableName, out var text) ? text : null;
    }

    /// <summary>Replaces a table's stored <c>CREATE TABLE</c> text; null removes the table's entry.</summary>
    /// <param name="tableName">The table name.</param>
    /// <param name="createSql">The stored text.</param>
    internal void SetTableSql(string tableName, string? createSql)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        if (createSql is null)
        {
            if (this._document.TableSql is { } existing && existing.Remove(tableName) && existing.Count == 0)
            {
                this._document.TableSql = null;
            }

            return;
        }

        this._document.TableSql ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        this._document.TableSql[tableName] = createSql;
    }

    /// <summary>Gets a table's declared foreign keys.</summary>
    /// <param name="tableName">The table name.</param>
    /// <returns>The foreign keys, in declaration order; empty when the table declares none.</returns>
    internal IReadOnlyList<SharpCoreDB.DataStructures.ForeignKeyConstraint> GetTableForeignKeys(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        return this._document.TableForeignKeys is { } foreignKeys && foreignKeys.TryGetValue(tableName, out var declared)
            ? declared
            : [];
    }

    /// <summary>Replaces a table's declared foreign keys.</summary>
    /// <param name="tableName">The table name.</param>
    /// <param name="foreignKeys">The foreign keys; empty removes the table's entry.</param>
    internal void SetTableForeignKeys(
        string tableName, IEnumerable<SharpCoreDB.DataStructures.ForeignKeyConstraint> foreignKeys)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(foreignKeys);

        List<SharpCoreDB.DataStructures.ForeignKeyConstraint> list = [.. foreignKeys];

        if (list.Count == 0)
        {
            if (this._document.TableForeignKeys is { } existing &&
                existing.Remove(tableName) &&
                existing.Count == 0)
            {
                this._document.TableForeignKeys = null;
            }

            return;
        }

        this._document.TableForeignKeys ??= new Dictionary<string, List<SharpCoreDB.DataStructures.ForeignKeyConstraint>>(
            StringComparer.OrdinalIgnoreCase);
        this._document.TableForeignKeys[tableName] = list;
    }

    /// <summary>Gets the last generated key value persisted for a table, if any.</summary>
    /// <param name="tableName">The table name.</param>
    internal long? GetTableAutoIncrement(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        return this._document.TableAutoIncrement is { } counters && counters.TryGetValue(tableName, out var lastUsed)
            ? lastUsed
            : null;
    }

    /// <summary>Records the last generated key value for a table.</summary>
    /// <param name="tableName">The table name.</param>
    /// <param name="lastUsed">The last value the table's sequence has used.</param>
    internal void SetTableAutoIncrement(string tableName, long lastUsed)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        this._document.TableAutoIncrement ??= new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        this._document.TableAutoIncrement[tableName] = lastUsed;
    }

    /// <summary>Gets the persisted identity seeds for a table, or empty when it uses the defaults.</summary>
    internal List<long> GetTableIdentitySeeds(string tableName) =>
        this._document.TableIdentitySeeds is { } seeds && seeds.TryGetValue(tableName, out var values) ? values : [];

    /// <summary>Gets the persisted identity steps for a table, or empty when it uses the defaults.</summary>
    internal List<long> GetTableIdentitySteps(string tableName) =>
        this._document.TableIdentitySteps is { } steps && steps.TryGetValue(tableName, out var values) ? values : [];

    /// <summary>Persists non-default identity seed/step lists for a table.</summary>
    internal void SetTableIdentity(string tableName, IReadOnlyList<long> seeds, IReadOnlyList<long> steps)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        bool nonDefaultSeeds = seeds.Any(static value => value != 1);
        bool nonDefaultSteps = steps.Any(static value => value != 1);

        if (!nonDefaultSeeds && !nonDefaultSteps)
        {
            if (this._document.TableIdentitySeeds is { } existingSeeds && existingSeeds.Remove(tableName) && existingSeeds.Count == 0)
            {
                this._document.TableIdentitySeeds = null;
            }

            if (this._document.TableIdentitySteps is { } existingSteps && existingSteps.Remove(tableName) && existingSteps.Count == 0)
            {
                this._document.TableIdentitySteps = null;
            }

            return;
        }

        this._document.TableIdentitySeeds ??= new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
        this._document.TableIdentitySteps ??= new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
        this._document.TableIdentitySeeds[tableName] = [.. seeds];
        this._document.TableIdentitySteps[tableName] = [.. steps];
    }

    /// <summary>
    /// Gets the table-level CHECK expressions persisted for a table.
    /// </summary>
    /// <param name="tableName">The table name.</param>
    /// <returns>The expressions, in declaration order; empty when the table declares none.</returns>
    internal IReadOnlyList<string> GetTableChecks(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        return this._document.TableChecks is { } checks && checks.TryGetValue(tableName, out var expressions)
            ? expressions
            : [];
    }

    /// <summary>Replaces a table's table-level CHECK expressions.</summary>
    /// <param name="tableName">The table name.</param>
    /// <param name="expressions">The expressions, in declaration order; empty removes the entry.</param>
    internal void SetTableChecks(string tableName, IEnumerable<string> expressions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(expressions);

        List<string> list = [.. expressions];

        if (list.Count == 0)
        {
            // Only this table's CHECK entry goes. Calling RemoveTable here also dropped the table's indexes, unique
            // constraints and auto-increment high-water mark, and PersistTableCatalog (run after every ALTER) restores
            // only the first two — an ALTER on a table with no table-level CHECK used to wipe the persisted counter.
            if (this._document.TableChecks is { } existing && existing.Remove(tableName) && existing.Count == 0)
            {
                this._document.TableChecks = null;
            }

            return;
        }

        this._document.TableChecks ??= new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        this._document.TableChecks[tableName] = list;
    }

    /// <summary>
    /// Gets the declared names of a table's table-level CHECK constraints, parallel to <see cref="GetTableChecks"/>.
    /// </summary>
    /// <param name="tableName">The table name.</param>
    /// <returns>The declared names, in declaration order; a <see langword="null"/> entry is an unnamed constraint.</returns>
    internal IReadOnlyList<string?> GetTableCheckNames(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        return this._document.TableCheckNames is { } names && names.TryGetValue(tableName, out var declared)
            ? declared
            : [];
    }

    /// <summary>Replaces the declared names of a table's table-level CHECK constraints.</summary>
    /// <param name="tableName">The table name.</param>
    /// <param name="names">The names, parallel to the expressions; empty removes the entry.</param>
    internal void SetTableCheckNames(string tableName, IEnumerable<string?> names)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(names);

        List<string?> list = [.. names];

        if (list.Count == 0)
        {
            if (this._document.TableCheckNames is { } existing &&
                existing.Remove(tableName) &&
                existing.Count == 0)
            {
                this._document.TableCheckNames = null;
            }

            return;
        }

        this._document.TableCheckNames ??= new Dictionary<string, List<string?>>(StringComparer.OrdinalIgnoreCase);
        this._document.TableCheckNames[tableName] = list;
    }

    /// <summary>
    /// Gets the declared names of a table's PRIMARY KEY, UNIQUE and FOREIGN KEY constraints (issue #874).
    /// </summary>
    /// <param name="tableName">The table name.</param>
    /// <returns>The names keyed by constraint; empty when the table declares none or was written before they were kept.</returns>
    internal IReadOnlyDictionary<string, string> GetTableConstraintNames(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        return this._document.TableConstraintNames is { } names && names.TryGetValue(tableName, out var declared)
            ? declared
            : new Dictionary<string, string>();
    }

    /// <summary>Replaces the declared names of a table's PRIMARY KEY, UNIQUE and FOREIGN KEY constraints.</summary>
    /// <param name="tableName">The table name.</param>
    /// <param name="names">The names keyed by constraint; empty removes the entry.</param>
    internal void SetTableConstraintNames(string tableName, IReadOnlyDictionary<string, string> names)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(names);

        if (names.Count == 0)
        {
            if (this._document.TableConstraintNames is { } existing &&
                existing.Remove(tableName) &&
                existing.Count == 0)
            {
                this._document.TableConstraintNames = null;
            }

            return;
        }

        this._document.TableConstraintNames ??= new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        this._document.TableConstraintNames[tableName] = new Dictionary<string, string>(names, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The per-table catalog entries captured before a table is replaced by <c>DROP TABLE</c> + <c>CREATE TABLE</c>
    /// under the same name inside one transaction (issue #1097): the rollback has to put them back.
    /// </summary>
    internal sealed record TableCatalogEntry(
        List<string> Checks,
        List<string?> CheckNames,
        Dictionary<string, string> ConstraintNames,
        List<string?> GeneratedColumns,
        List<string?> ColumnGenerationKinds,
        List<PersistedIndexDto> Indexes,
        List<List<string>> Uniques,
        string? CreateSql,
        List<SharpCoreDB.DataStructures.ForeignKeyConstraint> ForeignKeys,
        long? AutoIncrement,
        List<long> IdentitySeeds,
        List<long> IdentitySteps);

    /// <summary>Captures every catalog entry of one table (issue #1097).</summary>
    /// <param name="tableName">The table name.</param>
    /// <returns>The captured entries to pass to <see cref="RestoreTableEntry"/>.</returns>
    internal TableCatalogEntry CaptureTableEntry(string tableName)
    {
        var uniques = new List<List<string>>();
        foreach (var constraint in this.GetTableUniques(tableName))
        {
            uniques.Add([.. constraint]);
        }

        var constraintNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in this.GetTableConstraintNames(tableName))
        {
            constraintNames[pair.Key] = pair.Value;
        }

        return new TableCatalogEntry(
            [.. this.GetTableChecks(tableName)],
            [.. this.GetTableCheckNames(tableName)],
            constraintNames,
            [.. this.GetTableGeneratedColumns(tableName)],
            [.. this.GetTableColumnGenerationKinds(tableName)],
            [.. this.GetTableIndexes(tableName)],
            uniques,
            this.GetTableSql(tableName),
            [.. this.GetTableForeignKeys(tableName)],
            this.GetTableAutoIncrement(tableName),
            this.GetTableIdentitySeeds(tableName),
            this.GetTableIdentitySteps(tableName));
    }

    /// <summary>Puts back every catalog entry captured by <see cref="CaptureTableEntry"/> (issue #1097).</summary>
    /// <param name="tableName">The table name.</param>
    /// <param name="entry">The captured entries.</param>
    internal void RestoreTableEntry(string tableName, TableCatalogEntry entry)
    {
        this.SetTableChecks(tableName, entry.Checks);
        this.SetTableCheckNames(tableName, entry.CheckNames);
        this.SetTableConstraintNames(tableName, entry.ConstraintNames);
        this.SetTableGeneratedColumns(tableName, entry.GeneratedColumns);
        this.SetTableColumnGenerationKinds(tableName, entry.ColumnGenerationKinds);
        this.SetTableIndexes(tableName, entry.Indexes);
        this.SetTableUniques(tableName, entry.Uniques);
        this.SetTableSql(tableName, entry.CreateSql);
        this.SetTableForeignKeys(tableName, entry.ForeignKeys);
        if (entry.AutoIncrement is { } autoIncrement)
        {
            this.SetTableAutoIncrement(tableName, autoIncrement);
        }

        this.SetTableIdentity(tableName, entry.IdentitySeeds, entry.IdentitySteps);
    }

    /// <summary>Drops a table's entry, as <c>DROP TABLE</c> does.</summary>
    /// <param name="tableName">The table name.</param>
    internal void RemoveTable(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        if (this._document.TableChecks is { } checks && checks.Remove(tableName) && checks.Count == 0)
        {
            this._document.TableChecks = null;
        }

        if (this._document.TableCheckNames is { } checkNames && checkNames.Remove(tableName) && checkNames.Count == 0)
        {
            this._document.TableCheckNames = null;
        }

        if (this._document.TableConstraintNames is { } constraintNames &&
            constraintNames.Remove(tableName) &&
            constraintNames.Count == 0)
        {
            this._document.TableConstraintNames = null;
        }

        if (this._document.TableGeneratedColumns is { } generated && generated.Remove(tableName) && generated.Count == 0)
        {
            this._document.TableGeneratedColumns = null;
        }

        if (this._document.TableColumnGenerationKinds is { } kinds && kinds.Remove(tableName) && kinds.Count == 0)
        {
            this._document.TableColumnGenerationKinds = null;
        }

        if (this._document.TableIndexes is { } indexes && indexes.Remove(tableName) && indexes.Count == 0)
        {
            this._document.TableIndexes = null;
        }

        if (this._document.TableUniques is { } uniques && uniques.Remove(tableName) && uniques.Count == 0)
        {
            this._document.TableUniques = null;
        }

        if (this._document.TableSql is { } texts && texts.Remove(tableName) && texts.Count == 0)
        {
            this._document.TableSql = null;
        }

        if (this._document.TableAutoIncrement is { } counters && counters.Remove(tableName) && counters.Count == 0)
        {
            this._document.TableAutoIncrement = null;
        }

        if (this._document.TableIdentitySeeds is { } seeds && seeds.Remove(tableName) && seeds.Count == 0)
        {
            this._document.TableIdentitySeeds = null;
        }

        if (this._document.TableIdentitySteps is { } steps && steps.Remove(tableName) && steps.Count == 0)
        {
            this._document.TableIdentitySteps = null;
        }

        if (this._document.TableForeignKeys is { } foreignKeys && foreignKeys.Remove(tableName) && foreignKeys.Count == 0)
        {
            this._document.TableForeignKeys = null;
        }
    }

    /// <summary>Re-keys a table's entry, as <c>ALTER TABLE … RENAME TO</c> does.</summary>
    /// <param name="oldName">The current name.</param>
    /// <param name="newName">The new name.</param>
    internal void RenameTable(string oldName, string newName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(oldName);
        ArgumentException.ThrowIfNullOrWhiteSpace(newName);

        if (this._document.TableChecks is { } checks && checks.TryGetValue(oldName, out var expressions))
        {
            checks.Remove(oldName);
            checks[newName] = expressions;
        }

        if (this._document.TableCheckNames is { } checkNames && checkNames.TryGetValue(oldName, out var declaredNames))
        {
            checkNames.Remove(oldName);
            checkNames[newName] = declaredNames;
        }

        if (this._document.TableConstraintNames is { } constraintNames &&
            constraintNames.TryGetValue(oldName, out var declaredConstraintNames))
        {
            constraintNames.Remove(oldName);
            constraintNames[newName] = declaredConstraintNames;
        }

        if (this._document.TableGeneratedColumns is { } generated && generated.TryGetValue(oldName, out var generatedExpressions))
        {
            generated.Remove(oldName);
            generated[newName] = generatedExpressions;
        }

        if (this._document.TableColumnGenerationKinds is { } kinds && kinds.TryGetValue(oldName, out var generationKinds))
        {
            kinds.Remove(oldName);
            kinds[newName] = generationKinds;
        }

        if (this._document.TableIndexes is { } indexes && indexes.TryGetValue(oldName, out var indexDefinitions))
        {
            indexes.Remove(oldName);
            indexes[newName] = indexDefinitions;
        }

        if (this._document.TableUniques is { } uniques && uniques.TryGetValue(oldName, out var constraints))
        {
            uniques.Remove(oldName);
            uniques[newName] = constraints;
        }

        if (this._document.TableSql is { } texts && texts.TryGetValue(oldName, out var text))
        {
            texts.Remove(oldName);
            texts[newName] = text;
        }

        if (this._document.TableAutoIncrement is { } counters && counters.TryGetValue(oldName, out var lastUsed))
        {
            counters.Remove(oldName);
            counters[newName] = lastUsed;
        }

        if (this._document.TableIdentitySeeds is { } seeds && seeds.TryGetValue(oldName, out var seedValues))
        {
            seeds.Remove(oldName);
            seeds[newName] = seedValues;
        }

        if (this._document.TableIdentitySteps is { } steps && steps.TryGetValue(oldName, out var stepValues))
        {
            steps.Remove(oldName);
            steps[newName] = stepValues;
        }

        if (this._document.TableForeignKeys is { } foreignKeys && foreignKeys.TryGetValue(oldName, out var declared))
        {
            foreignKeys.Remove(oldName);
            foreignKeys[newName] = declared;
        }
    }

    /// <summary>Replaces the persisted views.</summary>
    /// <param name="views">The views, in name order.</param>
    internal void SetViews(IEnumerable<PersistedViewDto> views)
    {
        ArgumentNullException.ThrowIfNull(views);

        List<PersistedViewDto> list = [.. views];
        this._document.Views = list.Count == 0 ? null : list;
    }

    /// <summary>Replaces the persisted stored procedures.</summary>
    /// <param name="procedures">The procedures, in name order.</param>
    internal void SetProcedures(IEnumerable<PersistedProcedureDto> procedures)
    {
        ArgumentNullException.ThrowIfNull(procedures);

        List<PersistedProcedureDto> list = [.. procedures];
        this._document.Procedures = list.Count == 0 ? null : list;
    }

    /// <summary>Replaces the persisted triggers.</summary>
    /// <param name="triggers">The triggers, in name order.</param>
    internal void SetTriggers(IEnumerable<PersistedTriggerDto> triggers)
    {
        ArgumentNullException.ThrowIfNull(triggers);

        List<PersistedTriggerDto> list = [.. triggers];
        this._document.Triggers = list.Count == 0 ? null : list;
    }

    /// <summary>Replaces the persisted sequences.</summary>
    /// <param name="sequences">The sequences, in name order.</param>
    internal void SetSequences(IEnumerable<PersistedSequenceDto> sequences)
    {
        ArgumentNullException.ThrowIfNull(sequences);

        List<PersistedSequenceDto> list = [.. sequences];
        this._document.Sequences = list.Count == 0 ? null : list;
    }

    /// <summary>Replaces the persisted schemas (created with <c>CREATE SCHEMA</c>).</summary>
    /// <param name="schemas">The schema names, in name order.</param>
    internal void SetSchemas(IEnumerable<string> schemas)
    {
        ArgumentNullException.ThrowIfNull(schemas);

        List<string> list = [.. schemas];
        this._document.Schemas = list.Count == 0 ? null : list;
    }

    /// <summary>Gets the computed-column expressions persisted for a table.</summary>
    /// <param name="tableName">The table name.</param>
    /// <returns>The expressions, parallel to the table's columns; empty when none are declared.</returns>
    internal IReadOnlyList<string?> GetTableGeneratedColumns(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        return this._document.TableGeneratedColumns is { } generated && generated.TryGetValue(tableName, out var expressions)
            ? expressions
            : [];
    }

    /// <summary>Replaces a table's computed-column expressions.</summary>
    /// <param name="tableName">The table name.</param>
    /// <param name="expressions">The expressions, parallel to the columns; empty removes the entry.</param>
    internal void SetTableGeneratedColumns(string tableName, IEnumerable<string?> expressions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(expressions);

        List<string?> list = [.. expressions];

        if (list.Count == 0)
        {
            if (this._document.TableGeneratedColumns is { } existing &&
                existing.Remove(tableName) &&
                existing.Count == 0)
            {
                this._document.TableGeneratedColumns = null;
            }

            return;
        }

        this._document.TableGeneratedColumns ??= new Dictionary<string, List<string?>>(StringComparer.OrdinalIgnoreCase);
        this._document.TableGeneratedColumns[tableName] = list;
    }

    /// <summary>Gets the per-column generation kinds persisted for a table (issue #874).</summary>
    /// <param name="tableName">The table name.</param>
    /// <returns>The kinds, parallel to the table's columns; empty when none are recorded.</returns>
    internal IReadOnlyList<string?> GetTableColumnGenerationKinds(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        return this._document.TableColumnGenerationKinds is { } kinds && kinds.TryGetValue(tableName, out var values)
            ? values
            : [];
    }

    /// <summary>Replaces a table's per-column generation kinds (issue #874).</summary>
    /// <param name="tableName">The table name.</param>
    /// <param name="kinds">The kinds, parallel to the columns; a list with no recorded kind removes the entry.</param>
    internal void SetTableColumnGenerationKinds(string tableName, IEnumerable<string?> kinds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(kinds);

        List<string?> list = [.. kinds];

        if (!list.Exists(static kind => kind is not null))
        {
            if (this._document.TableColumnGenerationKinds is { } existing &&
                existing.Remove(tableName) &&
                existing.Count == 0)
            {
                this._document.TableColumnGenerationKinds = null;
            }

            return;
        }

        this._document.TableColumnGenerationKinds ??= new Dictionary<string, List<string?>>(StringComparer.OrdinalIgnoreCase);
        this._document.TableColumnGenerationKinds[tableName] = list;
    }

    /// <summary>Gets the declared index definitions persisted for a table.</summary>
    /// <param name="tableName">The table name.</param>
    /// <returns>The definitions, in declaration order; empty when the table declares none.</returns>
    internal IReadOnlyList<PersistedIndexDto> GetTableIndexes(string tableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);

        return this._document.TableIndexes is { } indexes && indexes.TryGetValue(tableName, out var definitions)
            ? definitions
            : [];
    }

    /// <summary>Replaces a table's declared index definitions.</summary>
    /// <param name="tableName">The table name.</param>
    /// <param name="definitions">The definitions, in declaration order; empty removes the entry.</param>
    internal void SetTableIndexes(string tableName, IEnumerable<PersistedIndexDto> definitions)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableName);
        ArgumentNullException.ThrowIfNull(definitions);

        List<PersistedIndexDto> list = [.. definitions];

        if (list.Count == 0)
        {
            if (this._document.TableIndexes is { } existing &&
                existing.Remove(tableName) &&
                existing.Count == 0)
            {
                this._document.TableIndexes = null;
            }

            return;
        }

        this._document.TableIndexes ??= new Dictionary<string, List<PersistedIndexDto>>(StringComparer.OrdinalIgnoreCase);
        this._document.TableIndexes[tableName] = list;
    }

    /// <summary>
    /// Writes the catalog block and flushes it, or removes the block when nothing is left to store.
    /// </summary>
    internal void Save()
    {
        var hasContent =
            (this._document.Views?.Count ?? 0) > 0 ||
            (this._document.Procedures?.Count ?? 0) > 0 ||
            (this._document.Sequences?.Count ?? 0) > 0 ||
            (this._document.Schemas?.Count ?? 0) > 0 ||
            (this._document.TableChecks?.Count ?? 0) > 0 ||
            (this._document.TableCheckNames?.Count ?? 0) > 0 ||
            (this._document.TableConstraintNames?.Count ?? 0) > 0 ||
            (this._document.TableGeneratedColumns?.Count ?? 0) > 0 ||
            (this._document.TableColumnGenerationKinds?.Count ?? 0) > 0 ||
            (this._document.TableIndexes?.Count ?? 0) > 0 ||
            (this._document.TableUniques?.Count ?? 0) > 0 ||
            (this._document.TableSql?.Count ?? 0) > 0 ||
            (this._document.TableAutoIncrement?.Count ?? 0) > 0 ||
            (this._document.TableIdentitySeeds?.Count ?? 0) > 0 ||
            (this._document.TableIdentitySteps?.Count ?? 0) > 0 ||
            (this._document.TableForeignKeys?.Count ?? 0) > 0;

        if (!hasContent)
        {
            if (this._provider.BlockExists(BlockName))
            {
                this._provider.DeleteBlockAsync(BlockName).GetAwaiter().GetResult();
                this._provider.FlushAsync().GetAwaiter().GetResult();
            }

            return;
        }

        this._document.Version = DatabaseCatalogDto.CurrentVersion;

        var payload = JsonSerializer.SerializeToUtf8Bytes(
            this._document,
            AotJsonSerializer.Options.GetTypeInfo<DatabaseCatalogDto>());

        this._provider.WriteBlockAsync(BlockName, payload).GetAwaiter().GetResult();
        this._provider.FlushAsync().GetAwaiter().GetResult();
    }

    /// <summary>
    /// Gets the catalog as a document, so a freshly created parser can be seeded with the persisted catalog.
    /// </summary>
    /// <returns>The document.</returns>
    internal DatabaseCatalogDto ToDocument() => this._document;
}
