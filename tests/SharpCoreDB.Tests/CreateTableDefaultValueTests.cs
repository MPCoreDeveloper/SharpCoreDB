// <copyright file="CreateTableDefaultValueTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Issue #546: a <c>DEFAULT</c> written in <c>CREATE TABLE</c> was parsed by neither storage layout — the directory
/// DDL stored <c>null</c> unconditionally and the insert path had four copies of "absent column → declare nothing",
/// so every omitted column fell to the type's zero value (or to NOT NULL rejection). These cases pin the SQLite
/// behaviour: the declared default is stored on the table, applied when a statement omits the column, not applied to
/// an explicit NULL, and preserved by directory storage across a reopen.
/// </summary>
public sealed class CreateTableDefaultValueTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_Defaults546_{Guid.NewGuid():N}");
    private readonly System.Collections.Generic.List<IDatabase> _opened = [];

    public CreateTableDefaultValueTests()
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

    private IDatabase Open(string mode)
    {
        var db = mode == "single-file"
            ? _factory.CreateWithOptions(Path.Combine(_root, $"db_{Guid.NewGuid():N}.scdb"), "pw", DatabaseOptions.CreateSingleFileDefault())
            : _factory.Create(Path.Combine(_root, $"db_{Guid.NewGuid():N}"), "pw");

        _opened.Add(db);
        db.ExecuteSQL("CREATE TABLE people (id INTEGER PRIMARY KEY, status TEXT DEFAULT 'new', score INTEGER DEFAULT 5)");
        return db;
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Insert_OmittingADefaultedColumn_StoresTheDeclaredDefault(string mode)
    {
        var db = Open(mode);

        db.ExecuteSQL("INSERT INTO people (id) VALUES (1)");

        var row = db.ExecuteQuery("SELECT id, status, score FROM people").Single();
        Assert.Equal("new", row["status"]);
        Assert.Equal(5, Convert.ToInt32(row["score"], CultureInfo.InvariantCulture));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Insert_ExplicitNull_IsNotReplacedByTheDefault(string mode)
    {
        var db = Open(mode);

        db.ExecuteSQL("INSERT INTO people (id, status, score) VALUES (1, NULL, NULL)");

        var row = db.ExecuteQuery("SELECT status, score FROM people").Single();
        Assert.Equal(DBNull.Value, row["status"]);
        Assert.Equal(DBNull.Value, row["score"]);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Insert_MultiRowStatement_AppliesTheDefaultToEveryRow(string mode)
    {
        var db = Open(mode);

        db.ExecuteSQL("INSERT INTO people (id) VALUES (1), (2)");

        var rows = db.ExecuteQuery("SELECT status FROM people ORDER BY id");
        Assert.Equal(new[] { "new", "new" }, rows.Select(r => (string)r["status"]));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Insert_DefaultExpression_IsEvaluatedPerInsert(string mode)
    {
        var db = Open(mode);
        db.ExecuteSQL("CREATE TABLE events (id INTEGER PRIMARY KEY, kind TEXT, at DATETIME DEFAULT CURRENT_TIMESTAMP)");

        db.ExecuteSQL("INSERT INTO events (id, kind) VALUES (1, 'created')");

        var row = db.ExecuteQuery("SELECT at FROM events").Single();
        Assert.NotNull(row["at"]);
        Assert.NotEqual(DBNull.Value, row["at"]);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void CreateTable_DefaultBeforeAnotherConstraint_StopsAtTheConstraint(string mode)
    {
        var db = Open(mode);
        db.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT NOT NULL DEFAULT 'draft body' CHECK (length(body) > 0))");

        db.ExecuteSQL("INSERT INTO notes (id) VALUES (1)");

        Assert.Equal("draft body", db.ExecuteQuery("SELECT body FROM notes").Single()["body"]);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void CreateTable_QuotedDefaultContainingAComma_IsOneValue(string mode)
    {
        var db = Open(mode);
        db.ExecuteSQL("CREATE TABLE tags (id INTEGER PRIMARY KEY, list TEXT DEFAULT 'a,b')");

        db.ExecuteSQL("INSERT INTO tags (id) VALUES (1)");

        Assert.Equal("a,b", db.ExecuteQuery("SELECT list FROM tags").Single()["list"]);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Metadata_ReportsTheDeclaredDefault(string mode)
    {
        var db = Open(mode);

        var columns = ((IMetadataProvider)db).GetColumns("people");

        Assert.Equal("new", columns.Single(c => c.Name == "status").DefaultValue);
        Assert.Equal(5, Convert.ToInt32(columns.Single(c => c.Name == "score").DefaultValue, CultureInfo.InvariantCulture));
        Assert.Null(columns.Single(c => c.Name == "id").DefaultValue);
    }

    [Fact]
    public void Directory_Reopen_KeepsTheDeclaredDefault()
    {
        var path = Path.Combine(_root, "reopen");
        var first = _factory.Create(path, "pw");
        first.ExecuteSQL("CREATE TABLE people (id INTEGER PRIMARY KEY, status TEXT DEFAULT 'new', at DATETIME DEFAULT CURRENT_TIMESTAMP)");
        ((IDisposable)first).Dispose();

        var reopened = _factory.Create(path, "pw");
        _opened.Add(reopened);
        reopened.ExecuteSQL("INSERT INTO people (id) VALUES (1)");

        var row = reopened.ExecuteQuery("SELECT status, at FROM people").Single();
        Assert.Equal("new", row["status"]);
        Assert.NotEqual(DBNull.Value, row["at"]);
    }

    [Fact]
    public void SingleFile_Reopen_KeepsTheDeclaredDefaultAndExpression()
    {
        // Issue #546: the declared default travels in the column entry's variable tail (the format already reserved
        // it), so a reopened .scdb both reports it and applies it. A file written before this stores a zero length
        // and reads back as "no default" — the next case pins that.
        var path = Path.Combine(_root, $"reopen_{Guid.NewGuid():N}.scdb");
        var first = _factory.CreateWithOptions(path, "pw", DatabaseOptions.CreateSingleFileDefault());
        first.ExecuteSQL(
            "CREATE TABLE people (id INTEGER PRIMARY KEY, status TEXT DEFAULT 'new', score INTEGER DEFAULT 5, at DATETIME DEFAULT CURRENT_TIMESTAMP)");
        ((IDisposable)first).Dispose();

        var reopened = _factory.CreateWithOptions(path, "pw", DatabaseOptions.CreateSingleFileDefault());
        _opened.Add(reopened);

        var columns = ((IMetadataProvider)reopened).GetColumns("people");
        Assert.Equal("new", columns.Single(c => c.Name == "status").DefaultValue);
        Assert.Equal(5, Convert.ToInt32(columns.Single(c => c.Name == "score").DefaultValue, CultureInfo.InvariantCulture));
        Assert.Equal("CURRENT_TIMESTAMP", columns.Single(c => c.Name == "at").DefaultExpression);

        reopened.ExecuteSQL("INSERT INTO people (id) VALUES (1)");
        var row = reopened.ExecuteQuery("SELECT status, score, at FROM people").Single();
        Assert.Equal("new", row["status"]);
        Assert.Equal(5, Convert.ToInt32(row["score"], CultureInfo.InvariantCulture));
        Assert.NotEqual(DBNull.Value, row["at"]);
    }

    [Fact]
    public void SingleFile_TableWithoutDefaults_StillReopensAndInserts()
    {
        // The backward-compatible half: a column entry written with a zero tail length decodes as "no default".
        var path = Path.Combine(_root, $"plain_{Guid.NewGuid():N}.scdb");
        var first = _factory.CreateWithOptions(path, "pw", DatabaseOptions.CreateSingleFileDefault());
        first.ExecuteSQL("CREATE TABLE plain (id INTEGER PRIMARY KEY, status TEXT)");
        ((IDisposable)first).Dispose();

        var reopened = _factory.CreateWithOptions(path, "pw", DatabaseOptions.CreateSingleFileDefault());
        _opened.Add(reopened);
        reopened.ExecuteSQL("INSERT INTO plain (id) VALUES (1)");

        var row = reopened.ExecuteQuery("SELECT status FROM plain").Single();
        Assert.Equal(DBNull.Value, row["status"]);
        Assert.Null(((IMetadataProvider)reopened).GetColumns("plain").Single(c => c.Name == "status").DefaultValue);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Insert_FoldedArithmeticDefault_IsCoercedToTheColumnType(string mode)
    {
        // Issue #546 follow-up: a folded constant default is evaluated as a long, while an INTEGER column is
        // Int32 — the fixed-width writer rejected the value with "Unable to cast object of type 'System.Int64'
        // to type 'System.Int32'". Folded to 6, and reported/stored as the column's own type.
        var db = Open(mode);
        db.ExecuteSQL("CREATE TABLE calc (id INTEGER PRIMARY KEY, score INTEGER DEFAULT (2 * 3))");

        db.ExecuteSQL("INSERT INTO calc (id) VALUES (1)");

        var row = db.ExecuteQuery("SELECT score FROM calc").Single();
        Assert.Equal(6, Convert.ToInt32(row["score"], CultureInfo.InvariantCulture));
    }

    [Fact]
    public void Directory_Reopen_AppliesBothDefaultKindsFromPersistedMetadata()
    {
        // A default read back from the metadata JSON arrives as a JsonElement, not as the CLR value it was
        // declared with, so the reopen path exercises a different conversion than the in-session one.
        var path = Path.Combine(_root, "reopen_typed");
        var first = _factory.Create(path, "pw");
        first.ExecuteSQL("CREATE TABLE typed (id INTEGER PRIMARY KEY, status TEXT DEFAULT 'new', score INTEGER DEFAULT (2 * 3))");
        ((IDisposable)first).Dispose();

        var reopened = _factory.Create(path, "pw");
        _opened.Add(reopened);
        reopened.ExecuteSQL("INSERT INTO typed (id) VALUES (1), (2)");

        var rows = reopened.ExecuteQuery("SELECT status, score FROM typed ORDER BY id");
        Assert.Equal(new[] { "new", "new" }, rows.Select(r => (string)r["status"]));
        Assert.Equal(new[] { 6, 6 }, rows.Select(r => Convert.ToInt32(r["score"], CultureInfo.InvariantCulture)));
    }
}
