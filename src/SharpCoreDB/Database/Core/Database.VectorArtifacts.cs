// <copyright file="Database.VectorArtifacts.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
    /// The fingerprint of the vectors each live index was <b>built</b> from, keyed by artifact file name.
    /// </summary>
    /// <remarks>
    /// A graph and the rows it was built from have to stay in step. Without this map a close after an insert would re-stamp
    /// the old graph with the new row set's fingerprint, and the next open would trust a graph that never saw those rows —
    /// the one failure the fingerprint is supposed to catch.
    /// </remarks>
    private readonly Dictionary<string, byte[]> _vectorIndexFingerprints = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Records which vectors an index was just built from, so a later persistence pass can tell whether it is still true.
    /// </summary>
    /// <param name="tableName">The table the index belongs to.</param>
    /// <param name="columnName">The indexed VECTOR column.</param>
    internal void OnVectorIndexBuilt(string tableName, string columnName)
    {
        if (this.tables.TryGetValue(tableName, out var table))
        {
            _vectorIndexFingerprints[VectorArtifactFileName(tableName, columnName)] =
                VectorIndexArtifact.ComputeFingerprint(table.Select(), columnName);
        }
    }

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

    /// <inheritdoc />
    /// <remarks>
    /// Issue #1056 finding 3: the only way into this field used to be the DI singleton, which is process-wide — a host
    /// running several databases had no public way to give each one its own index registry. The optimizer installed
    /// here wins over the registered one: <see cref="AttachOptionalProviders"/> and this class's artifact pass both
    /// read this field, so the parser and the persisted graphs of one database always speak to the same optimizer.
    /// </remarks>
    public void SetVectorQueryOptimizer(IVectorQueryOptimizer? optimizer)
    {
        _cachedVectorQueryOptimizer = optimizer;
        _sharedSqlParser?.SetVectorQueryOptimizer(optimizer);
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

                var rows = table.Select();
                var path = Path.Combine(_dbPath, fileName);
                var current = VectorIndexArtifact.ComputeFingerprint(rows, columnName);

                // Only a graph built from exactly these vectors may be persisted. Unknown provenance (no build seen by this
                // handle) or a vector column that changed since the build leaves no artifact at all, so the next open
                // rebuilds instead of trusting a graph that has fallen behind. Issue #963 (T027): a graph the write path
                // kept in step is current by construction, so it is persisted with the rows it now describes.
                bool keptInStep = optimizer.IsIndexInStep(table, tableName, columnName);
                if (!keptInStep &&
                    (!_vectorIndexFingerprints.TryGetValue(fileName, out var builtFrom) ||
                     !builtFrom.AsSpan().SequenceEqual(current)))
                {
                    _vectorIndexFingerprints.Remove(fileName);
                    this.storage.WriteBytes(path, []);
                    continue;
                }

                if (optimizer.TrySerializeIndex(tableName, columnName) is not { } payload)
                {
                    // Issue #963: nothing live to persist any more (an index a write dropped, or one with no stored form):
                    // an artifact this handle wrote earlier must not be restored by the next open.
                    if (_vectorIndexFingerprints.Remove(fileName))
                    {
                        this.storage.WriteBytes(path, []);
                    }

                    continue;
                }

                var algorithm = definition.Algorithm ?? "HNSW";
                var artifact = VectorIndexArtifact.Create(
                    algorithm,
                    optimizer.DescribeEngine(algorithm),
                    definition.Parameters,
                    columnName,
                    rows,
                    payload);

                this.storage.WriteBytes(path, artifact.ToBytes());
            }
        }

        // The database has no such index any more: an empty file is the "nothing here" marker, because IStorage has no
        // delete of its own. The names come from what this handle knows — the artifacts it built or restored — and never
        // from a listing of the database directory. Enumerating that directory was a filesystem oracle on the configured
        // root, and the file it returned was then written through: the sink, not the sanitizer, is what has to go. An
        // orphan left behind by a crash (written, then the process died before this pass) is ignored by the restore, which
        // only walks declared indexes, so it costs a file and never a wrong neighbour.
        foreach (var stale in _vectorIndexFingerprints.Keys.Where(name => !live.Contains(name)).ToList())
        {
            this.storage.WriteBytes(Path.Combine(_dbPath, stale), []);
            _vectorIndexFingerprints.Remove(stale);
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
                var fileName = VectorArtifactFileName(tableName, columnName);
                var path = Path.Combine(_dbPath, fileName);
                var bytes = this.storage.ReadBytes(path);
                if (bytes is not { Length: > 0 })
                {
                    continue;
                }

                var artifact = VectorIndexArtifact.TryParse(bytes);
                var algorithm = definition.Algorithm ?? "HNSW";
                if (artifact is null ||
                    !artifact.Matches(table.Select(), columnName) ||
                    !artifact.MatchesDefinition(algorithm, definition.Parameters, optimizer.DescribeEngine(algorithm)))
                {
                    // A read-only instance leaves the stale artifact where it is: the graph is simply not loaded, and the
                    // next read-write open clears it.
                    if (!isReadOnly)
                    {
                        this.storage.WriteBytes(path, []);
                    }

                    continue;
                }

                optimizer.LoadIndex(table, tableName, columnName, artifact.IndexType, artifact.Payload);

                // Remember what the restored graph describes, so the close-time pass can tell whether it is still true.
                _vectorIndexFingerprints[fileName] = artifact.Fingerprint;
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
