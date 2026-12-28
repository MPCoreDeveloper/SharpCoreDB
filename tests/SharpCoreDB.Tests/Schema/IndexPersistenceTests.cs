// <copyright file="IndexPersistenceTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Schema;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// A declared index is part of the schema: it must survive the reopen a client's metadata route performs on every call,
/// it must appear in every catalogue surface, and a <c>UNIQUE</c> index must still be enforced afterwards.
/// <para>
/// Up to 2.3.8 an index lived only in the engine's in-memory registry, so <c>information_schema.indexes</c>, gRPC
/// <c>GetSchema</c>, REST <c>/schema</c> and the <c>sqlite_master</c> probe all lost it on the next open — and a
/// <c>CREATE UNIQUE INDEX</c> stopped rejecting duplicates, the same silent integrity loss the CHECK fix closed.
/// Single-file storage records the definition (it has no index engine) and refuses <c>UNIQUE</c> rather than accepting a
/// constraint it would never enforce.
/// </para>
/// </summary>
public sealed class IndexPersistenceTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_IndexPersist_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public IndexPersistenceTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public static TheoryData<string> Modes => new() { "directory", "page-based", "single-file" };

    public void Dispose()
    {
        foreach (var db in this._opened)
        {
            try
            {
                (db as IDisposable)?.Dispose();
            }
            catch (Exception)
            {
                // A database that is already closed is not a test failure.
            }
        }

        try
        {
            if (Directory.Exists(this._root))
            {
                Directory.Delete(this._root, true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of a temp directory.
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Reopen_InfoSchemaIndexes_StillListsTheDeclaredIndex(string mode)
    {
        var path = Path.Combine(this._root, "hash_" + mode);
        CreateAndClose(mode, path, "CREATE INDEX idx_notes_body ON notes(body)");

        var rows = Open(mode, path).ExecuteQuery("SELECT index_name, column_name, index_type FROM information_schema.indexes WHERE table_name = 'notes' AND index_name = 'idx_notes_body'");

        var row = Assert.Single(rows);
        Assert.Equal("idx_notes_body", Convert.ToString(row["index_name"]));
        Assert.Equal("body", Convert.ToString(row["column_name"]));
        Assert.Equal("HASH", Convert.ToString(row["index_type"]));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Reopen_CreateIndexIfNotExists_IsANoOpForTheSameIndex(string mode)
    {
        var path = Path.Combine(this._root, "ifnotexists_" + mode);
        CreateAndClose(mode, path, "CREATE INDEX idx_notes_body ON notes(body)");

        var reopened = Open(mode, path);

        // A fresh handle has to remember the index, or this statement creates a second one and the catalogue drifts.
        reopened.ExecuteSQL("CREATE INDEX IF NOT EXISTS idx_notes_body ON notes(body)");
        (reopened as IDisposable)?.Dispose();

        var rows = Open(mode, path).ExecuteQuery("SELECT index_name FROM information_schema.indexes WHERE table_name = 'notes' AND index_name = 'idx_notes_body'");
        Assert.Single(rows);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Reopen_DropIndexByName_WorksAndIsGone(string mode)
    {
        var path = Path.Combine(this._root, "drop_" + mode);
        CreateAndClose(mode, path, "CREATE INDEX idx_notes_body ON notes(body)");

        var dropper = Open(mode, path);
        dropper.ExecuteSQL("DROP INDEX idx_notes_body");
        (dropper as IDisposable)?.Dispose();

        var reopened = Open(mode, path);

        Assert.Empty(reopened.ExecuteQuery("SELECT index_name FROM information_schema.indexes WHERE table_name = 'notes' AND index_name = 'idx_notes_body'"));
        Assert.ThrowsAny<Exception>(() => reopened.ExecuteSQL("DROP INDEX idx_notes_body"));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Reopen_AlterTableRenameTo_KeepsTheIndexWithTheTable(string mode)
    {
        var path = Path.Combine(this._root, "rename_" + mode);
        CreateAndClose(mode, path, "CREATE INDEX idx_notes_body ON notes(body)");

        var renaming = Open(mode, path);
        renaming.ExecuteSQL("ALTER TABLE notes RENAME TO memos");
        (renaming as IDisposable)?.Dispose();

        var rows = Open(mode, path).ExecuteQuery("SELECT table_name, index_name FROM information_schema.indexes WHERE index_name = 'idx_notes_body'");
        var row = Assert.Single(rows);
        Assert.Equal("memos", Convert.ToString(row["table_name"]));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Reopen_VectorIndex_IsStillListedWithItsAlgorithm(string mode)
    {
        var path = Path.Combine(this._root, "vector_" + mode);
        CreateAndClose(mode, path, "CREATE VECTOR INDEX vec_notes_body ON notes(embedding) USING HNSW");

        var rows = Open(mode, path).ExecuteQuery("SELECT index_name, index_type FROM information_schema.indexes WHERE index_name = 'vec_notes_body'");

        var row = Assert.Single(rows);
        Assert.Equal("HNSW", Convert.ToString(row["index_type"]));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void TablesWithoutADeclaredIndex_ReportOnlyTheKeyRow(string mode)
    {
        var path = Path.Combine(this._root, "none_" + mode);
        CreateAndClose(mode, path, statement: null);

        // The engine's automatic per-column hash indexes are an implementation detail; a reopened handle can never
        // reproduce them, so reporting them made the same table describe itself differently on every open. The key is
        // reported because it is persisted — and nothing else is.
        var rows = Open(mode, path).ExecuteQuery("SELECT index_name, is_primary FROM information_schema.indexes WHERE table_name = 'notes'");

        var row = Assert.Single(rows);

        // Issue #1061: the key's own index is named <table>_pkey.
        Assert.Equal("notes_pkey", Convert.ToString(row["index_name"]));
        Assert.Equal("YES", Convert.ToString(row["is_primary"]));
    }

    [Fact]
    public void SingleFileStorage_AcceptsACreateUniqueIndex_AndEnforcesItAfterAReopen()
    {
        var path = Path.Combine(this._root, "unique_single-file");
        CreateAndClose("single-file", path, "CREATE UNIQUE INDEX ux_notes_body ON notes(body)");

        // Single-file storage has no index objects, so the index is enforced through the table's unique-key sets — which
        // makes accepting it honest. Before that, this statement was refused because the definition could never be checked.
        var reopened = Open("single-file", path);

        Assert.Contains(
            reopened.ExecuteQuery("SELECT index_name, is_unique FROM information_schema.indexes WHERE table_name = 'notes' AND index_name = 'ux_notes_body'"),
            row => Convert.ToString(row["is_unique"]) == "YES");
        Assert.ThrowsAny<Exception>(() => reopened.ExecuteSQL("INSERT INTO notes (id, body) VALUES (2, 'first')"));
        reopened.ExecuteSQL("INSERT INTO notes (id, body) VALUES (2, 'second')");
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("page-based")]
    public void Reopen_CreateUniqueIndex_StillRejectsDuplicates(string mode)
    {
        var path = Path.Combine(this._root, "unique_" + mode);
        CreateAndClose(mode, path, "CREATE UNIQUE INDEX ux_notes_body ON notes(body)");

        var reopened = Open(mode, path);

        Assert.ThrowsAny<Exception>(() => reopened.ExecuteSQL("INSERT INTO notes (id, body) VALUES (2, 'first')"));
        Assert.Equal(1L, Convert.ToInt64(Assert.Single(reopened.ExecuteQuery("SELECT COUNT(*) AS c FROM notes"))["c"]));
    }

    private void CreateAndClose(string mode, string path, string? statement)
    {
        var db = Open(mode, path);
        var isVector = statement?.Contains("VECTOR INDEX", StringComparison.OrdinalIgnoreCase) == true;

        // A VECTOR column is what CREATE VECTOR INDEX requires; TEXT otherwise keeps the DDL minimal. The row is seeded
        // before the index so a UNIQUE index has something to collide with.
        db.ExecuteSQL(isVector
            ? "CREATE TABLE notes (id INTEGER PRIMARY KEY, embedding VECTOR)"
            : "CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT)");

        if (!isVector)
        {
            db.ExecuteSQL("INSERT INTO notes (id, body) VALUES (1, 'first')");
        }

        if (statement is not null)
        {
            db.ExecuteSQL(statement);
        }

        db.Flush();
        (db as IDisposable)?.Dispose();
        this._opened.Remove(db);
    }

    private IDatabase Open(string mode, string path)
    {
        var db = mode == "single-file"
            ? _factory.CreateWithOptions(path, "pw", DatabaseOptions.CreateSingleFileDefault())
            : _factory.Create(path, "pw");

        this._opened.Add(db);
        return db;
    }
}
