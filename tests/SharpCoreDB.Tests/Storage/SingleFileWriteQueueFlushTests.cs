// <copyright file="SingleFileWriteQueueFlushTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Storage;

using SharpCoreDB.Storage;
using System.Text;

/// <summary>
/// Issue #921, the candidate behind the intermittent `singlefile-legacy-json` reopen failure: a flush that raced a
/// queued write could clear the pending flag while that write was still in the queue, so the following `FlushAsync()`
/// early-returned, the registry was never persisted with the new block offset, and a reopen read the previous block —
/// `UPDATE t SET tag = ''` came back as the old `'c3'`.
/// <para>
/// The invariant pinned here: once the writers stop and one flush returns, nothing is left pending
/// (<see cref="SingleFileStorageProvider.HasPendingChanges"/> is false) and every block a writer last wrote is what a
/// reopened provider reads.
/// </para>
/// </summary>
public sealed class SingleFileWriteQueueFlushTests : IDisposable
{
    private readonly string _root;

    public SingleFileWriteQueueFlushTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"SCDB_FlushRace_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private static DatabaseOptions Options => new() { StorageMode = StorageMode.SingleFile, PageSize = 4096 };

    [Fact]
    public async Task FlushesRacingConcurrentWrites_LeaveNoQueuedWriteBehind()
    {
        var path = Path.Combine(_root, "race.scdb");
        const int writers = 4;
        const int rounds = 150;

        using (var provider = SingleFileStorageProvider.Open(path, Options))
        {
            var stop = new CancellationTokenSource();
            var writeTasks = Enumerable.Range(0, writers).Select(w => Task.Run(async () =>
            {
                for (var i = 0; i < rounds; i++)
                {
                    await provider.WriteBlockAsync($"block-{w}", Encoding.UTF8.GetBytes($"value-{w}-{i}"));
                    await Task.Yield();
                }
            })).ToArray();

            var flushTask = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    await provider.FlushAsync();
                    await Task.Yield();
                }
            });

            await Task.WhenAll(writeTasks);
            await stop.CancelAsync();
            await flushTask;

            // One flush after the writers finished has to be enough: the flag says whether anything is still pending,
            // and a flush that returned must have left nothing behind it.
            await provider.ForceFlushAsync();
            Assert.False(provider.HasPendingChanges, "ForceFlushAsync returned while writes were still pending");
        }

        // Reopened: every block holds the last value its writer wrote (a lost registry update would show the
        // previous block's bytes, or no block at all).
        using (var reopened = SingleFileStorageProvider.Open(path, Options))
        {
            for (var w = 0; w < writers; w++)
            {
                var bytes = await reopened.ReadBlockAsync($"block-{w}");
                Assert.Equal($"value-{w}-{rounds - 1}", Encoding.UTF8.GetString(bytes));
            }
        }
    }
}
