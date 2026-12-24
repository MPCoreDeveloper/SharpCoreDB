// <copyright file="Storage.Savepoints.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;

/// <summary>
/// Transaction savepoints for the directory layout (issue #789, item E2). A directory transaction is write-behind:
/// appends, in-place overwrites and delete tombstones are held in the Storage transaction buffers until commit, so a
/// savepoint is a snapshot of those buffers. Restoring the snapshot rolls the transaction back to the state it had
/// when the savepoint was defined; the commit afterwards applies exactly that state.
/// </summary>
public partial class Storage
{
    /// <summary>Deep copy of the transaction buffers at one savepoint.</summary>
    internal sealed class TransactionSavepointState
    {
        public required Dictionary<string, List<(byte[] Data, long Position)>> Appends { get; init; }

        public required Dictionary<string, long> FileLengths { get; init; }

        public required long PendingAppendBytes { get; init; }

        public required long AppendBufferSinceTimestamp { get; init; }

        public required Dictionary<string, Dictionary<long, byte[]>> Overwrites { get; init; }

        public required Dictionary<string, List<long>> Tombstones { get; init; }

        public required Dictionary<(string Path, int SlotSize), List<long>> UniformTombstones { get; init; }

        public required Dictionary<string, long> FileBaseLengths { get; init; }

        public required HashSet<string> HeaderPendingFiles { get; init; }
    }

    /// <summary>Captures the buffered transaction state for a savepoint.</summary>
    /// <returns>The snapshot to pass to <see cref="RestoreTransactionSavepoint"/>.</returns>
    internal TransactionSavepointState CaptureTransactionSavepoint()
    {
        lock (appendLock)
        {
            var appends = new Dictionary<string, List<(byte[] Data, long Position)>>(bufferedAppends.Count);
            foreach (var (path, list) in bufferedAppends)
            {
                appends[path] = new List<(byte[] Data, long Position)>(list);
            }

            var overwrites = new Dictionary<string, Dictionary<long, byte[]>>(bufferedOverwrites.Count, StringComparer.Ordinal);
            foreach (var (path, map) in bufferedOverwrites)
            {
                overwrites[path] = new Dictionary<long, byte[]>(map);
            }

            var tombstones = new Dictionary<string, List<long>>(StringComparer.Ordinal);
            foreach (var (path, list) in bufferedTombstones)
            {
                tombstones[path] = new List<long>(list);
            }

            var uniformTombstones = new Dictionary<(string Path, int SlotSize), List<long>>();
            foreach (var (tombstoneKey, list) in bufferedUniformTombstones)
            {
                uniformTombstones[tombstoneKey] = new List<long>(list);
            }

            return new TransactionSavepointState
            {
                Appends = appends,
                FileLengths = new Dictionary<string, long>(cachedFileLengths),
                PendingAppendBytes = pendingAppendBytes,
                AppendBufferSinceTimestamp = appendBufferSinceTimestamp,
                Overwrites = overwrites,
                Tombstones = tombstones,
                UniformTombstones = uniformTombstones,
                FileBaseLengths = new Dictionary<string, long>(bufferedFileBaseLengths, StringComparer.Ordinal),
                HeaderPendingFiles = new HashSet<string>(headerPendingFiles, StringComparer.Ordinal),
            };
        }
    }

    /// <summary>Restores the buffered transaction state captured at a savepoint.</summary>
    /// <param name="state">The snapshot from <see cref="CaptureTransactionSavepoint"/>.</param>
    internal void RestoreTransactionSavepoint(TransactionSavepointState state)
    {
        lock (appendLock)
        {
            bufferedAppends.Clear();
            foreach (var (path, list) in state.Appends)
            {
                bufferedAppends[path] = new List<(byte[] Data, long Position)>(list);
            }

            cachedFileLengths.Clear();
            foreach (var (path, length) in state.FileLengths)
            {
                cachedFileLengths[path] = length;
            }

            pendingAppendBytes = state.PendingAppendBytes;
            appendBufferSinceTimestamp = state.AppendBufferSinceTimestamp;

            bufferedOverwrites.Clear();
            foreach (var (path, map) in state.Overwrites)
            {
                bufferedOverwrites[path] = new Dictionary<long, byte[]>(map);
            }

            bufferedTombstones.Clear();
            foreach (var (path, list) in state.Tombstones)
            {
                bufferedTombstones[path] = new List<long>(list);
            }

            bufferedUniformTombstones.Clear();
            foreach (var (tombstoneKey, list) in state.UniformTombstones)
            {
                bufferedUniformTombstones[tombstoneKey] = new List<long>(list);
            }

            bufferedFileBaseLengths.Clear();
            foreach (var (path, length) in state.FileBaseLengths)
            {
                bufferedFileBaseLengths[path] = length;
            }

            headerPendingFiles.Clear();
            foreach (var file in state.HeaderPendingFiles)
            {
                headerPendingFiles.Add(file);
            }
        }
    }
}
