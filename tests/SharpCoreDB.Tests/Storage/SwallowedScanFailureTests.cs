// <copyright file="SwallowedScanFailureTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Storage;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Storage;
using SharpCoreDB.Storage.Scdb;
using Xunit;

/// <summary>
/// Issue #981 (outside review §1.5, recommendation 4): a read over a damaged file failed quietly. The page-based scan
/// skipped a record it could not decode and returned what it had (or nothing) when the scan threw, and ORDER BY
/// answered a sort that threw with the rows in insertion order. A detected fault became a wrong answer instead of an
/// error — the one place where the block checksum's refusal was undone on the read path. Each reference row of the
/// acceptance table proves the statement fails instead.
/// </summary>
public sealed class SwallowedScanFailureTests : IDisposable
{
    private const string Password = "swallowed-scan-password";

    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public SwallowedScanFailureTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"scdb_981_dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"scdb_981_sf_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch (IOException) { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch (IOException) { }
    }

    private IDatabase OpenAndSeed(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, Password);
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, n INTEGER)");
        db.ExecuteSQL("INSERT INTO t (id, n) VALUES (1, 10)");
        db.ExecuteSQL("INSERT INTO t (id, n) VALUES (2, 20)");
        db.ExecuteSQL("INSERT INTO t (id, n) VALUES (3, 30)");
        return db;
    }

    /// <summary>Writes one record the three-column schema cannot decode.</summary>
    private void InsertUndecodableRecord(IDatabase db)
    {
        Assert.True(((Database)db).TryGetTable("t", out var found));
        var table = Assert.IsType<Table>(found);
        table.EngineForTests.Insert("t", [0x7F, 0x01, 0x02]);
    }

    private static string Flatten(Exception exception)
    {
        var messages = new List<string>();
        for (var current = exception; current is not null; current = current.InnerException)
        {
            messages.Add(current.Message);
        }

        return string.Join(" | ", messages);
    }

    /// <summary>The record decode failure of either reader (scan wrapper or fixed-width codec).</summary>
    private static bool IsDecodeFailure(Exception exception)
    {
        var text = Flatten(exception);
        return text.Contains("could not be decoded", StringComparison.Ordinal)
            || text.Contains("fixed-width layout needs", StringComparison.Ordinal);
    }

    private static void FlipByte(string path, long position)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        stream.Position = position;
        int original = stream.ReadByte();
        stream.Position = position;
        stream.WriteByte((byte)(original ^ 0x01));
    }

    // Reference row 1: a scan over a table with one undecodable record — error, not a shorter row set.
    [Fact]
    public void Scan_UndecodableRecord_FailsStatement()
    {
        var db = OpenAndSeed(singleFile: false);
        try
        {
            InsertUndecodableRecord(db);

            var ex = Assert.ThrowsAny<Exception>(() => db.ExecuteQuery("SELECT id, n FROM t"));

            Assert.True(IsDecodeFailure(ex), $"Expected a decode failure, got: {Flatten(ex)}");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    // Reference row 2: the same through the single-file layout — error.
    [Fact]
    public void Scan_UndecodableRecord_FailsStatement_SingleFile()
    {
        long blockOffset;
        long blockLength;
        var db = OpenAndSeed(singleFile: true);
        try
        {
            var provider = db switch
            {
                Database directory => directory.StorageProviderForTests,
                SingleFileDatabase singleFileDatabase => singleFileDatabase.StorageProviderForTests,
                _ => null,
            };
            Assert.NotNull(provider);
            var metadata = provider!.GetBlockMetadata(BlockNames.Table("t", "data"));
            Assert.NotNull(metadata);
            blockOffset = metadata!.Offset;
            blockLength = metadata.Size;
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        // Flip one byte inside the table's data block: its checksum no longer matches.

        FlipByte(_scdbPath, blockOffset + Math.Max(1, blockLength / 2));

        var reopened = _factory.Create(_scdbPath, Password);
        try
        {
            Assert.ThrowsAny<Exception>(() => reopened.ExecuteQuery("SELECT id, n FROM t"));
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    // Reference row 3: an ORDER BY whose comparison throws — error, not insertion order.
    [Theory]
    [InlineData(false)]
    public void OrderBy_ComparisonFails_FailsStatement(bool singleFile)
    {
        var db = OpenAndSeed(singleFile);
        try
        {
            Assert.True(((Database)db).TryGetTable("t", out var found));
            var table = Assert.IsType<Table>(found);

            Table.OrderingComparerOverride = Comparer<object?>.Create(static (_, _) =>
                throw new InvalidOperationException("injected comparer failure"));
            try
            {
                // Table.Select is the engine path whose ApplyOrdering swallowed the failed sort and returned the rows
                // in insertion order (Table.QueryHelpers.cs).
                var ex = Assert.ThrowsAny<Exception>(() => table.Select(null, "n", asc: true));

                Assert.Contains("ORDER BY n could not sort", Flatten(ex), StringComparison.Ordinal);
            }
            finally
            {
                Table.OrderingComparerOverride = null;
            }
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    // Reference row 4: SELECT SUM(n) over a table with an undecodable row — error.
    [Fact]
    public void Aggregate_UndecodableRow_FailsStatement()
    {
        var db = OpenAndSeed(singleFile: false);
        try
        {
            InsertUndecodableRecord(db);

            var ex = Assert.ThrowsAny<Exception>(() => db.ExecuteQuery("SELECT SUM(n) FROM t"));

            Assert.True(IsDecodeFailure(ex), $"Expected a decode failure, got: {Flatten(ex)}");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }
}
