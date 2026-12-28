// <copyright file="Table.IndexDefinitions.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.DataStructures;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

/// <summary>
/// The declared index definitions of a table — the persisted half of the index catalogue.
/// <para>
/// The engine's live registry (<c>registeredIndexes</c>/<c>indexNameToColumn</c>) is memory only: it is rebuilt lazily
/// from rows and it disappears on the next open. That made <c>information_schema.indexes</c>, the gRPC/REST schema
/// routes and <c>IndexExists()</c> describe a different table on every handle, and it silently dropped the enforcement
/// of a <c>CREATE UNIQUE INDEX</c> — the same integrity loss the CHECK persistence fix closed.
/// </para>
/// <para>
/// A definition is recorded by the DDL that declared the index and replayed by the load path, so one registration path
/// drives both the catalogue and the engine. Only the definition is persisted, never index data: hash and B-tree
/// indexes are rebuilt from the rows, and a vector index from its DDL through the optional optimizer.
/// </para>
/// </summary>
public partial class Table
{
    private readonly List<PersistedIndexDto> registeredIndexDefinitions = [];
    private readonly Lock _indexDefinitionLock = new();

    /// <summary>
    /// The column lists of the composite <c>UNIQUE</c> index definitions, refreshed whenever a definition is registered
    /// or removed. The uniqueness check reads this view instead of the definition list, so its per-statement gate
    /// allocates nothing and takes no lock (issue #910).
    /// </summary>
    private readonly List<List<string>> compositeUniqueDefinitionColumns = [];

    /// <summary>
    /// The filtered <c>UNIQUE</c> index definitions (issue #936) — the columns their uniqueness spans and the predicate
    /// that decides which rows they constrain. Refreshed with <see cref="compositeUniqueDefinitionColumns"/>; the
    /// uniqueness check reads this view, so a table with no filtered unique index pays a count test and nothing else.
    /// </summary>
    private readonly List<FilteredUniqueDefinition> filteredUniqueDefinitions = [];

    /// <inheritdoc />
    public IReadOnlyList<PersistedIndexDto> RegisteredIndexDefinitions
    {
        get
        {
            lock (this._indexDefinitionLock)
            {
                return [.. this.registeredIndexDefinitions];
            }
        }
    }

    /// <inheritdoc />
    public void RegisterIndexDefinition(PersistedIndexDto definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.Name);

        lock (this._indexDefinitionLock)
        {
            // A repeated declaration replaces the earlier one: the DDL refuses a duplicate name already, and the load
            // path has to be idempotent.
            this.registeredIndexDefinitions.RemoveAll(existing =>
                string.Equals(existing.Name, definition.Name, StringComparison.OrdinalIgnoreCase));
            this.registeredIndexDefinitions.Add(definition);
            this.RebuildCompositeUniqueDefinitionColumns();
            this.InvalidateVectorIndexColumns();
        }

        this.InvalidateIndexUsageMap();

