// <copyright file="SyncTimestampValueTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// <c>SYNC_TIMESTAMP()</c> inside <c>INSERT … VALUES</c> or an <c>UPDATE … SET</c> was stored as its own text, so a
/// BIGINT column refused it with <c>Invalid value 'SYNC_TIMESTAMP()' for data type Long</c>. The Sync provider's
/// change-tracking triggers write exactly that, so every insert into a tracked table failed. The function is now
/// evaluated wherever an expression is, as UTC ticks. Both layouts, with a reopen.
/// </summary>
public sealed class SyncTimestampValueTests : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_SyncTs_{Guid.NewGuid():N}");

    public SyncTimestampValueTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _provider = services.BuildServiceProvider();
        _factory = _provider.GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public static TheoryData<bool> Layouts => new() { false, true };

    public void Dispose()
    {
        _provider.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A file still held by the OS is left to the temp folder's own cleanup.
        }
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void SyncTimestamp_InValuesSetAndTriggers_IsStoredAsTicks(bool singleFile)
    {
        long before = DateTimeOffset.UtcNow.Ticks;
        var db = Open(singleFile);
        db.ExecuteSQL("CREATE TABLE tr (id INTEGER PRIMARY KEY, ts BIGINT, changed DATETIME)");
        db.ExecuteSQL("INSERT INTO tr (id, ts, changed) VALUES (1, SYNC_TIMESTAMP(), CURRENT_TIMESTAMP)");
        db.ExecuteSQL("INSERT OR REPLACE INTO [tr] ([id], [ts], [changed]) VALUES (2, SYNC_TIMESTAMP(), CURRENT_TIMESTAMP)");

        db.ExecuteSQL("CREATE TABLE u (id INTEGER PRIMARY KEY, name TEXT)");
        db.ExecuteSQL("CREATE TRIGGER tr_ins AFTER INSERT ON u BEGIN " +
            "INSERT OR REPLACE INTO [tr] ([id], [ts], [changed]) VALUES (NEW.[id], SYNC_TIMESTAMP(), CURRENT_TIMESTAMP); END");
        db.ExecuteSQL("INSERT INTO u (id, name) VALUES (10, 'a')");

        db.ExecuteSQL("UPDATE tr SET ts = 0 WHERE id = 2");
        db.ExecuteSQL("UPDATE tr SET ts = SYNC_TIMESTAMP() WHERE id = 2");
        (db as IDisposable)?.Dispose();

        db = Open(singleFile);
        try
        {
            long after = DateTimeOffset.UtcNow.Ticks;
            var stamps = db.ExecuteQuery("SELECT id, ts FROM tr ORDER BY id")
                .Select(row => (Id: Convert.ToInt64(row["id"]), Ts: row["ts"]))
                .ToList();

            Assert.Equal([1L, 2L, 10L], stamps.Select(static s => s.Id));
            Assert.All(stamps, s =>
            {
                var ticks = Assert.IsType<long>(s.Ts);
                Assert.InRange(ticks, before, after);
            });
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(Layouts))]
    public void SyncTimestamp_WithAnArgument_IsRefused(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE tr (id INTEGER PRIMARY KEY, ts BIGINT)");
            var error = Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO tr (id, ts) VALUES (1, SYNC_TIMESTAMP(5))"));
            Assert.Contains("sync_timestamp", error.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private IDatabase Open(bool singleFile) => singleFile
        ? _factory.CreateWithOptions(Path.Combine(_root, "sync.scdb"), "pw", DatabaseOptions.CreateSingleFileDefault())
        : _factory.Create(Path.Combine(_root, "sync"), "pw");
}
