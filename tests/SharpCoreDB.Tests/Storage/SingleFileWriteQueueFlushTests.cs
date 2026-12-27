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

    /// <summary>
    /// Issue #921, the failing order itself: a write queued while a flush is in its tail — after the flush drained its
    /// queue, before the pending flag is decided — must be persisted by that flush, not left behind it. The seam
    /// (<see cref="SingleFileStorageProvider.FlushTailForTesting"/>) places the write in that window in a fixed order.
    /// </summary>
    [Fact]
    public async Task AWriteQueuedWhileAFlushIsInItsTail_IsPersistedByThatFlush()
    {
        var path = Path.Combine(_root, "tail.scdb");
        var late = Encoding.UTF8.GetBytes("late-value");

        using (var provider = SingleFileStorageProvider.Open(path, Options))
        {
            await provider.WriteBlockAsync("seed", Encoding.UTF8.GetBytes("seed-value"));

            var inTail = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseTail = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            provider.FlushTailForTesting = async () =>
            {
                inTail.TrySetResult(true);
                await releaseTail.Task;
            };

            var flush = provider.FlushAsync();

            // The flush has drained its queue and is in its tail; the write below lands in the race window.
            _ = await inTail.Task;
            await provider.WriteBlockAsync("late", late);
            releaseTail.TrySetResult(true);

            await flush;
            provider.FlushTailForTesting = null;

            // The flush that returned carried that write: the registry the file holds names its block. Left behind,
            // the block would only be queued, the registry snapshot still the previous one, and a reopen would read
            // the previous value (the reported `UPDATE t SET tag = ''` coming back as 'c3').
            using var snapshot = new BlockRegistry(provider);
            snapshot.Reload(provider.RootRegistryOffset, provider.RootRegistryLength);
            Assert.True(
                snapshot.TryGetBlock("late", out _),
                "the write queued in the flush's tail was not persisted by the flush that returned");
        }

        using (var reopened = SingleFileStorageProvider.Open(path, Options))
        {
            Assert.Equal(late, await reopened.ReadBlockAsync("late"));
        }
    }

    /// <summary>
    /// Issue #993 (the coverage-run failure of this class): the same tail window, with the write-behind worker holding
    /// a dequeued batch of its own — the queue reads empty and the registry is not dirty yet, while that batch is on
    /// its way to disk. Decided without the write-batch lock, the flush answered "nothing pending" in that window,
    /// cleared the pending flag and returned with the tail write off the registry snapshot on disk. The seams park the
    /// flush at its pending decision and the worker between dequeue and commit, so the order is fixed.
    /// </summary>
    [Fact]
    public async Task AWriteQueuedWhileTheWorkerHoldsADequeuedBatch_IsNotLostByTheFlushThatReturns()
    {
        var path = Path.Combine(_root, "tail-worker.scdb");
        var late = Encoding.UTF8.GetBytes("late-value");

        using (var provider = SingleFileStorageProvider.Open(path, Options))
        {
            await provider.WriteBlockAsync("seed", Encoding.UTF8.GetBytes("seed-value"));

            var inTail = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseTail = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            provider.FlushTailForTesting = async () =>
            {
                inTail.TrySetResult(true);
                await releaseTail.Task;
            };

            var flush = provider.FlushAsync();

            // The flush has drained its queue, the header is written and it is parked before its pending decision.
            _ = await inTail.Task;

            using var parked = new ManualResetEventSlim(false);
            using var proceed = new ManualResetEventSlim(false);
            provider.WriteBatchDequeuedForTesting = () =>
            {
                parked.Set();
                proceed.Wait(TimeSpan.FromSeconds(30));
            };

            await provider.WriteBlockAsync("late", late);
            Assert.True(parked.Wait(TimeSpan.FromSeconds(10)), "the write worker did not dequeue the tail write");

            // The flush decides "anything left?" now — with the worker holding the dequeued, uncommitted batch.
            releaseTail.TrySetResult(true);
            await Task.Delay(TimeSpan.FromMilliseconds(400));
            proceed.Set();
            await flush;
            provider.WriteBatchDequeuedForTesting = null;
            provider.FlushTailForTesting = null;

            using var snapshot = new BlockRegistry(provider);
            snapshot.Reload(provider.RootRegistryOffset, provider.RootRegistryLength);
            Assert.True(
                snapshot.TryGetBlock("late", out _),
                "the write queued in the flush's tail was not persisted by the flush that returned (issue #993)");
        }

        using (var reopened = SingleFileStorageProvider.Open(path, Options))
        {
            Assert.Equal(late, await reopened.ReadBlockAsync("late"));
        }
    }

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
