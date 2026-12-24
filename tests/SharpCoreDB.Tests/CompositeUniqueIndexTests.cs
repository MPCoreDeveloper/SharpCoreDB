// <copyright file="CompositeUniqueIndexTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

namespace SharpCoreDB.Tests;

/// <summary>
/// Issue #910: <c>CREATE UNIQUE INDEX ux ON t (a, b)</c> was not enforced on the directory layout — a second row with
/// the same <c>(a, b)</c> was accepted, and <c>INSERT … ON CONFLICT (a, b) DO UPDATE</c> never found its conflict. The
/// composite index definition now feeds the same tuple check a composite <c>UNIQUE</c> constraint runs
/// (<c>Table.UniqueKeys.CompositeUniqueConstraints</c>), on INSERT, on UPDATE and in the conflict lookup, with the
/// leading column indexed for the candidate list. Single-file storage already enforced it and stays the parity target.
/// </summary>
public sealed class CompositeUniqueIndexTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root;

    public CompositeUniqueIndexTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _root = Path.Combine(Path.GetTempPath(), $"SCDB_CompositeUniqueIndex_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
        catch
        {
            // best effort
        }
    }

    private string NewPath(string mode)
    {
        var path = Path.Combine(_root, mode == "single-file" ? $"ux_{Guid.NewGuid():N}.scdb" : $"ux_{Guid.NewGuid():N}");
        if (mode != "single-file")
        {
            Directory.CreateDirectory(path);
        }

        return path;
    }

    // Encrypted (the factory default), so the reopen case opens the same database with the same password.
    private IDatabase Open(string path) => _factory.Create(path, "pw", isReadOnly: false);

    private static void CreateTable(IDatabase db)
    {
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, b TEXT)");
        db.ExecuteSQL("CREATE UNIQUE INDEX ux ON t (a, b)");
    }

    private static string[] Rows(IDatabase db) =>
        [.. db.ExecuteQuery("SELECT id, a, b FROM t ORDER BY id").Select(r => $"{r["id"]}:{r["a"]}:{r["b"]}")];

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public async Task Insert_RepeatingACompositeUniqueIndexKey_IsRefused(string mode)
    {
        await using IDatabase db = Open(NewPath(mode));
        CreateTable(db);
        db.ExecuteSQL("INSERT INTO t (id, a, b) VALUES (1, 'a', 'x')");

        var error = Assert.Throws<InvalidOperationException>(
            () => db.ExecuteSQL("INSERT INTO t (id, a, b) VALUES (2, 'a', 'x')"));

        // Directory: "Duplicate key value (a, x) violates unique constraint on columns (a, b)";
        // single-file: "UNIQUE constraint failed: t.a, t.b" — both name the tuple that collided.
        Assert.True(
            error.Message.Contains("unique constraint", StringComparison.OrdinalIgnoreCase),
            $"Unexpected message: {error.Message}");
        Assert.Equal(["1:a:x"], Rows(db));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public async Task Insert_SharingOnlyTheLeadingColumn_IsAccepted(string mode)
    {
        // The index is on the tuple, not on the first column: registering the leading column as unique would refuse a
        // row SQLite allows.
        await using IDatabase db = Open(NewPath(mode));
        CreateTable(db);

        db.ExecuteSQL("INSERT INTO t (id, a, b) VALUES (1, 'a', 'x')");
        db.ExecuteSQL("INSERT INTO t (id, a, b) VALUES (2, 'a', 'y')");
        db.ExecuteSQL("INSERT INTO t (id, a, b) VALUES (3, 'b', 'x')");

        Assert.Equal(["1:a:x", "2:a:y", "3:b:x"], Rows(db));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public async Task Insert_RepeatingTheKeyAfterAReopen_IsStillRefused(string mode)
    {
        // The definition is replayed from the catalogue on open; the enforcement has to come back with it.
        var path = NewPath(mode);
        await using (IDatabase db = Open(path))
        {
            CreateTable(db);
            db.ExecuteSQL("INSERT INTO t (id, a, b) VALUES (1, 'a', 'x')");
        }

        await using IDatabase reopened = Open(path);

        Assert.Throws<InvalidOperationException>(
            () => reopened.ExecuteSQL("INSERT INTO t (id, a, b) VALUES (2, 'a', 'x')"));
        Assert.Equal(["1:a:x"], Rows(reopened));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public async Task Upsert_OnTheCompositeIndexKey_UpdatesTheExistingRow(string mode)
    {
        await using IDatabase db = Open(NewPath(mode));
        CreateTable(db);

        db.ExecuteSQL("INSERT INTO t (id, a, b) VALUES (1, 'p', 'x') ON CONFLICT (a, b) DO UPDATE SET b = 'y'");
        db.ExecuteSQL("INSERT INTO t (id, a, b) VALUES (2, 'p', 'x') ON CONFLICT (a, b) DO UPDATE SET b = 'y'");

        Assert.Equal(["1:p:y"], Rows(db));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public async Task Update_MovingARowOntoACompositeIndexKey_IsRefused(string mode)
    {
        await using IDatabase db = Open(NewPath(mode));
        CreateTable(db);
        db.ExecuteSQL("INSERT INTO t (id, a, b) VALUES (1, 'a', 'x')");
        db.ExecuteSQL("INSERT INTO t (id, a, b) VALUES (2, 'a', 'y')");

        Assert.Throws<InvalidOperationException>(
            () => db.ExecuteSQL("UPDATE t SET b = 'x' WHERE id = 2"));
        Assert.Equal(["1:a:x", "2:a:y"], Rows(db));
    }

    [Fact]
    public async Task DropIndex_ReleasesTheCompositeUniqueEnforcement()
    {
        await using IDatabase db = Open(NewPath("directory"));
        CreateTable(db);
        db.ExecuteSQL("INSERT INTO t (id, a, b) VALUES (1, 'a', 'x')");

        db.ExecuteSQL("DROP INDEX ux");
        db.ExecuteSQL("INSERT INTO t (id, a, b) VALUES (2, 'a', 'x')");

        Assert.Equal(["1:a:x", "2:a:x"], Rows(db));
    }
}
