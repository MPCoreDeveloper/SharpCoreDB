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
        }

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
                    this.CreateBTreeIndex(definition.Name!, column, definition.IsUnique);
                }

                break;

            case PersistedIndexDto.VectorKind:
                this.SetMetadata($"vector_index:{column}:name", definition.Name!);
                this.SetMetadata($"vector_index:{column}:type", definition.Algorithm ?? "FLAT");
                if (!string.IsNullOrWhiteSpace(definition.Sql))
                {
                    this.SetMetadata($"vector_index:{column}:sql", definition.Sql!);
                }

                break;

            default:
                if (!this.HasIndex(definition.Name!))
                {
                    this.CreateHashIndex(definition.Name!, column, definition.IsUnique);
                }

                break;
        }
    }
}
