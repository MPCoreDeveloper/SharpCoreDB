// <copyright file="FixedWidthInlineDecodeTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// The inline variable-slot decode of a fixed-width record (session 133).
/// <para>
/// The inline encoding (flag 2) used to copy its payload into a temporary byte[] and decode that array, so
/// every variable column of every fixed-width point read allocated a throwaway array. It now decodes straight
/// from the slot span. These tests pin the values at every inline shape — an empty string, NULL, a short
/// inline string, an overflow string in the arena and an inline blob whose returned array must be the
/// caller's own copy — read back through a point lookup on the default (fixed-width, at-rest) table.
/// </para>
/// </summary>
public sealed class FixedWidthInlineDecodeTests : IAsyncDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly List<IDatabase> _dbs = [];
    private readonly List<string> _paths = [];

    public FixedWidthInlineDecodeTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var db in _dbs)
        {
            await db.DisposeAsync();
        }

        foreach (var path in _paths)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, true);
                }
            }
            catch
            {
                // Ignore cleanup errors.
            }
        }
    }

    private Database Create(string name, out string path)
    {
        path = Path.Combine(Path.GetTempPath(), $"SCDB_FixedWidthInline_{name}_{Guid.NewGuid():N}");
        _paths.Add(path);
        var db = (Database)_factory.Create(path, "fixed-width-inline-test-password");
        _dbs.Add(db);
        return db;
    }

    /// <summary>
    /// Empty, NULL, short inline, and long overflow strings all decode to the exact values written, before
    /// and after a reopen.
    /// </summary>
    [Fact]
    public void InlineStrings_EmptyNullShortAndOverflow_DecodeToTheWrittenValues()
    {
        var db = Create("strings", out var path);
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, b TEXT, c TEXT)");
        const string longValue = "a value long enough to leave the 24-byte inline budget and live in the overflow arena";
        db.ExecuteSQL(
            "INSERT INTO t (id, a, b, c) VALUES (1, '', NULL, 'short')");
        db.ExecuteSQL(
            $"INSERT INTO t (id, a, b, c) VALUES (2, '{longValue}', 'x', NULL)");

        foreach (var database in new[] { db, Reopen(path) })
        {
            var row1 = database.ExecuteQuery("SELECT a, b, c FROM t WHERE id = 1")[0];
            Assert.Equal(string.Empty, row1["a"]?.ToString());
            Assert.Same(DBNull.Value, row1["b"]);
            Assert.Equal("short", row1["c"]?.ToString());

            var row2 = database.ExecuteQuery("SELECT a, b, c FROM t WHERE id = 2")[0];
            Assert.Equal(longValue, row2["a"]?.ToString());
            Assert.Equal("x", row2["b"]?.ToString());
            Assert.Same(DBNull.Value, row2["c"]);
        }
    }

    /// <summary>
    /// An inline blob decodes to a byte array equal to what was written, and the returned array is the
    /// caller's own copy: mutating it must not change what the next read returns.
    /// </summary>
    [Fact]
    public void InlineBlob_DecodesToAnEqualCopy()
    {
        var db = Create("blob", out _);
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, payload BLOB)");
        var payload = new byte[] { 1, 2, 3, 4 };
        db.InsertBatch("t", [new Dictionary<string, object> { ["id"] = 1, ["payload"] = payload }]);

        var first = (byte[])db.ExecuteQuery("SELECT payload FROM t WHERE id = 1")[0]["payload"];
        Assert.Equal(payload, first);

        first[0] = 99;

        var second = (byte[])db.ExecuteQuery("SELECT payload FROM t WHERE id = 1")[0]["payload"];
        Assert.Equal(payload, second);
    }

    private Database Reopen(string path)
    {
        var reopened = (Database)_factory.Create(path, "fixed-width-inline-test-password");
        _dbs.Add(reopened);
        return reopened;
    }
}
