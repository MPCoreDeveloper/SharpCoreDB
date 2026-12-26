// <copyright file="CreateIndexIncludeClauseTests.cs" company="MPCoreDeveloper">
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
/// SQL Server's covering-index spelling (issue #931): <c>CREATE [UNIQUE] [NON]CLUSTERED INDEX … INCLUDE (…)</c>.
/// <para>
/// The statement used to fail on <c>NONCLUSTERED</c> (<c>Unsupported SQL statement: CREATE NONCLUSTERED</c>) and —
/// without that keyword — to be accepted with the <c>INCLUDE</c> list ignored and unvalidated: a typo in the column
/// list went unnoticed and the catalogue never said what was declared. The tests pin the accepted spellings, the
/// refusals and the definition's round trip on all three storage layouts.
/// </para>
/// </summary>
public sealed class CreateIndexIncludeClauseTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_IndexInclude_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public CreateIndexIncludeClauseTests()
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
    public void CreateNonClusteredIndex_WithInclude_IsReportedAndSurvivesAReopen(string mode)
    {
        var path = Path.Combine(this._root, "nonclustered_" + mode);
        CreateAndClose(mode, path, "CREATE NONCLUSTERED INDEX ix_notes_body ON notes(body) INCLUDE (classification1, classification2)");

        var rows = Open(mode, path).ExecuteQuery(
            "SELECT index_name, column_name, index_type, included_columns FROM information_schema.indexes WHERE table_name = 'notes' AND index_name = 'ix_notes_body'");

        var row = Assert.Single(rows);
        Assert.Equal("body", Convert.ToString(row["column_name"]));
        Assert.Equal("HASH", Convert.ToString(row["index_type"]));
        Assert.Equal("classification1,classification2", Convert.ToString(row["included_columns"]));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void CreateUniqueNonClusteredIndex_WithInclude_IsAcceptedAndReported(string mode)
    {
        var path = Path.Combine(this._root, "unique_" + mode);
        CreateAndClose(mode, path, "CREATE UNIQUE NONCLUSTERED INDEX ux_notes_body ON notes(body) INCLUDE (classification1)");

        var rows = Open(mode, path).ExecuteQuery(
            "SELECT is_unique, included_columns FROM information_schema.indexes WHERE table_name = 'notes' AND index_name = 'ux_notes_body'");

        var row = Assert.Single(rows);
        Assert.Equal("YES", Convert.ToString(row["is_unique"]));
        Assert.Equal("classification1", Convert.ToString(row["included_columns"]));
    }

    [Fact]
    public void CreateNonClusteredIndex_WithInclude_ReportsTheDeclaredColumnSpelling()
    {
        var db = Open("directory", Path.Combine(this._root, "spelling"));
        CreateNotes(db);

        // Case-insensitive like every other column reference, and a quoted identifier is the same column.
        db.ExecuteSQL("CREATE NONCLUSTERED INDEX ix_notes_body ON notes(body) INCLUDE (CLASSIFICATION1, \"classification2\")");

        var row = Assert.Single(db.ExecuteQuery(
            "SELECT included_columns FROM information_schema.indexes WHERE table_name = 'notes' AND index_name = 'ix_notes_body'"));

        Assert.Equal("classification1,classification2", Convert.ToString(row["included_columns"]));
    }

    [Theory]
    [InlineData("CREATE INDEX ix_notes_body ON notes(body) USING BTREE INCLUDE (classification1)")]
    [InlineData("CREATE INDEX ix_notes_body ON notes(body) INCLUDE (classification1) USING BTREE")]
    public void CreateIndex_UsingIsHonouredOnEitherSideOfInclude(string statement)
    {
        var db = Open("directory", Path.Combine(this._root, "using_" + Guid.NewGuid().ToString("N")));
        CreateNotes(db);

        // The second spelling silently fell back to HASH before: the method was read only at the position right after
        // the column list, so a USING written after INCLUDE was never seen.
        db.ExecuteSQL(statement);

        var row = Assert.Single(db.ExecuteQuery(
            "SELECT index_type, included_columns FROM information_schema.indexes WHERE table_name = 'notes' AND index_name = 'ix_notes_body'"));

        Assert.Equal("BTREE", Convert.ToString(row["index_type"]));
        Assert.Equal("classification1", Convert.ToString(row["included_columns"]));
    }

    [Fact]
    public void CreateIndex_WithoutInclude_ReportsNoIncludedColumns()
    {
        var db = Open("directory", Path.Combine(this._root, "plain"));
        CreateNotes(db);

        db.ExecuteSQL("CREATE INDEX ix_notes_body ON notes(body)");

        var row = Assert.Single(db.ExecuteQuery(
            "SELECT included_columns FROM information_schema.indexes WHERE table_name = 'notes' AND index_name = 'ix_notes_body'"));

        Assert.True(row["included_columns"] is null or DBNull, "a plain index has no INCLUDE list");
    }

    [Fact]
    public void PrgmaIndexInfo_StillListsOnlyTheKeyColumn()
    {
        var db = Open("directory", Path.Combine(this._root, "pragma"));
        CreateNotes(db);
        db.ExecuteSQL("CREATE NONCLUSTERED INDEX ix_notes_body ON notes(body) INCLUDE (classification1, classification2)");

        // SQLite's index_info lists key columns only; the included columns are not keys and must not appear there.
        var row = Assert.Single(db.ExecuteQuery("PRAGMA index_info('ix_notes_body')"));

        Assert.Equal("body", Convert.ToString(row["name"]));
    }

    [Theory]
    [InlineData("CREATE INDEX ix_bad ON notes(body) INCLUDE (nosuchcol)", "INCLUDE column nosuchcol does not exist in table notes")]
    [InlineData("CREATE INDEX ix_bad ON notes(body) INCLUDE (BODY)", "is already a key column of index ix_bad")]
    [InlineData("CREATE INDEX ix_bad ON notes(body) INCLUDE (classification1, CLASSIFICATION1)", "more than once in the INCLUDE clause of index ix_bad")]
    [InlineData("CREATE INDEX ix_bad ON notes(body) INCLUDE ()", "INCLUDE requires a column list in parentheses")]
    [InlineData("CREATE INDEX ix_bad ON notes(body) INCLUDE (classification1) INCLUDE (classification2)", "more than one INCLUDE clause")]
    public void CreateIndex_WithAnInvalidIncludeList_IsRefused(string statement, string expectedMessage)
    {
        var db = Open("directory", Path.Combine(this._root, "bad_" + Guid.NewGuid().ToString("N")));
        CreateNotes(db);

        var ex = Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL(statement));

        Assert.Contains(expectedMessage, ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(db.ExecuteQuery(
            "SELECT index_name FROM information_schema.indexes WHERE table_name = 'notes' AND index_name = 'ix_bad'"));
    }

    [Theory]
    [InlineData("CREATE CLUSTERED INDEX ix_bad ON notes(body)")]
    [InlineData("CREATE UNIQUE CLUSTERED INDEX ix_bad ON notes(body)")]
    public void CreateClusteredIndex_IsRefusedWithItsOwnMessage(string statement)
    {
        var db = Open("directory", Path.Combine(this._root, "clustered_" + Guid.NewGuid().ToString("N")));
        CreateNotes(db);

        // Not "Unsupported SQL statement: CREATE CLUSTERED": the engine has one ordered index per table, the key's.
        var ex = Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL(statement));

        Assert.Contains("CREATE CLUSTERED INDEX is not supported", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("NONCLUSTERED", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void CreateNonClusteredIndex_OnASchemaQualifiedTable_IsAcceptedAndReported(string mode)
    {
        var path = Path.Combine(this._root, "schema_" + mode);
        var db = Open(mode, path);
        db.ExecuteSQL("CREATE SCHEMA dbo");
        db.ExecuteSQL("CREATE TABLE dbo.test (id INTEGER PRIMARY KEY, name TEXT, classification1 INTEGER, classification2 INTEGER)");
        db.ExecuteSQL("CREATE NONCLUSTERED INDEX ix_dbo_test_id ON dbo.test (id) INCLUDE (classification1, classification2)");
        db.Flush();
        (db as IDisposable)?.Dispose();
        this._opened.Remove(db);

        var rows = Open(mode, path).ExecuteQuery(
            "SELECT table_schema, table_name, included_columns FROM information_schema.indexes WHERE index_name = 'ix_dbo_test_id'");

        var row = Assert.Single(rows);
        Assert.Equal("dbo", Convert.ToString(row["table_schema"]));
        Assert.Equal("test", Convert.ToString(row["table_name"]));
        Assert.Equal("classification1,classification2", Convert.ToString(row["included_columns"]));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("page-based")]
    public void LogicalCopy_PreservesTheIncludedColumns(string mode)
    {
        // The logical copy (backup, password change, conversion, directory-to-single-file) rebuilds every index from its
        // definition; a rebuilt statement without the INCLUDE list described a different index than the source.
        var sourcePath = Path.Combine(this._root, "copy_source_" + mode);
        CreateAndClose(mode, sourcePath, "CREATE NONCLUSTERED INDEX ix_notes_body ON notes(body) INCLUDE (classification1, classification2)");

        var targetPath = Path.Combine(this._root, "copy_target_" + mode);
        var source = Open(mode, sourcePath);
        var target = Open(mode, targetPath);
        LogicalDatabaseCopy.Copy(source, target);
        target.Flush();
        (target as IDisposable)?.Dispose();
        this._opened.Remove(target);

        var rows = Open(mode, targetPath).ExecuteQuery(
            "SELECT included_columns FROM information_schema.indexes WHERE table_name = 'notes' AND index_name = 'ix_notes_body'");

        var row = Assert.Single(rows);
        Assert.Equal("classification1,classification2", Convert.ToString(row["included_columns"]));
    }

    private static void CreateNotes(IDatabase db)
    {
        db.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT, classification1 INTEGER, classification2 INTEGER)");
        db.ExecuteSQL("INSERT INTO notes (id, body, classification1, classification2) VALUES (1, 'first', 10, 20)");
    }

    private void CreateAndClose(string mode, string path, string statement)
    {
        var db = Open(mode, path);
        CreateNotes(db);
        db.ExecuteSQL(statement);
        db.Flush();
        (db as IDisposable)?.Dispose();
        this._opened.Remove(db);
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
