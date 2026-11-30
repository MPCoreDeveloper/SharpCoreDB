// <copyright file="PageBasedAdapterTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Storage;
using SharpCoreDB.Storage.Scdb;
using Xunit;

/// <summary>
/// Pins the <see cref="PageBasedAdapter"/> contract — the page-based storage engine's window onto a single-file
/// database: a record inserted through it is readable by its storage reference, an update keeps the reference
/// valid, a delete releases the record, the metrics count what happened, and the table metadata survives a
/// reopen. Up to 2.1.4 this adapter had no test at all (0% covered).
/// </summary>
public sealed class PageBasedAdapterTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"SCDB_PageAdapter_{Guid.NewGuid():N}.scdb");
    private static readonly DatabaseOptions Options = new() { StorageMode = StorageMode.SingleFile, PageSize = 4096 };

    public void Dispose()
    {
        try { if (File.Exists(_path)) File.Delete(_path); } catch { }
    }

    [Fact]
    public void Insert_ThenRead_RoundTripsTheRecord()
    {
        using var adapter = PageBasedAdapter.Open(_path, Options);
        byte[] data = [1, 2, 3, 4, 5];

        long reference = adapter.Insert("t", data);

        Assert.Equal(data, adapter.Read("t", reference));
    }

    [Fact]
    public void Read_UnknownTable_ReturnsNull()
    {
        using var adapter = PageBasedAdapter.Open(_path, Options);
        long reference = adapter.Insert("t", [1, 2, 3]);

        Assert.Null(adapter.Read("other", reference));
    }

    [Fact]
    public void InsertBatch_ReturnsOneReferencePerBlock_AndAllReadBack()
    {
        using var adapter = PageBasedAdapter.Open(_path, Options);
        byte[] first = [10, 11];
        byte[] second = [20, 21, 22];

        long[] references = adapter.InsertBatch("t", [first, second]);

        Assert.Equal(2, references.Length);
        Assert.Equal(first, adapter.Read("t", references[0]));
        Assert.Equal(second, adapter.Read("t", references[1]));
        Assert.Empty(adapter.InsertBatch("t", []));
    }

    [Fact]
    public void Insert_NullData_Throws()
    {
        using var adapter = PageBasedAdapter.Open(_path, Options);
        Assert.Throws<ArgumentNullException>(() => adapter.Insert("t", null!));
        Assert.Throws<ArgumentNullException>(() => adapter.InsertBatch("t", null!));
    }

    [Fact]
    public void Update_ShorterAndLongerRecord_KeepsTheReferenceAndReadsTheNewValue()
    {
        using var adapter = PageBasedAdapter.Open(_path, Options);
        long reference = adapter.Insert("t", [1, 2, 3, 4, 5, 6, 7, 8]);

        Assert.Equal(reference, adapter.Update("t", reference, [9]));
        Assert.Equal(new byte[] { 9 }, adapter.Read("t", reference));

        byte[] grown = [.. Enumerable.Range(0, 20).Select(i => (byte)i)];
        Assert.Equal(reference, adapter.Update("t", reference, grown));
        Assert.Equal(grown, adapter.Read("t", reference));
        Assert.True(adapter.TryUpdateInPlace("t", reference, [7, 7]));
        Assert.Equal(new byte[] { 7, 7 }, adapter.Read("t", reference));
    }

    [Fact]
    public void Update_MissingPage_Throws()
    {
        using var adapter = PageBasedAdapter.Open(_path, Options);
        long reference = adapter.Insert("t", [1]);

        Assert.Throws<InvalidOperationException>(() => adapter.Update("other", reference, [2]));
    }

    [Fact]
    public void Delete_ThenRead_ReturnsNull_AndGetAllRecordsSkipsIt()
    {
        using var adapter = PageBasedAdapter.Open(_path, Options);
        long first = adapter.Insert("t", [1]);
        long second = adapter.Insert("t", [2]);

        adapter.Delete("t", first);

        Assert.Null(adapter.Read("t", first));
        Assert.Equal(new byte[] { 2 }, adapter.Read("t", second));
        Assert.Single(adapter.GetAllRecords("t"));
    }

    [Fact]
    public void GetAllRecords_ListsEveryLiveRecordInInsertionOrder()
    {
        using var adapter = PageBasedAdapter.Open(_path, Options);
        adapter.Insert("t", [1]);
        adapter.Insert("t", [2]);
        adapter.Insert("t", [3]);

        Assert.Equal(
            new[] { new byte[] { 1 }, new byte[] { 2 }, new byte[] { 3 } },
            adapter.GetAllRecords("t").Select(r => r.data));
        Assert.Empty(adapter.GetAllRecords("no-such-table"));
    }

    [Fact]
    public void GetMetrics_CountsEveryOperation()
    {
        using var adapter = PageBasedAdapter.Open(_path, Options);
        long reference = adapter.Insert("t", [1, 2]);
        adapter.InsertBatch("t", [[3], [4]]);
        adapter.Read("t", reference);
        adapter.Update("t", reference, [5]);
        adapter.Delete("t", reference);

        StorageEngineMetrics metrics = adapter.GetMetrics();
        Assert.Equal(3, metrics.TotalInserts);
        Assert.Equal(1, metrics.TotalReads);
        Assert.Equal(1, metrics.TotalUpdates);
        Assert.Equal(1, metrics.TotalDeletes);
        Assert.True(metrics.BytesWritten > 0);
        Assert.True(metrics.BytesRead > 0);
        Assert.Equal(StorageEngineType.PageBased, adapter.EngineType);
    }

    [Fact]
    public async Task Transactions_BeginCommitAndRollback_TrackTheState()
    {
        using var adapter = PageBasedAdapter.Open(_path, Options);

        Assert.Throws<InvalidOperationException>(() => adapter.Rollback());
        Assert.Throws<InvalidOperationException>(() => adapter.CommitAsync().GetAwaiter().GetResult());

        adapter.BeginTransaction();
        Assert.True(adapter.IsInTransaction);
        Assert.Throws<InvalidOperationException>(() => adapter.BeginTransaction());
        await adapter.CommitAsync();
        Assert.False(adapter.IsInTransaction);

        adapter.BeginTransaction();
        adapter.Rollback();
        Assert.False(adapter.IsInTransaction);
        adapter.Flush();
    }

    [Fact]
    public void Dispose_ThenInsert_Throws()
    {
        var adapter = PageBasedAdapter.Open(_path, Options);
        adapter.Dispose();
        adapter.Dispose(); // idempotent

        Assert.Throws<ObjectDisposedException>(() => adapter.Insert("t", [1]));
        Assert.Throws<ObjectDisposedException>(() => adapter.Read("t", 0));
        Assert.Throws<ObjectDisposedException>(() => adapter.Flush());
    }

    [Fact]
    public void Reopen_SeesThePersistedTableAndItsRecords()
    {
        long reference;
        using (var adapter = PageBasedAdapter.Open(_path, Options))
        {
            reference = adapter.Insert("t", [42, 43]);
        }

        using var reopened = PageBasedAdapter.Open(_path, Options);
        Assert.Equal(new byte[] { 42, 43 }, reopened.Read("t", reference));
        Assert.Single(reopened.GetAllRecords("t"));
    }
}
