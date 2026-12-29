// <copyright file="RegistryFlushTransactionBoundaryTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Storage;

using SharpCoreDB.Storage;
using System.Text;
using Xunit;

/// <summary>
/// Issue #970 follow-up: a registry snapshot that has cleared its dirty count must finish writing before transaction
/// startup captures an undo image or rollback finalization discards one.
/// </summary>
public sealed class RegistryFlushTransactionBoundaryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_registry_tx_boundary_{Guid.NewGuid():N}");

    public RegistryFlushTransactionBoundaryTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // Cleanup is best-effort.
        }
    }

    private static DatabaseOptions Options => new() { StorageMode = StorageMode.SingleFile, PageSize = 4096 };

    [Fact]
    public async Task BeginTransaction_WaitsForInFlightRegistrySnapshot_BeforeCapturingUndoImage()
    {
        var path = Path.Combine(_root, "registry-race.scdb");
        var provider = SingleFileStorageProvider.Open(path, Options);
        var snapshotReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSnapshot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var providerDisposed = false;

        try
        {
            var original = Encoding.UTF8.GetBytes("before-transaction");
            var expected = Encoding.UTF8.GetBytes("after-first-update");
            await provider.WriteBlockAsync("state", original);
            await provider.ForceFlushAsync();

            var pauseNextSnapshot = 1;
            provider.BlockRegistry.RegistrySnapshotReadyForTesting = async () =>
            {
                if (Interlocked.Exchange(ref pauseNextSnapshot, 0) == 1)
                {
                    snapshotReady.TrySetResult();
                    await releaseSnapshot.Task;
                }
            };

            await provider.WriteBlockAsync("state", expected);
            await provider.FlushPendingWritesAsync(flushToDisk: false);
            Assert.True(provider.BlockRegistry.HasDirtyEntries);

            var registryFlush = provider.BlockRegistry.FlushAsync();
            await snapshotReady.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var beginStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var beginTransaction = Task.Run(() =>
            {
                beginStarted.TrySetResult();
                provider.BeginTransaction();
            });
            await beginStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(TimeSpan.FromMilliseconds(100));

            Assert.False(
                beginTransaction.IsCompleted,
                "BEGIN captured the undo image while an older registry snapshot was still waiting to reach the file.");

            releaseSnapshot.TrySetResult();
            await Task.WhenAll(registryFlush, beginTransaction);
            provider.BlockRegistry.RegistrySnapshotReadyForTesting = null;

            await provider.DisposeAsync();
            providerDisposed = true;

            using var reopened = SingleFileStorageProvider.Open(path, Options);
            var actual = await reopened.ReadBlockAsync("state");
            Assert.NotNull(actual);
            Assert.Equal(expected, actual);
        }
        finally
        {
            releaseSnapshot.TrySetResult();
            provider.BlockRegistry.RegistrySnapshotReadyForTesting = null;
            if (!providerDisposed)
            {
                await provider.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task RollbackFlush_WaitsForInFlightRegistrySnapshot_BeforeDiscardingUndoImage()
    {
        var path = Path.Combine(_root, "rollback-registry-race.scdb");
        var crashCopy = Path.Combine(_root, "crash-copy.scdb");
        var provider = SingleFileStorageProvider.Open(path, Options);
        var snapshotReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSnapshot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var providerDisposed = false;

        try
        {
            var original = Encoding.UTF8.GetBytes("original-state");
            var uncommitted = Encoding.UTF8.GetBytes("uncommitted!");
            await provider.WriteBlockAsync("state", original);
            await provider.ForceFlushAsync();

            provider.BeginTransaction();
            await provider.WriteBlockAsync("state", uncommitted);
            await provider.ForceFlushAsync();
            provider.RollbackTransactionKeepingUndoCapture();

            var pauseNextSnapshot = 1;
            provider.BlockRegistry.RegistrySnapshotReadyForTesting = async () =>
            {
                if (Interlocked.Exchange(ref pauseNextSnapshot, 0) == 1)
                {
                    snapshotReady.TrySetResult();
                    await releaseSnapshot.Task;
                }
            };

            await provider.WriteBlockAsync("state", original);
            await provider.FlushPendingWritesAsync(flushToDisk: false);
            var registryFlush = provider.BlockRegistry.FlushAsync();
            await snapshotReady.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var finishRollback = Task.Run(() =>
            {
                provider.FlushRolledBackState();
                provider.DiscardTransactionUndoImage();
            });
            await Task.Delay(TimeSpan.FromMilliseconds(100));
            var completedBeforeRelease = finishRollback.IsCompleted;

            File.Copy(path, crashCopy, overwrite: true);
            if (File.Exists(path + ".txn.bak"))
            {
                File.Copy(path + ".txn.bak", crashCopy + ".txn.bak", overwrite: true);
            }

            releaseSnapshot.TrySetResult();
            await Task.WhenAll(registryFlush, finishRollback);
            provider.BlockRegistry.RegistrySnapshotReadyForTesting = null;

            await provider.DisposeAsync();
            providerDisposed = true;

            using var reopened = SingleFileStorageProvider.Open(crashCopy, Options);
            var actual = await reopened.ReadBlockAsync("state");
            Assert.NotNull(actual);
            Assert.Equal(original, actual);
            Assert.False(
                completedBeforeRelease,
                "ROLLBACK discarded its undo image while the registry snapshot was still waiting to reach the file.");
        }
        finally
        {
            releaseSnapshot.TrySetResult();
            provider.BlockRegistry.RegistrySnapshotReadyForTesting = null;
            if (!providerDisposed)
            {
                await provider.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task BeginTransaction_FlushesRegistryChangesQueuedDuringEarlierSnapshot()
    {
        var path = Path.Combine(_root, "registry-generation-race.scdb");
        var provider = SingleFileStorageProvider.Open(path, Options);
        var firstSnapshotReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondSnapshotReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirstSnapshot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondSnapshot = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var providerDisposed = false;

        try
        {
            var initial = Encoding.UTF8.GetBytes("initial-state");
            var firstUpdate = Encoding.UTF8.GetBytes("first-update!");
            var concurrentUpdate = Encoding.UTF8.GetBytes("concurrent-upd");
            await provider.WriteBlockAsync("state", initial);
            await provider.ForceFlushAsync();

            var snapshotNumber = 0;
            provider.BlockRegistry.RegistrySnapshotReadyForTesting = async () =>
        {
            switch (Interlocked.Increment(ref snapshotNumber))
            {
                case 1:
                    firstSnapshotReady.TrySetResult();
                    await releaseFirstSnapshot.Task;
                    break;
                case 2:
                    secondSnapshotReady.TrySetResult();
                    await releaseSecondSnapshot.Task;
                    break;
            }
        };

            await provider.WriteBlockAsync("state", firstUpdate);
            await provider.FlushPendingWritesAsync(flushToDisk: false);
            var firstRegistryFlush = provider.BlockRegistry.FlushAsync();
            await firstSnapshotReady.Task.WaitAsync(TimeSpan.FromSeconds(10));

            await provider.WriteBlockAsync("state", concurrentUpdate);
            await provider.FlushPendingWritesAsync(flushToDisk: false);

            var beginStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var beginTransaction = Task.Run(() =>
            {
                beginStarted.TrySetResult();
                provider.BeginTransaction();
            });
            await beginStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

            releaseFirstSnapshot.TrySetResult();
            await secondSnapshotReady.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var completedBeforeSecondSnapshot = beginTransaction.IsCompleted;
            releaseSecondSnapshot.TrySetResult();

            await Task.WhenAll(firstRegistryFlush, beginTransaction);
            provider.BlockRegistry.RegistrySnapshotReadyForTesting = null;
            await provider.DisposeAsync();
            providerDisposed = true;

            using var reopened = SingleFileStorageProvider.Open(path, Options);
            var actual = await reopened.ReadBlockAsync("state");
            Assert.NotNull(actual);
            Assert.Equal(concurrentUpdate, actual);
            Assert.False(
                completedBeforeSecondSnapshot,
                "BEGIN returned before the registry generation queued during an earlier snapshot was written.");
        }
        finally
        {
            releaseFirstSnapshot.TrySetResult();
            releaseSecondSnapshot.TrySetResult();
            provider.BlockRegistry.RegistrySnapshotReadyForTesting = null;
            if (!providerDisposed)
            {
                await provider.DisposeAsync();
            }
        }
    }
}
