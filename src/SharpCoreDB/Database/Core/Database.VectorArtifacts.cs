// <copyright file="Database.VectorArtifacts.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB;

using System;
using System.Collections.Generic;
using System.IO;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Storage;

/// <summary>
/// Persists the <b>built</b> vector index beside a directory database, so a restart restores the acceleration instead of
/// rebuilding it.
/// <para>
/// The structure is derived data: a graph built from other vectors answers with neighbours that are not nearest, which is
/// worse than no index at all. Every artifact therefore carries a fingerprint of the vector column it was built from
/// (<see cref="VectorIndexArtifact"/>), and it is used only when that fingerprint still matches — otherwise it is discarded
/// and the query answers with a full scan. The payload is opaque to the engine; the vector-search implementation owns it.
/// </para>
/// </summary>
public partial class Database
{
    private const string VectorArtifactPrefix = "vec_";
    private const string VectorArtifactExtension = ".bin";

    /// <summary>
    /// The vector optimizer, resolved once and scoped to this database — two databases that declare an index on the same
    /// table and column must not share one registry entry.
    /// </summary>
    private IVectorQueryOptimizer? VectorOptimizer
    {
        get
        {
            _cachedVectorQueryOptimizer ??=
                (_serviceProvider.GetService(typeof(IVectorQueryOptimizer)) as IVectorQueryOptimizer)?.CreateScoped(_dbPath);
            return _cachedVectorQueryOptimizer;
        }
    }

    /// <summary>
    /// Writes an artifact for every live vector index and clears the ones whose index no longer exists.
    /// </summary>
    /// <remarks>Called on flush and on close, where the index is complete; a dropped index (<c>DROP INDEX</c>,
    /// <c>DROP TABLE</c>) leaves an artifact this pass cleans up.</remarks>
    internal void PersistVectorArtifacts()
    {
        var optimizer = this.VectorOptimizer;
        if (optimizer is null)
        {
            return;
        }

        var live = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (tableName, table) in this.tables)
        {
            foreach (var definition in table.RegisteredIndexDefinitions)
            {
                if (definition.Kind != PersistedIndexDto.VectorKind ||
                    definition.Columns is not { Count: > 0 } columns ||
                    string.IsNullOrWhiteSpace(columns[0]))
                {
                    continue;
                }

                var columnName = columns[0];
                var fileName = VectorArtifactFileName(tableName, columnName);
                live.Add(fileName);

                if (optimizer.TrySerializeIndex(tableName, columnName) is not { } payload)
                {
                    continue;
                }

                var artifact = VectorIndexArtifact.Create(
                    definition.Algorithm ?? "HNSW",
                    columnName,
                    table.Select(),
                    payload);

                this.storage.WriteBytes(Path.Combine(_dbPath, fileName), artifact.ToBytes());
            }
        }

        foreach (var path in Directory.EnumerateFiles(_dbPath, VectorArtifactPrefix + "*" + VectorArtifactExtension))
        {
            if (!live.Contains(Path.GetFileName(path)))
            {
                // The database has no such index any more: an empty file is the "nothing here" marker, because IStorage has no
                // delete of its own.
                this.storage.WriteBytes(path, []);
            }
        }
    }

    /// <summary>
    /// Restores the artifacts whose vectors still match, and discards the rest.
    /// </summary>
    /// <remarks>
    /// Runs at the end of <see cref="Load"/>: opening a database with a vector index then answers the first query from the
    /// restored graph. A non-matching artifact is thrown away rather than trusted — the alternative is silently wrong
    /// neighbours.
    /// </remarks>
    internal void RestoreVectorArtifacts()
    {
        var optimizer = this.VectorOptimizer;
        if (optimizer is null)
        {
            return;
        }

        foreach (var (tableName, table) in this.tables)
        {
            foreach (var definition in table.RegisteredIndexDefinitions)
            {
                if (definition.Kind != PersistedIndexDto.VectorKind ||
                    definition.Columns is not { Count: > 0 } columns ||
                    string.IsNullOrWhiteSpace(columns[0]))
                {
                    continue;
                }

                var columnName = columns[0];
                var path = Path.Combine(_dbPath, VectorArtifactFileName(tableName, columnName));
                var bytes = this.storage.ReadBytes(path);
                if (bytes is not { Length: > 0 })
                {
                    continue;
                }

                var artifact = VectorIndexArtifact.TryParse(bytes);
                if (artifact is null || !artifact.Matches(table.Select(), columnName))
                {
                    this.storage.WriteBytes(path, []);
                    continue;
                }

                optimizer.LoadIndex(table, tableName, columnName, artifact.IndexType, artifact.Payload);
            }
        }
    }

    private static string VectorArtifactFileName(string tableName, string columnName) =>
        VectorArtifactPrefix + Sanitize(tableName) + "_" + Sanitize(columnName) + VectorArtifactExtension;

    private static string Sanitize(string name)
    {
        char[] buffer = new char[name.Length];
        for (int i = 0; i < name.Length; i++)
        {
            buffer[i] = char.IsLetterOrDigit(name[i]) ? name[i] : '_';
        }

        return new string(buffer);
    }
}
