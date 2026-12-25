// <copyright file="SingleFileDropTableTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Issue #919: single-file <c>DROP TABLE</c> removed the table from the directory and the catalog but left its
/// name-keyed blocks behind (<c>table:t:data</c>, <c>…:columns</c>, <c>…:indexes</c>, <c>…:overflow</c>), so a table
/// created again under the same name read the dropped rows back — <c>SELECT COUNT(*)</c> answered 1 and the first
/// insert was refused with <c>UNIQUE constraint failed: t.id</c>. Directory storage dropped the rows. These cases pin
/// that DROP TABLE takes the table's blocks with it, on the same connection and across a reopen.
/// </summary>
public sealed class SingleFileDropTableTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_Drop919_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public SingleFileDropTableTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        foreach (var db in _opened)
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
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of a temp directory.
        }
    }

    private string NewPath() => Path.Combine(_root, $"drop_{Guid.NewGuid():N}.scdb");

    private IDatabase Open(string path, bool fixedWidth = false)
    {
        var options = DatabaseOptions.CreateSingleFileDefault();
        if (fixedWidth)
        {
            options.DatabaseConfig = new DatabaseConfig { FixedWidthRecordLayout = true };
        }

        var db = _factory.CreateWithOptions(path, "pw", options);
        _opened.Add(db);
        return db;
    }

    private void Close(IDatabase db)
    {
        _opened.Remove(db);
        ((IDisposable)db).Dispose();
    }

    private static long Count(IDatabase db, string table) =>
        Convert.ToInt64(db.ExecuteQuery($"SELECT COUNT(*) AS c FROM {table}").Single()["c"], System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void DropTable_ThenCreateTable_SameConnection_StartsEmpty()
    {
        // The reporter's statements, verbatim.
        var db = Open(NewPath());
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'old')");

        db.ExecuteSQL("DROP TABLE t");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");

        Assert.Equal(0L, Count(db, "t"));
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'new')");
        Assert.Equal("new", db.ExecuteQuery("SELECT v FROM t WHERE id = 1").Single()["v"]);
        Assert.Equal(1L, Count(db, "t"));
    }

    [Fact]
    public void DropTable_Reopen_ThenCreateTable_StartsEmpty()
    {
        var path = NewPath();
        var db = Open(path);
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'old'), (2, 'old-2')");
        db.ExecuteSQL("DROP TABLE t");
        Close(db);

        var reopened = Open(path);
        Assert.DoesNotContain(((IMetadataProvider)reopened).GetTables(), t => t.Name == "t");

        reopened.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
        Assert.Equal(0L, Count(reopened, "t"));
        reopened.ExecuteSQL("INSERT INTO t VALUES (1, 'new')");
        Assert.Equal("new", reopened.ExecuteQuery("SELECT v FROM t WHERE id = 1").Single()["v"]);
    }

    [Fact]
    public void DropTable_ThenRecreate_DropsTheDroppedTablesIndexes()
    {
        // The index block (table:t:indexes) and the per-index blocks are name-keyed too: a table re-created without
        // the index must not inherit it from the dropped one.
        var db = Open(NewPath());
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
        db.ExecuteSQL("CREATE INDEX ix_v ON t (v)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'old')");

        db.ExecuteSQL("DROP TABLE t");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");

        var metadata = (IMetadataProvider)db;
        Assert.DoesNotContain(metadata.GetIndexes("t"), i => i.Name == "ix_v");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'same'), (2, 'same')");
        Assert.Equal(2L, Count(db, "t"));
    }

    [Fact]
    public void DropTable_ThenRecreate_WithADifferentShape_HasTheNewColumnsOnly()
    {
        var db = Open(NewPath());
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, b TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'a', 'b')");

        db.ExecuteSQL("DROP TABLE t");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, x TEXT)");

        var columns = ((IMetadataProvider)db).GetColumns("t").Select(c => c.Name).ToArray();
        Assert.Equal(["id", "x"], columns);
        db.ExecuteSQL("INSERT INTO t (id, x) VALUES (1, 'x')");
        Assert.Equal("x", db.ExecuteQuery("SELECT x FROM t WHERE id = 1").Single()["x"]);
    }

    [Fact]
    public void DropTable_LongName_ThenRecreate_StartsEmpty()
    {
        // A table name of 18+ characters is stored under a digested block name (BlockNames.Table shortens anything
        // over BlockEntry.MAX_NAME_LENGTH): DROP must delete those too.
        var name = new string('t', 30);
        var db = Open(NewPath());
        db.ExecuteSQL($"CREATE TABLE {name} (id INTEGER PRIMARY KEY, v TEXT)");
        db.ExecuteSQL($"INSERT INTO {name} VALUES (1, 'old')");

        db.ExecuteSQL($"DROP TABLE {name}");
        db.ExecuteSQL($"CREATE TABLE {name} (id INTEGER PRIMARY KEY, v TEXT)");

        Assert.Equal(0L, Count(db, name));
        db.ExecuteSQL($"INSERT INTO {name} VALUES (1, 'new')");
        Assert.Equal("new", db.ExecuteQuery($"SELECT v FROM {name} WHERE id = 1").Single()["v"]);
    }

    [Fact]
    public void DropTable_FixedWidthLayout_ThenRecreate_StartsEmpty()
    {
        var db = Open(NewPath(), fixedWidth: true);
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'old')");

        db.ExecuteSQL("DROP TABLE t");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");

        Assert.Equal(0L, Count(db, "t"));
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'new')");
        Assert.Equal("new", db.ExecuteQuery("SELECT v FROM t WHERE id = 1").Single()["v"]);
    }
}
