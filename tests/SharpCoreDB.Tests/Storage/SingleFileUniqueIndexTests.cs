// <copyright file="SingleFileUniqueIndexTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Storage;

using System;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// A declared <c>UNIQUE</c> index is enforced by single-file storage, and so is a declared <c>UNIQUE</c> constraint.
/// <para>
/// Single-file storage has no index objects, so until this was enforced it either refused the index (2.3.8, rather than
/// record a constraint it could never check) or — for a column-level <c>UNIQUE</c> — recorded it and lost it on the next
/// open. Both forms now go through the table's unique-key sets: the same tuples, canonicalised the same way as the primary
/// key, checked on INSERT, batch INSERT and UPDATE, and rebuilt on open from the catalog block.
/// </para>
/// </summary>
public sealed class SingleFileUniqueIndexTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_Unique_{Guid.NewGuid():N}");

    public SingleFileUniqueIndexTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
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
        catch (IOException)
        {
            // Best-effort cleanup of a temp directory.
        }
    }

    [Fact]
    public void CreateUniqueIndex_OnSingleFile_RejectsADuplicateInTheSameSession()
    {
        using var database = OpenNew("notes");

        // 2.3.8 refused this statement outright; it now declares a constraint the table actually keeps.
        database.ExecuteSQL("CREATE UNIQUE INDEX ux_notes_body ON notes(body)");
        database.ExecuteSQL("INSERT INTO notes (id, body) VALUES (1, 'first')");

        var failure = Assert.ThrowsAny<Exception>(
            () => database.ExecuteSQL("INSERT INTO notes (id, body) VALUES (2, 'first')"));
        Assert.Contains("UNIQUE constraint failed", failure.Message, StringComparison.OrdinalIgnoreCase);

        // The rejected row is not there.
        Assert.Single(database.ExecuteQuery("SELECT id FROM notes"));
    }

    [Fact]
    public void CreateUniqueIndex_OnSingleFile_StillRejectsADuplicateAfterAReopen()
    {
        using (var database = OpenNew("notes"))
        {
            database.ExecuteSQL("CREATE UNIQUE INDEX ux_notes_body ON notes(body)");
            database.ExecuteSQL("INSERT INTO notes (id, body) VALUES (1, 'first')");
        }

        using var reopened = new Handle(_factory.Create(FilePath("notes"), "pw"));

        // The definition survived (it lives in the catalog block) and so did the enforcement.
        Assert.Contains(
            reopened.ExecuteQuery("SELECT index_name FROM information_schema.indexes WHERE table_name = 'notes'"),
            row => Convert.ToString(row["index_name"]) == "ux_notes_body");

        Assert.ThrowsAny<Exception>(() => reopened.ExecuteSQL("INSERT INTO notes (id, body) VALUES (2, 'first')"));
        reopened.ExecuteSQL("INSERT INTO notes (id, body) VALUES (2, 'second')");
        Assert.Equal(2, reopened.ExecuteQuery("SELECT id FROM notes").Count);
    }

    [Fact]
    public void CompositeUniqueIndex_OnSingleFile_AllowsTheSameFirstColumnWithADifferentSecond()
    {
        using var database = OpenNew("pairs", "label TEXT");
        database.ExecuteSQL("CREATE UNIQUE INDEX ux_pairs_body_label ON pairs(body, label)");

        database.ExecuteSQL("INSERT INTO pairs (id, body, label) VALUES (1, 'x', 'one')");
        database.ExecuteSQL("INSERT INTO pairs (id, body, label) VALUES (2, 'x', 'two')");

        Assert.ThrowsAny<Exception>(
            () => database.ExecuteSQL("INSERT INTO pairs (id, body, label) VALUES (3, 'x', 'one')"));
    }

    [Fact]
    public void UniqueIndex_OnSingleFile_TreatsNullsAsDistinct()
    {
        using var database = OpenNew("contacts", "email TEXT");
        database.ExecuteSQL("CREATE UNIQUE INDEX ux_contacts_email ON contacts(email)");

        // SQLite: a UNIQUE index ignores rows whose key part is NULL, so two "no e-mail" rows coexist.
        database.ExecuteSQL("INSERT INTO contacts (id, email) VALUES (1, NULL)");
        database.ExecuteSQL("INSERT INTO contacts (id, email) VALUES (2, NULL)");

        Assert.Equal(2, database.ExecuteQuery("SELECT id FROM contacts").Count);
    }

    [Fact]
    public void CreateUniqueIndex_OverDuplicateRows_IsRefusedAndNotRegistered()
    {
        using var database = OpenNew("notes");
        database.ExecuteSQL("INSERT INTO notes (id, body) VALUES (1, 'same')");
        database.ExecuteSQL("INSERT INTO notes (id, body) VALUES (2, 'same')");

        var failure = Assert.ThrowsAny<Exception>(
            () => database.ExecuteSQL("CREATE UNIQUE INDEX ux_notes_body ON notes(body)"));
        Assert.Contains("UNIQUE constraint failed", failure.Message, StringComparison.OrdinalIgnoreCase);

        // SQLite refuses the index too, and nothing is half-registered: no catalogue entry, no enforcement.
        Assert.DoesNotContain(
            database.ExecuteQuery("SELECT index_name FROM information_schema.indexes WHERE table_name = 'notes'"),
            row => Convert.ToString(row["index_name"]) == "ux_notes_body");
        database.ExecuteSQL("INSERT INTO notes (id, body) VALUES (3, 'same')");
        Assert.Equal(3, database.ExecuteQuery("SELECT id FROM notes").Count);
    }

    [Fact]
    public void DropIndex_OnSingleFile_StopsEnforcing()
    {
        using var database = OpenNew("notes");
        database.ExecuteSQL("CREATE UNIQUE INDEX ux_notes_body ON notes(body)");
        database.ExecuteSQL("INSERT INTO notes (id, body) VALUES (1, 'first')");

        database.ExecuteSQL("DROP INDEX ux_notes_body");

        database.ExecuteSQL("INSERT INTO notes (id, body) VALUES (2, 'first')");
        Assert.Equal(2, database.ExecuteQuery("SELECT id FROM notes").Count);
    }

    [Fact]
    public void Update_OnSingleFile_CannotMoveOntoAnExistingKey()
    {
        using var database = OpenNew("notes");
        database.ExecuteSQL("CREATE UNIQUE INDEX ux_notes_body ON notes(body)");
        database.ExecuteSQL("INSERT INTO notes (id, body) VALUES (1, 'first')");
        database.ExecuteSQL("INSERT INTO notes (id, body) VALUES (2, 'second')");

        Assert.ThrowsAny<Exception>(() => database.ExecuteSQL("UPDATE notes SET body = 'first' WHERE id = 2"));

        // The statement wrote nothing, and a non-colliding update still works.
        Assert.Equal("second", Convert.ToString(Assert.Single(database.ExecuteQuery("SELECT body FROM notes WHERE id = 2"))["body"]));
        database.ExecuteSQL("UPDATE notes SET body = 'third' WHERE id = 2");
        Assert.Equal("third", Convert.ToString(Assert.Single(database.ExecuteQuery("SELECT body FROM notes WHERE id = 2"))["body"]));
    }

    [Fact]
    public void ColumnUniqueConstraint_OnSingleFile_IsEnforcedAndSurvivesAReopen()
    {
        using (var database = OpenNew("accounts", "email TEXT UNIQUE"))
        {
            database.ExecuteSQL("INSERT INTO accounts (id, email) VALUES (1, 'a@example.test')");
            Assert.ThrowsAny<Exception>(
                () => database.ExecuteSQL("INSERT INTO accounts (id, email) VALUES (2, 'a@example.test')"));
        }

        using var reopened = new Handle(_factory.Create(FilePath("accounts"), "pw"));

        // The constraint list travels in the catalog block; without it a reopened table accepted the duplicate.
        Assert.ThrowsAny<Exception>(
            () => reopened.ExecuteSQL("INSERT INTO accounts (id, email) VALUES (3, 'a@example.test')"));
        reopened.ExecuteSQL("INSERT INTO accounts (id, email) VALUES (4, 'b@example.test')");
        Assert.Equal(2, reopened.ExecuteQuery("SELECT id FROM accounts").Count);
    }

    /// <summary>Creates a single-file database whose table has a key, a <c>body</c> column and any extra columns.</summary>
    /// <param name="table">The database (and table) name.</param>
    /// <param name="extraColumns">Additional column definitions, verbatim.</param>
    private Handle OpenNew(string table, params string[] extraColumns)
    {
        var database = _factory.Create(FilePath(table), "pw");
        var columns = string.Join(", ", new[] { "id INTEGER PRIMARY KEY", "body TEXT" }.Concat(extraColumns));
        database.ExecuteSQL($"CREATE TABLE {table} ({columns})");
        return new Handle(database);
    }

    private string FilePath(string name) => Path.Combine(_root, $"{name}.scdb");

    /// <summary>
    /// A database handle that can be closed deterministically — <see cref="IDatabase"/> itself is not declared
    /// <see cref="IDisposable"/>, but every implementation is.
    /// </summary>
    private sealed class Handle(IDatabase database) : IDisposable
    {
        private readonly IDatabase database = database;

        internal void ExecuteSQL(string sql) => this.database.ExecuteSQL(sql);

        internal List<Dictionary<string, object>> ExecuteQuery(string sql) => this.database.ExecuteQuery(sql);

        public void Dispose() => (this.database as IDisposable)?.Dispose();
    }
}