        // Issue #957: a JSON path index keeps derived buckets, so a replaced declaration rebuilds them on the next
        // lookup instead of answering from the buckets of the definition it replaced.
        this.InvalidateJsonPathIndex(definition.Name!);
        this.ApplyIndexDefinition(definition);
    }

    /// <inheritdoc />
    public bool RemoveIndexDefinition(string indexName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(indexName);

        PersistedIndexDto? removed;
        lock (this._indexDefinitionLock)
        {
            removed = this.registeredIndexDefinitions.FirstOrDefault(existing =>
                string.Equals(existing.Name, indexName, StringComparison.OrdinalIgnoreCase));

            if (removed is null)
            {
                return false;
            }

            this.registeredIndexDefinitions.Remove(removed);
            this.RebuildCompositeUniqueDefinitionColumns();
            this.InvalidateVectorIndexColumns();
        }

        this.InvalidateIndexUsageMap();

        if (removed.Kind == PersistedIndexDto.JsonKind)
        {
            // Issue #957: the derived buckets of a dropped JSON path index go with it.
            this.InvalidateJsonPathIndex(indexName);
        }

        if (removed.Kind == PersistedIndexDto.VectorKind)
        {
            foreach (var column in removed.Columns ?? [])
            {
                this.RemoveMetadata($"vector_index:{column}:name");
                this.RemoveMetadata($"vector_index:{column}:type");
                this.RemoveMetadata($"vector_index:{column}:sql");
            }
        }

        // The engine registration is name-keyed too, so one call drops whichever kind was maintained.
        this.RemoveHashIndex(indexName);
        return true;
    }

    /// <summary>
    /// Registers every persisted definition — the load path — so a reopened database reports the same catalogue and a
    /// <c>UNIQUE</c> index enforces itself again.
    /// </summary>
    /// <param name="definitions">The definitions read back from the schema document.</param>
    internal void RestoreIndexDefinitions(IEnumerable<PersistedIndexDto>? definitions)
    {
        foreach (var definition in definitions ?? [])
        {
            this.RegisterIndexDefinition(definition);
        }
    }

    /// <summary>
    /// One filtered <c>UNIQUE</c> index definition: the columns its uniqueness spans and the predicate that decides
    /// which rows it constrains (issue #936).
    /// </summary>
    /// <param name="Columns">The index's key columns.</param>
    /// <param name="Filter">The predicate, as the statement wrote it after <c>WHERE</c>.</param>
    private sealed record FilteredUniqueDefinition(List<string> Columns, string Filter);

    /// <summary>
    /// Recomputes the composite and filtered UNIQUE definition views the uniqueness check reads. The caller holds
    /// <c>_indexDefinitionLock</c>.
    /// </summary>
    private void RebuildCompositeUniqueDefinitionColumns()
    {
        this.compositeUniqueDefinitionColumns.Clear();
        this.filteredUniqueDefinitions.Clear();
        foreach (var definition in this.registeredIndexDefinitions)
        {
            if (!definition.IsUnique || definition.Columns is not { Count: > 0 } columns)
            {
                continue;
            }

            // Issue #936: a filtered UNIQUE index constrains the rows that satisfy its predicate and no others, so it is
            // not a plain tuple constraint — it gets its own predicate-gated check (Table.UniqueKeys), which is why it
            // stays out of the tuple list.
            if (!string.IsNullOrWhiteSpace(definition.Filter))
            {
                this.filteredUniqueDefinitions.Add(new FilteredUniqueDefinition([.. columns], definition.Filter));
                continue;
            }

            if (columns.Count > 1)
            {
                this.compositeUniqueDefinitionColumns.Add([.. columns]);
            }
        }
    }

    /// <summary>
    /// Registers a definition with the storage engine, tolerating a definition whose column no longer exists.
    /// </summary>
    /// <param name="definition">The definition to apply.</param>
    /// <remarks>
    /// A vector definition keeps its three <c>vector_index:*</c> metadata keys as a derived projection, so anything that
    /// still reads them sees the same thing as the catalogue.
    /// </remarks>
    private void ApplyIndexDefinition(PersistedIndexDto definition)
    {
        var column = definition.Columns?.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(column))
        {
            return;
        }

        // Only a single-column index has one engine index to register: the hash/B-tree registries are per column, so
        // registering the first column of a composite UNIQUE index as unique would refuse rows SQLite allows (two rows
        // sharing the first column with different values in the others). The definition still describes every column
        // in the catalogue.
        if (definition.Kind != PersistedIndexDto.VectorKind && definition.Columns is not { Count: 1 })
        {
            // A composite UNIQUE index (issue #910): the uniqueness itself is a tuple comparison over the candidate
            // rows, which CompositeUniqueConstraints reads from this definition (Table.UniqueKeys). What it needs from
            // here is the candidate list — a non-unique hash index on the leading column, exactly what a composite
            // UNIQUE constraint gets from EnsureUniqueConstraintIndexes.
            if (definition.IsUnique &&
                definition.Columns is { Count: > 1 } compositeColumns &&
                this.Columns.Contains(compositeColumns[0]) &&
                !this.HasIndex(definition.Name!))
            {
                this.CreateHashIndex(definition.Name!, compositeColumns[0], isUnique: false);
            }

            return;
        }

        // A definition can outlive its column (ALTER TABLE … DROP COLUMN does not refuse to drop a referenced one).
        // Reporting it is honest; registering it would throw and make the database unopenable.
        if (!this.Columns.Contains(column))
        {
            return;
        }

        switch (definition.Kind)
        {
            case PersistedIndexDto.BTreeKind:
                if (!this.HasIndex(definition.Name!))
                {
                    // Issue #932: a covering definition registers its payload before the index is built from the rows,
                    // so the build captures it for every row.
                    this.AttachCoveringPayload(definition, column);
                    // Issue #936: a filtered index registers a non-unique engine index — the lookup stays a superset
                    // and the uniqueness over the predicate's rows is the predicate-gated check's job, never the hash
                    // index's (which would refuse rows the predicate excludes).
                    this.CreateBTreeIndex(definition.Name!, column, definition.IsUnique && definition.Filter is null);
                }

                break;

            case PersistedIndexDto.JsonKind:
                // Issue #957: a JSON path index has no per-column engine registration — its buckets are derived from
                // the rows by Table.JsonPathIndex on the first lookup and rebuilt whenever the rows changed.
                break;

            case PersistedIndexDto.VectorKind:
                this.SetMetadata($"vector_index:{column}:name", definition.Name!);
                this.SetMetadata($"vector_index:{column}:type", definition.Algorithm ?? "FLAT");
                if (!string.IsNullOrWhiteSpace(definition.Sql))
                {
                    this.SetMetadata($"vector_index:{column}:sql", definition.Sql);
                }

                break;

            default:
                if (!this.HasIndex(definition.Name!))
                {
                    // Issue #936: same as the B-tree branch — a filtered UNIQUE index is non-unique in the engine and
                    // constrained by the predicate-gated check instead.
                    this.CreateHashIndex(definition.Name!, column, definition.IsUnique && definition.Filter is null);
                }

                // Issue #932: a definition that lists INCLUDE columns registers its covering payload on the hash index
                // of its leading key column, so a covered point lookup answers from the index entry.
                this.AttachCoveringPayload(definition, column);
                break;
        }
    }
}
