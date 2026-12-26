// <copyright file="CreateIndexOptionClauseTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Schema;

using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// The <c>CREATE INDEX … WITH ( … ) ON [filegroup]</c> tail (issue #934). SSMS and scaffolders emit the index options
/// after the key list; they used to be ignored in silence, so a typo in an option name went unnoticed. The allow-list is
/// accepted as documented no-ops, an unknown option is refused by name, a filegroup target is accepted and a partition
/// scheme (<c>ON ps(col)</c>) is refused.
/// </summary>
public sealed class CreateIndexOptionClauseTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_IndexOptions_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public CreateIndexOptionClauseTests()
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
    public void CreateIndex_WithSqlServerIndexOptionsAndFilegroup_IsAccepted(string mode)
    {
        var db = Open(mode, Path.Combine(this._root, "opts_" + mode));
        CreateNotes(db);

        // The shape SSMS and EF Core's script generator emit for a covering index.
        db.ExecuteSQL(
            "CREATE NONCLUSTERED INDEX ix_notes ON notes(body) INCLUDE (classification1) " +
            "WITH (PAD_INDEX = OFF, FILLFACTOR = 90, SORT_IN_TEMPDB = OFF, STATISTICS_NORECOMPUTE = OFF, " +
            "ONLINE = OFF, ALLOW_ROW_LOCKS = ON, ALLOW_PAGE_LOCKS = ON, MAXDOP = 1, DATA_COMPRESSION = NONE, " +
            "OPTIMIZE_FOR_SEQUENTIAL_KEY = OFF, IGNORE_DUP_KEY = OFF) ON [PRIMARY]");

        var row = Assert.Single(db.ExecuteQuery(
            "SELECT included_columns FROM information_schema.indexes WHERE table_name = 'notes' AND index_name = 'ix_notes'"));
        Assert.Equal("classification1", Convert.ToString(row["included_columns"]));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void CreateIndex_WithAnUnknownOption_IsRefusedByName(string mode)
    {
        var db = Open(mode, Path.Combine(this._root, "bad_opt_" + mode));
        CreateNotes(db);

        var ex = Assert.Throws<InvalidOperationException>(() =>
            db.ExecuteSQL("CREATE INDEX ix_bad ON notes(body) WITH (BOGUS_OPTION = ON)"));

        Assert.Contains("BOGUS_OPTION", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not supported", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(db.ExecuteQuery(
            "SELECT index_name FROM information_schema.indexes WHERE index_name = 'ix_bad'"));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void CreateIndex_OnAPartitionScheme_IsRefused(string mode)
    {
        var db = Open(mode, Path.Combine(this._root, "part_" + mode));
        CreateNotes(db);

        var ex = Assert.Throws<InvalidOperationException>(() =>
            db.ExecuteSQL("CREATE INDEX ix_part ON notes(body) ON ps_notes(body)"));

        Assert.Contains("partition", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(db.ExecuteQuery(
            "SELECT index_name FROM information_schema.indexes WHERE index_name = 'ix_part'"));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void CreateIndex_WithDropExisting_ReplacesTheDeclaredIndex(string mode)
    {
        var db = Open(mode, Path.Combine(this._root, "drop_existing_" + mode));
        CreateNotes(db);
        db.ExecuteSQL("CREATE INDEX ix_notes ON notes(body)");

        db.ExecuteSQL("CREATE INDEX ix_notes ON notes(classification1) WITH (DROP_EXISTING = ON)");

        var info = db.ExecuteQuery("PRAGMA index_info(ix_notes)");
        var row = Assert.Single(info);
        Assert.Equal("classification1", Convert.ToString(row["name"]));
    }

    private static void CreateNotes(IDatabase db)
    {
        db.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT, classification1 INTEGER)");
        db.ExecuteSQL("INSERT INTO notes (id, body, classification1) VALUES (1, 'first', 10)");
    }

    private IDatabase Open(string mode, string path)
    {
        var db = mode switch
        {
            "single-file" => _factory.CreateWithOptions(path, "pw", DatabaseOptions.CreateSingleFileDefault()),
            "page-based" => _factory.Create(path, "pw", config: new DatabaseConfig { StorageEngineType = StorageEngineType.PageBased }),
            _ => _factory.Create(path, "pw"),
        };

        this._opened.Add(db);
        return db;
    }
}
