// <copyright file="IndexMaintenanceSyntaxTests.cs" company="MPCoreDeveloper">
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
/// T-SQL index maintenance DDL (issue #934): <c>DROP INDEX ix ON table</c> validates the table it names instead of
/// dropping <c>ix</c> wherever it lives, and <c>ALTER INDEX … REBUILD | REORGANIZE</c> is accepted as a documented
/// no-op (index data is rebuilt from the rows on open) while <c>DISABLE</c>, <c>REENABLE</c> and <c>SET (…)</c> are
/// refused by name — there is no disabled-index state to honour.
/// </summary>
public sealed class IndexMaintenanceSyntaxTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_IndexMaint_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public IndexMaintenanceSyntaxTests()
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
    [InlineData(false)]
    [InlineData(true)]
    public void DropIndex_WithOnTable_ValidatesTheTableBeforeDropping(bool singleFile)
    {
        using var host = new DialectProfileTestHost("SCDB_IndexMaintOn", "idxon");

        // T-SQL spells DROP INDEX ix ON table. The ON table used to be ignored: a wrong table name dropped the index
        // wherever it lived. The table is validated now, and nothing is dropped on a mismatch.
        var db = host.Open(SqlDialectKind.TSql, singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE [a] ([id] INTEGER, [v] TEXT)");
            db.ExecuteSQL("CREATE TABLE [b] ([id] INTEGER, [v] TEXT)");
            db.ExecuteSQL("CREATE INDEX [ix_a_v] ON [a]([v])");

            var wrongTable = Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL("DROP INDEX [ix_a_v] ON [b]"));
            Assert.Contains("Index ix_a_v does not exist on table b", wrongTable.Message, StringComparison.OrdinalIgnoreCase);
            Assert.NotEmpty(db.ExecuteQuery("SELECT index_name FROM information_schema.indexes WHERE index_name = 'ix_a_v'"));

            var missingTable = Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL("DROP INDEX [ix_a_v] ON [missing]"));
            Assert.Contains("Table missing does not exist", missingTable.Message, StringComparison.OrdinalIgnoreCase);

            db.ExecuteSQL("DROP INDEX [ix_a_v] ON [a]");
            Assert.Empty(db.ExecuteQuery("SELECT index_name FROM information_schema.indexes WHERE index_name = 'ix_a_v'"));

            // IF EXISTS stays silent about a missing index, but the table name is still validated.
            db.ExecuteSQL("DROP INDEX IF EXISTS [ix_a_v] ON [a]");
            Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL("DROP INDEX IF EXISTS [ix_a_v] ON [missing]"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void DropIndex_WithoutOn_StillSearchesEveryTable(string mode)
    {
        // The SQLite/ANSI form has no ON clause and keeps dropping the named index wherever it is declared.
        var db = Open(mode, Path.Combine(this._root, "no_on_" + mode));
        CreateAB(db);
        db.ExecuteSQL("CREATE INDEX ix_a_v ON a(v)");

        db.ExecuteSQL("DROP INDEX ix_a_v");

        Assert.Empty(db.ExecuteQuery("SELECT index_name FROM information_schema.indexes WHERE index_name = 'ix_a_v'"));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AlterIndex_RebuildAndReorganize_AreAcceptedAsNoOps(string mode)
    {
        var db = Open(mode, Path.Combine(this._root, "alter_ok_" + mode));
        CreateAB(db);
        db.ExecuteSQL("CREATE INDEX ix_a_v ON a(v)");

        // Index data is derived and rebuilt from the rows on open: REBUILD/REORGANIZE describe what already holds.
        db.ExecuteSQL("ALTER INDEX ALL ON a REBUILD");
        db.ExecuteSQL("ALTER INDEX ix_a_v ON a REORGANIZE");
        db.ExecuteSQL("ALTER INDEX ix_a_v ON a REBUILD WITH (ONLINE = ON, MAXDOP = 1)");

        Assert.NotEmpty(db.ExecuteQuery("SELECT index_name FROM information_schema.indexes WHERE index_name = 'ix_a_v'"));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AlterIndex_DisableReenableAndSet_AreRefusedByName(string mode)
    {
        var db = Open(mode, Path.Combine(this._root, "alter_no_" + mode));
        CreateAB(db);
        db.ExecuteSQL("CREATE INDEX ix_a_v ON a(v)");

        var disable = Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL("ALTER INDEX ix_a_v ON a DISABLE"));
        Assert.Contains("ALTER INDEX DISABLE is not supported", disable.Message, StringComparison.OrdinalIgnoreCase);

        var reenable = Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL("ALTER INDEX ix_a_v ON a REENABLE"));
        Assert.Contains("ALTER INDEX REENABLE is not supported", reenable.Message, StringComparison.OrdinalIgnoreCase);

        var set = Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL("ALTER INDEX ix_a_v ON a SET (FILLFACTOR = 90)"));
        Assert.Contains("ALTER INDEX SET is not supported", set.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AlterIndex_NamingAnIndexThatDoesNotExist_IsRefused(string mode)
    {
        var db = Open(mode, Path.Combine(this._root, "alter_missing_" + mode));
        CreateAB(db);

        var ex = Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL("ALTER INDEX nope ON a REBUILD"));

        Assert.Contains("Index nope does not exist on table a", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static void CreateAB(IDatabase db)
    {
        db.ExecuteSQL("CREATE TABLE a (id INTEGER PRIMARY KEY, v TEXT)");
        db.ExecuteSQL("CREATE TABLE b (id INTEGER PRIMARY KEY, v TEXT)");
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

