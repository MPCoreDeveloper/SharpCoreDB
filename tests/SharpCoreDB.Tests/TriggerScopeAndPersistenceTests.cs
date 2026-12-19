// <copyright file="TriggerScopeAndPersistenceTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// Issue #785: triggers belong to the database's schema, as in SQLite. They used to live in one static, process-wide
/// registry keyed only by trigger name and table name, so in a process with more than one database open (a server, a
/// studio, the test run) a trigger created in database A fired on database B's table of the same name, both databases
/// listed each other's triggers, and a trigger was gone after a reopen. They are now kept on the parser (one per
/// database), persisted with the catalog on both storage layouts, and single-file storage no longer silently ignores
/// CREATE TRIGGER / DROP TRIGGER.
/// </summary>
public sealed class TriggerScopeAndPersistenceTests : IDisposable
{
    private const string TriggerDdl =
        "CREATE TRIGGER \"tr shared\" BEFORE INSERT ON \"t\" BEGIN UPDATE t SET body = 'fired' WHERE id = 1 END";

    private readonly DatabaseFactory _factory;
    private readonly string _root;

    public TriggerScopeAndPersistenceTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _root = Path.Combine(Path.GetTempPath(), $"SCDB_TriggerScope_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private string DatabasePath(bool singleFile, string name) =>
        singleFile ? Path.Combine(_root, name + ".scdb") : Path.Combine(_root, name);

    private IDatabase Open(string path) => _factory.Create(path, "pw");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TriggerInOneDatabase_DoesNotFireOnAnotherDatabasesTableOfTheSameName(bool singleFile)
    {
        var a = Open(DatabasePath(singleFile, "a"));
        var b = Open(DatabasePath(singleFile, "b"));
        try
        {
            a.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, body TEXT)");
            a.ExecuteSQL("INSERT INTO t (id, body) VALUES (1, 'a')");
            a.ExecuteSQL(TriggerDdl);

            // B has its own t without a body column: A's trigger must not run against it. With the process-wide
            // registry this INSERT threw "Column 'body' does not exist in table 't' (UPDATE SET list)".
            b.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, value TEXT)");
            b.ExecuteSQL("INSERT INTO t (id, value) VALUES (1, 'v')");
            Assert.Equal("v", b.ExecuteQuery("SELECT value FROM t WHERE id = 1").Single()["value"]);

            // A's own trigger still fires on A's DML: inserting row 2 updates row 1's body.
            a.ExecuteSQL("INSERT INTO t (id, body) VALUES (2, 'b')");
            Assert.Equal("fired", a.ExecuteQuery("SELECT body FROM t WHERE id = 1").Single()["body"]);
            Assert.Equal("b", a.ExecuteQuery("SELECT body FROM t WHERE id = 2").Single()["body"]);
        }
        finally
        {
            (a as IDisposable)?.Dispose();
            (b as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Trigger_CreatedThenReopened_IsStillRegisteredAndFires(bool singleFile)
    {
        var path = DatabasePath(singleFile, "persist");
        var first = Open(path);
        first.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, body TEXT)");
        first.ExecuteSQL("INSERT INTO t (id, body) VALUES (1, 'a')");
        first.ExecuteSQL(TriggerDdl);
        (first as IDisposable)?.Dispose();

        var reopened = Open(path);
        try
        {
            var row = Assert.Single(reopened.ExecuteQuery(
                "SELECT trigger_name, event_object_table, action_timing, event_manipulation FROM information_schema.triggers WHERE trigger_name = 'tr shared'"));
            Assert.Equal("t", row["event_object_table"]);
            Assert.Equal("BEFORE", row["action_timing"]);
            Assert.Equal("INSERT", row["event_manipulation"]);

            reopened.ExecuteSQL("INSERT INTO t (id, body) VALUES (2, 'b')");
            Assert.Equal("fired", reopened.ExecuteQuery("SELECT body FROM t WHERE id = 1").Single()["body"]);
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Trigger_DroppedThenReopened_IsGone(bool singleFile)
    {
        var path = DatabasePath(singleFile, "dropped");
        var first = Open(path);
        first.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, body TEXT)");
        first.ExecuteSQL("INSERT INTO t (id, body) VALUES (1, 'a')");
        first.ExecuteSQL(TriggerDdl);
        first.ExecuteSQL("DROP TRIGGER \"tr shared\"");
        (first as IDisposable)?.Dispose();

        var reopened = Open(path);
        try
        {
            Assert.Empty(reopened.ExecuteQuery("SELECT trigger_name FROM information_schema.triggers"));
            reopened.ExecuteSQL("INSERT INTO t (id, body) VALUES (2, 'b')");
            Assert.Equal("a", reopened.ExecuteQuery("SELECT body FROM t WHERE id = 1").Single()["body"]);
        }
        finally
        {
            (reopened as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void SingleFile_CreateTrigger_IsNoLongerSilentlyIgnored()
    {
        // The single-file execute path returned at CREATE TRIGGER without calling the parser, so the statement
        // "succeeded" and nothing existed. Now the trigger is created, listed, fired and dropped as in directory mode.
        var db = Open(DatabasePath(singleFile: true, "single"));
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, body TEXT)");
            db.ExecuteSQL("INSERT INTO t (id, body) VALUES (1, 'a')");
            db.ExecuteSQL(TriggerDdl);

            Assert.Equal("tr shared", Assert.Single(db.ExecuteQuery("SELECT trigger_name FROM information_schema.triggers"))["trigger_name"]);

            db.ExecuteSQL("INSERT INTO t (id, body) VALUES (2, 'b')");
            Assert.Equal("fired", db.ExecuteQuery("SELECT body FROM t WHERE id = 1").Single()["body"]);

            db.ExecuteSQL("DROP TRIGGER \"tr shared\"");
            Assert.Empty(db.ExecuteQuery("SELECT trigger_name FROM information_schema.triggers"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InformationSchemaAndSqliteMaster_ReportOnlyTheDatabasesOwnTriggers(bool singleFile)
    {
        var a = Open(DatabasePath(singleFile, "a"));
        var b = Open(DatabasePath(singleFile, "b"));
        try
        {
            a.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, body TEXT)");
            a.ExecuteSQL(TriggerDdl);
            b.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, body TEXT)");

            var own = a.ExecuteQuery("SELECT trigger_name, event_object_table FROM information_schema.triggers WHERE trigger_name = 'tr shared'");
            Assert.Equal("t", Assert.Single(own)["event_object_table"]);
            Assert.Empty(b.ExecuteQuery("SELECT trigger_name FROM information_schema.triggers"));

            Assert.Contains(a.ExecuteQuery("SELECT name FROM sqlite_master WHERE type = 'trigger'"), r => (string)r["name"] == "tr shared");
            Assert.Empty(b.ExecuteQuery("SELECT name FROM sqlite_master WHERE type = 'trigger'"));
        }
        finally
        {
            (a as IDisposable)?.Dispose();
            (b as IDisposable)?.Dispose();
        }
    }
}
