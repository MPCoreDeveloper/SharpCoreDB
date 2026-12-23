// <copyright file="AlterTableKeyConstraintTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Schema;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Issue #874 follow-up: <c>ALTER TABLE … ADD [CONSTRAINT name] UNIQUE | PRIMARY KEY | FOREIGN KEY …</c> and
/// <c>ALTER TABLE … DROP CONSTRAINT</c> for those kinds, with PostgreSQL semantics (SQLite has none of these statements).
/// An added constraint validates the stored rows, is then enforced as the same constraint declared by CREATE TABLE, is
/// reported under its declared name, is written into the recorded CREATE TABLE text and survives a reopen; a dropped one
/// stops being enforced, and a key another table references needs CASCADE. Every case runs on directory and single-file
/// storage.
/// </summary>
public sealed class AlterTableKeyConstraintTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_AlterKeys_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public AlterTableKeyConstraintTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public static TheoryData<string> Modes => new() { "directory", "single-file" };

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
    public void AlterTableAddUnique_Named_IsEnforcedReportedRecordedAndKeptThroughReopen(string mode)
    {
        var path = PathFor(mode, "add_unique");
        var db = OpenAt(mode, path);
        db.ExecuteSQL("CREATE TABLE items (id INTEGER PRIMARY KEY, code TEXT)");
        db.ExecuteSQL("INSERT INTO items (id, code) VALUES (1, 'a')");
        db.ExecuteSQL("INSERT INTO items (id, code) VALUES (2, NULL)");

        db.ExecuteSQL("ALTER TABLE items ADD CONSTRAINT uq_code UNIQUE (code)");

        Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO items (id, code) VALUES (3, 'a')"));
        db.ExecuteSQL("INSERT INTO items (id, code) VALUES (4, NULL)"); // NULLs are distinct
        Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("UPDATE items SET code = 'a' WHERE id = 4"));
        AssertDeclared(((IMetadataProvider)db).GetConstraints("items"), ConstraintKind.Unique, "uq_code");
        Assert.Equal("CREATE TABLE items (id INTEGER PRIMARY KEY, code TEXT, CONSTRAINT uq_code UNIQUE (code))", StoredSql(db, "items"));
        Close(db);

        var reopened = OpenAt(mode, path);
        AssertDeclared(((IMetadataProvider)reopened).GetConstraints("items"), ConstraintKind.Unique, "uq_code");
        Assert.ThrowsAny<Exception>(() => reopened.ExecuteSQL("INSERT INTO items (id, code) VALUES (5, 'a')"));
        Assert.Equal(3, Count(reopened, "items"));
        AssertScriptRoundTrips(mode, reopened, "items");
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AlterTableAddUnique_CompositeUnnamed_IsEnforcedUnderItsDeterministicName(string mode)
    {
        var db = Open(mode, "add_unique_composite");
        db.ExecuteSQL("CREATE TABLE pairs (id INTEGER PRIMARY KEY, a INTEGER, b INTEGER)");
        db.ExecuteSQL("INSERT INTO pairs (id, a, b) VALUES (1, 1, 1)");

        db.ExecuteSQL("ALTER TABLE pairs ADD UNIQUE (a, b)");

        db.ExecuteSQL("INSERT INTO pairs (id, a, b) VALUES (2, 1, 2)");
        Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO pairs (id, a, b) VALUES (3, 1, 1)"));
        var unique = Assert.Single(((IMetadataProvider)db).GetConstraints("pairs"), c => c.Kind == ConstraintKind.Unique);
        Assert.Equal("UNIQUE:pairs:a,b", unique.Name);
        Assert.False(unique.IsDeclaredName);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AlterTableAddUnique_StoredDuplicates_IsRefusedAndNothingChanges(string mode)
    {
        var db = Open(mode, "add_unique_dup");
        db.ExecuteSQL("CREATE TABLE items (id INTEGER PRIMARY KEY, code TEXT)");
        db.ExecuteSQL("INSERT INTO items (id, code) VALUES (1, 'a')");
        db.ExecuteSQL("INSERT INTO items (id, code) VALUES (2, 'a')");
        var sqlBefore = StoredSql(db, "items");

        var error = Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL("ALTER TABLE items ADD CONSTRAINT uq_code UNIQUE (code)"));

        Assert.Equal("could not create unique index \"uq_code\": Key (code)=(a) is duplicated.", error.Message);
        Assert.DoesNotContain(((IMetadataProvider)db).GetConstraints("items"), c => c.Kind == ConstraintKind.Unique);
        Assert.Equal(sqlBefore, StoredSql(db, "items"));
        db.ExecuteSQL("INSERT INTO items (id, code) VALUES (3, 'a')");
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AlterTableAddPrimaryKey_KeylessTable_BecomesTheKeyAndKeepsItsRowsThroughReopen(string mode)
    {
        var path = PathFor(mode, "add_pk");
        var db = OpenAt(mode, path);
        db.ExecuteSQL("CREATE TABLE people (id INTEGER, name TEXT)");
        db.ExecuteSQL("INSERT INTO people (id, name) VALUES (1, 'ann')");
        db.ExecuteSQL("INSERT INTO people (id, name) VALUES (2, 'bob')");

        db.ExecuteSQL("ALTER TABLE people ADD CONSTRAINT pk_people PRIMARY KEY (id)");

        AssertPrimaryKey(db, "people", "pk_people", "id");
        Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO people (id, name) VALUES (1, 'dup')"));
        db.ExecuteSQL("INSERT INTO people (id, name) VALUES (3, 'cy')");
        db.ExecuteSQL("UPDATE people SET name = 'bobby' WHERE id = 2");
        Assert.Equal("bobby", Assert.Single(db.ExecuteQuery("SELECT name FROM people WHERE id = 2"))["name"]);
        Assert.Equal("CREATE TABLE people (id INTEGER, name TEXT, CONSTRAINT pk_people PRIMARY KEY (id))", StoredSql(db, "people"));
        Close(db);

        var reopened = OpenAt(mode, path);
        AssertPrimaryKey(reopened, "people", "pk_people", "id");
        Assert.Equal(["ann", "bobby", "cy"], Names(reopened, "people"));
        Assert.ThrowsAny<Exception>(() => reopened.ExecuteSQL("INSERT INTO people (id, name) VALUES (3, 'dup')"));
        Assert.Null(((IMetadataProvider)reopened).GetTables().Single(t => t.Name == "people").RowIdColumn);
        AssertScriptRoundTrips(mode, reopened, "people");
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AlterTableAddPrimaryKey_CompositeOnKeylessTable_IsEnforcedThroughReopen(string mode)
    {
        var path = PathFor(mode, "add_pk_composite");
        var db = OpenAt(mode, path);
        db.ExecuteSQL("CREATE TABLE grid (x INTEGER, y INTEGER, v TEXT)");
        db.ExecuteSQL("INSERT INTO grid (x, y, v) VALUES (1, 1, 'a')");
        db.ExecuteSQL("INSERT INTO grid (x, y, v) VALUES (1, 2, 'b')");

        db.ExecuteSQL("ALTER TABLE grid ADD PRIMARY KEY (x, y)");

        Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO grid (x, y, v) VALUES (1, 2, 'dup')"));
        db.ExecuteSQL("INSERT INTO grid (x, y, v) VALUES (2, 2, 'c')");
        Assert.All(
            ((IMetadataProvider)db).GetColumns("grid").Where(c => c.Name is "x" or "y"),
            column => Assert.False(column.IsNullable));
        Close(db);

        var reopened = OpenAt(mode, path);
        Assert.ThrowsAny<Exception>(() => reopened.ExecuteSQL("INSERT INTO grid (x, y, v) VALUES (1, 1, 'dup')"));
        Assert.Equal(3, Count(reopened, "grid"));
        Assert.ThrowsAny<Exception>(() => reopened.ExecuteSQL("ALTER TABLE grid ADD PRIMARY KEY (v)"));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AlterTableAddPrimaryKey_TableAlreadyKeyed_IsRefused(string mode)
    {
        var db = Open(mode, "add_pk_twice");
        db.ExecuteSQL("CREATE TABLE keyed (id INTEGER PRIMARY KEY, other INTEGER)");

        var error = Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL("ALTER TABLE keyed ADD PRIMARY KEY (other)"));

        Assert.Equal("multiple primary keys for table \"keyed\" are not allowed", error.Message);
    }

    [Theory]
    [InlineData("directory", "INSERT INTO people (id, name) VALUES (1, 'dup')", "is duplicated")]
    [InlineData("single-file", "INSERT INTO people (id, name) VALUES (1, 'dup')", "is duplicated")]
    [InlineData("directory", "INSERT INTO people (name) VALUES ('no id')", "contains null values")]
    [InlineData("single-file", "INSERT INTO people (name) VALUES ('no id')", "contains null values")]
    public void AlterTableAddPrimaryKey_StoredRowsViolateIt_IsRefusedAndTheTableStaysKeyless(string mode, string insert, string message)
    {
        var db = Open(mode, "add_pk_bad");
        db.ExecuteSQL("CREATE TABLE people (id INTEGER, name TEXT)");
        db.ExecuteSQL("INSERT INTO people (id, name) VALUES (1, 'ann')");
        db.ExecuteSQL(insert);

        var error = Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL("ALTER TABLE people ADD PRIMARY KEY (id)"));

        Assert.Contains(message, error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(((IMetadataProvider)db).GetConstraints("people"), c => c.Kind == ConstraintKind.PrimaryKey);
        Assert.Equal(2, Count(db, "people"));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AlterTableAddForeignKey_Named_IsEnforcedWithItsActionsThroughReopen(string mode)
    {
        var path = PathFor(mode, "add_fk");
        var db = OpenAt(mode, path);
        CreateParentAndChild(db);

        db.ExecuteSQL("ALTER TABLE child ADD CONSTRAINT fk_parent FOREIGN KEY (pid) REFERENCES parent ON DELETE CASCADE");

        var foreignKey = AssertDeclared(((IMetadataProvider)db).GetConstraints("child"), ConstraintKind.ForeignKey, "fk_parent");
        Assert.Equal("parent", foreignKey.ReferencedTable);
        Assert.Equal("CASCADE", foreignKey.OnDelete);
        Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO child (id, pid) VALUES (10, 99)"));
        Assert.EndsWith(", CONSTRAINT fk_parent FOREIGN KEY (pid) REFERENCES parent ON DELETE CASCADE)", StoredSql(db, "child"), StringComparison.Ordinal);
        Close(db);

        var reopened = OpenAt(mode, path);
        AssertDeclared(((IMetadataProvider)reopened).GetConstraints("child"), ConstraintKind.ForeignKey, "fk_parent");
        Assert.ThrowsAny<Exception>(() => reopened.ExecuteSQL("INSERT INTO child (id, pid) VALUES (11, 99)"));
        reopened.ExecuteSQL("DELETE FROM parent WHERE pid = 1");
        Assert.Equal(1, Count(reopened, "child")); // the child of parent 1 went with it; the NULL one stays
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AlterTableAddForeignKey_OrphanedRows_IsRefusedWithPostgresMessage(string mode)
    {
        var db = Open(mode, "add_fk_orphan");
        CreateParentAndChild(db);
        db.ExecuteSQL("INSERT INTO child (id, pid) VALUES (3, 42)");

        var error = Assert.Throws<InvalidOperationException>(() =>
            db.ExecuteSQL("ALTER TABLE child ADD CONSTRAINT fk_parent FOREIGN KEY (pid) REFERENCES parent (pid)"));

        Assert.StartsWith("insert or update on table \"child\" violates foreign key constraint \"fk_parent\"", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(((IMetadataProvider)db).GetConstraints("child"), c => c.Kind == ConstraintKind.ForeignKey);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AlterTableAddForeignKey_ReferencedColumnsNotAKey_IsRefused(string mode)
    {
        var db = Open(mode, "add_fk_nokey");
        db.ExecuteSQL("CREATE TABLE parent (pid INTEGER PRIMARY KEY, label TEXT)");
        db.ExecuteSQL("CREATE TABLE child (id INTEGER PRIMARY KEY, label TEXT)");

        var error = Assert.Throws<InvalidOperationException>(() =>
            db.ExecuteSQL("ALTER TABLE child ADD FOREIGN KEY (label) REFERENCES parent (label)"));

        Assert.Equal("there is no unique constraint matching given keys for referenced table \"parent\"", error.Message);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AlterTableDropConstraint_UniqueByDeclaredAndDeterministicName_StopsEnforcingThroughReopen(string mode)
    {
        var path = PathFor(mode, "drop_unique");
        var db = OpenAt(mode, path);
        db.ExecuteSQL("CREATE TABLE items (id INTEGER PRIMARY KEY, code TEXT UNIQUE, tag TEXT, CONSTRAINT uq_tag UNIQUE (tag))");
        db.ExecuteSQL("INSERT INTO items (id, code, tag) VALUES (1, 'a', 'x')");

        db.ExecuteSQL("ALTER TABLE items DROP CONSTRAINT uq_tag");
        db.ExecuteSQL("ALTER TABLE items DROP CONSTRAINT \"UNIQUE:items:code\"");

        db.ExecuteSQL("INSERT INTO items (id, code, tag) VALUES (2, 'a', 'x')");
        Assert.DoesNotContain(((IMetadataProvider)db).GetConstraints("items"), c => c.Kind == ConstraintKind.Unique);
        Assert.Equal("CREATE TABLE items (id INTEGER PRIMARY KEY, code TEXT, tag TEXT)", StoredSql(db, "items"));
        Close(db);

        var reopened = OpenAt(mode, path);
        reopened.ExecuteSQL("INSERT INTO items (id, code, tag) VALUES (3, 'a', 'x')");
        Assert.DoesNotContain(((IMetadataProvider)reopened).GetConstraints("items"), c => c.Kind == ConstraintKind.Unique);
        Assert.Throws<InvalidOperationException>(() => reopened.ExecuteSQL("ALTER TABLE items DROP CONSTRAINT uq_tag"));
        reopened.ExecuteSQL("ALTER TABLE items DROP CONSTRAINT IF EXISTS uq_tag");
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AlterTableDropConstraint_PrimaryKey_TableBecomesKeylessAndKeepsItsRowsThroughReopen(string mode)
    {
        var path = PathFor(mode, "drop_pk");
        var db = OpenAt(mode, path);
        db.ExecuteSQL("CREATE TABLE people (id INTEGER, name TEXT, CONSTRAINT pk_people PRIMARY KEY (id))");
        db.ExecuteSQL("INSERT INTO people (id, name) VALUES (1, 'ann')");
        db.ExecuteSQL("INSERT INTO people (id, name) VALUES (2, 'bob')");

        db.ExecuteSQL("ALTER TABLE people DROP CONSTRAINT pk_people");

        Assert.DoesNotContain(((IMetadataProvider)db).GetConstraints("people"), c => c.Kind == ConstraintKind.PrimaryKey);
        db.ExecuteSQL("INSERT INTO people (id, name) VALUES (1, 'twin')");
        Assert.Equal("CREATE TABLE people (id INTEGER, name TEXT)", StoredSql(db, "people"));
        Close(db);

        var reopened = OpenAt(mode, path);
        Assert.Equal(["ann", "bob", "twin"], Names(reopened, "people"));
        Assert.DoesNotContain(((IMetadataProvider)reopened).GetConstraints("people"), c => c.Kind == ConstraintKind.PrimaryKey);
        reopened.ExecuteSQL("DELETE FROM people WHERE name = 'twin'");
        reopened.ExecuteSQL("ALTER TABLE people ADD PRIMARY KEY (id)");
        AssertPrimaryKey(reopened, "people", "PRIMARY_KEY:people", "id");
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AlterTableDropConstraint_ReferencedPrimaryKey_NeedsCascadeWhichDropsTheForeignKey(string mode)
    {
        var path = PathFor(mode, "drop_referenced");
        var db = OpenAt(mode, path);
        db.ExecuteSQL("CREATE TABLE parent (pid INTEGER, CONSTRAINT pk_parent PRIMARY KEY (pid))");
        db.ExecuteSQL("CREATE TABLE child (id INTEGER PRIMARY KEY, pid INTEGER, CONSTRAINT fk_parent FOREIGN KEY (pid) REFERENCES parent (pid))");
        db.ExecuteSQL("INSERT INTO parent (pid) VALUES (1)");
        db.ExecuteSQL("INSERT INTO child (id, pid) VALUES (1, 1)");

        var error = Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL("ALTER TABLE parent DROP CONSTRAINT pk_parent"));
        Assert.StartsWith("cannot drop constraint pk_parent on table parent because other objects depend on it", error.Message, StringComparison.Ordinal);
        Assert.Contains("fk_parent", error.Message, StringComparison.Ordinal);

        // A table-level PRIMARY KEY in CREATE TABLE leaves its column nullable in the metadata, as before this change.
        AssertPrimaryKey(db, "parent", "pk_parent", "pid", notNull: false);

        db.ExecuteSQL("ALTER TABLE parent DROP CONSTRAINT pk_parent CASCADE");

        Assert.DoesNotContain(((IMetadataProvider)db).GetConstraints("child"), c => c.Kind == ConstraintKind.ForeignKey);
        Assert.Equal("CREATE TABLE child (id INTEGER PRIMARY KEY, pid INTEGER)", StoredSql(db, "child"));
        db.ExecuteSQL("INSERT INTO child (id, pid) VALUES (2, 99)");
        Close(db);

        var reopened = OpenAt(mode, path);
        Assert.DoesNotContain(((IMetadataProvider)reopened).GetConstraints("child"), c => c.Kind == ConstraintKind.ForeignKey);
        Assert.DoesNotContain(((IMetadataProvider)reopened).GetConstraints("parent"), c => c.Kind == ConstraintKind.PrimaryKey);
        reopened.ExecuteSQL("INSERT INTO child (id, pid) VALUES (3, 98)");
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AlterTableDropConstraint_SelfReferencedInlineKeyWithCascade_DropsBothAndTheirRecordedClauses(string mode)
    {
        var path = PathFor(mode, "drop_self");
        var db = OpenAt(mode, path);
        db.ExecuteSQL("CREATE TABLE emp (id INTEGER PRIMARY KEY, boss INTEGER)");
        db.ExecuteSQL("INSERT INTO emp (id, boss) VALUES (1, NULL)");
        db.ExecuteSQL("INSERT INTO emp (id, boss) VALUES (2, 1)");
        db.ExecuteSQL("ALTER TABLE emp ADD FOREIGN KEY (boss) REFERENCES emp");
        Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO emp (id, boss) VALUES (3, 9)"));
        Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL("ALTER TABLE emp DROP CONSTRAINT \"PRIMARY_KEY:emp\""));

        db.ExecuteSQL("ALTER TABLE emp DROP CONSTRAINT \"PRIMARY_KEY:emp\" CASCADE");

        Assert.Equal("CREATE TABLE emp (id INTEGER, boss INTEGER)", StoredSql(db, "emp"));
        Assert.DoesNotContain(((IMetadataProvider)db).GetConstraints("emp"), c => c.Kind is ConstraintKind.PrimaryKey or ConstraintKind.ForeignKey);
        db.ExecuteSQL("INSERT INTO emp (id, boss) VALUES (2, 9)");
        Close(db);

        var reopened = OpenAt(mode, path);
        Assert.Equal(3, Count(reopened, "emp"));
        Assert.DoesNotContain(((IMetadataProvider)reopened).GetConstraints("emp"), c => c.Kind is ConstraintKind.PrimaryKey or ConstraintKind.ForeignKey);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AlterTableDropConstraint_ForeignKeyByDeterministicName_StopsEnforcingThroughReopen(string mode)
    {
        var path = PathFor(mode, "drop_fk");
        var db = OpenAt(mode, path);
        db.ExecuteSQL("CREATE TABLE parent (pid INTEGER PRIMARY KEY)");
        db.ExecuteSQL("CREATE TABLE child (id INTEGER PRIMARY KEY, pid INTEGER REFERENCES parent(pid))");

        db.ExecuteSQL("ALTER TABLE child DROP CONSTRAINT \"FOREIGN_KEY:child:pid:parent\"");

        db.ExecuteSQL("INSERT INTO child (id, pid) VALUES (1, 77)");
        Assert.Equal("CREATE TABLE child (id INTEGER PRIMARY KEY, pid INTEGER)", StoredSql(db, "child"));
        Close(db);

        var reopened = OpenAt(mode, path);
        reopened.ExecuteSQL("INSERT INTO child (id, pid) VALUES (2, 78)");
        Assert.DoesNotContain(((IMetadataProvider)reopened).GetConstraints("child"), c => c.Kind == ConstraintKind.ForeignKey);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AlterTableAddAndDropKeys_RecordedTextAndScript_ReExecuteIntoTheSameConstraints(string mode)
    {
        var db = Open(mode, "round_trip");
        db.ExecuteSQL("CREATE TABLE parent (pid INTEGER, code TEXT)");
        db.ExecuteSQL("CREATE TABLE child (id INTEGER PRIMARY KEY, pid INTEGER, note TEXT)");
        db.ExecuteSQL("ALTER TABLE parent ADD CONSTRAINT pk_parent PRIMARY KEY (pid)");
        db.ExecuteSQL("ALTER TABLE parent ADD CONSTRAINT uq_code UNIQUE (code)");
        db.ExecuteSQL("ALTER TABLE child ADD CONSTRAINT fk_parent FOREIGN KEY (pid) REFERENCES parent (pid) ON UPDATE CASCADE");
        db.ExecuteSQL("ALTER TABLE child ADD CONSTRAINT uq_note UNIQUE (note)");
        db.ExecuteSQL("ALTER TABLE child DROP CONSTRAINT uq_note");

        var fromText = Open(mode, "round_trip_text");
        fromText.ExecuteSQL(StoredSql(db, "parent"));
        fromText.ExecuteSQL(StoredSql(db, "child"));
        var fromScript = Open(mode, "round_trip_script");
        fromScript.ExecuteSQL(Script(db, "parent"));
        fromScript.ExecuteSQL(Script(db, "child"));

        // The recorded text keeps the columns as written, and CREATE TABLE … PRIMARY KEY (pid) leaves pid nullable in the
        // metadata where ADD PRIMARY KEY makes it NOT NULL (PostgreSQL); the generated script writes the NOT NULL out.
        foreach (var table in new[] { "parent", "child" })
        {
            Assert.Equal(DescribeNamedConstraints(db, table, includeNotNull: false), DescribeNamedConstraints(fromText, table, includeNotNull: false));
            Assert.Equal(DescribeNamedConstraints(db, table), DescribeNamedConstraints(fromScript, table));
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AlterTableAddConstraint_NameAlreadyUsed_IsRefused(string mode)
    {
        var db = Open(mode, "name_taken");
        db.ExecuteSQL("CREATE TABLE items (id INTEGER PRIMARY KEY, a INTEGER, b INTEGER, CONSTRAINT ck_a CHECK (a > 0))");

        var error = Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL("ALTER TABLE items ADD CONSTRAINT ck_a UNIQUE (b)"));

        Assert.Equal("constraint \"ck_a\" for relation \"items\" already exists", error.Message);
    }

    private static void CreateParentAndChild(IDatabase db)
    {
        db.ExecuteSQL("CREATE TABLE parent (pid INTEGER PRIMARY KEY, label TEXT)");
        db.ExecuteSQL("CREATE TABLE child (id INTEGER PRIMARY KEY, pid INTEGER)");
        db.ExecuteSQL("INSERT INTO parent (pid, label) VALUES (1, 'one')");
        db.ExecuteSQL("INSERT INTO parent (pid, label) VALUES (2, 'two')");
        db.ExecuteSQL("INSERT INTO child (id, pid) VALUES (1, 1)");
        db.ExecuteSQL("INSERT INTO child (id, pid) VALUES (2, NULL)");
    }

    private static ConstraintDescriptor AssertDeclared(IReadOnlyList<ConstraintDescriptor> constraints, ConstraintKind kind, string name)
    {
        var constraint = Assert.Single(constraints, c => c.Kind == kind && c.Name == name);
        Assert.True(constraint.IsDeclaredName);
        return constraint;
    }

    private static void AssertPrimaryKey(IDatabase db, string table, string name, string column, bool notNull = true)
    {
        var primaryKey = Assert.Single(((IMetadataProvider)db).GetConstraints(table), c => c.Kind == ConstraintKind.PrimaryKey);
        Assert.Equal(name, primaryKey.Name);
        Assert.Equal([column], primaryKey.Columns);
        var keyColumn = Assert.Single(((IMetadataProvider)db).GetColumns(table), c => c.Name == column);
        Assert.True(keyColumn.IsPrimaryKey);
        Assert.Equal(!notNull, keyColumn.IsNullable);
    }

    private void AssertScriptRoundTrips(string mode, IDatabase db, string table)
    {
        var copy = Open(mode, $"{table}_copy_{Guid.NewGuid():N}");
        copy.ExecuteSQL(Script(db, table));
        Assert.Equal(DescribeNamedConstraints(db, table), DescribeNamedConstraints(copy, table));
    }

    private static int Count(IDatabase db, string table) => db.ExecuteQuery($"SELECT * FROM {table}").Count;

    private static string[] Names(IDatabase db, string table) =>
        [.. db.ExecuteQuery($"SELECT name FROM {table}").Select(row => (string)row["name"]).Order(StringComparer.Ordinal)];

    private static string Script(IDatabase db, string tableName)
    {
        var script = ((IMetadataProvider)db).GetCreateTableScript(tableName);
        Assert.NotNull(script);
        return script;
    }

    private static string StoredSql(IDatabase db, string tableName)
    {
        var row = Assert.Single(db.ExecuteQuery($"SELECT sql FROM sqlite_master WHERE type = 'table' AND name = '{tableName}'"));
        return Assert.IsType<string>(row["sql"]);
    }

    private static string[] DescribeNamedConstraints(IDatabase db, string tableName, bool includeNotNull = true) =>
        [.. ((IMetadataProvider)db).GetConstraints(tableName).Where(constraint => includeNotNull || constraint.Kind != ConstraintKind.NotNull).Select(constraint =>
            $"{constraint.Name}|{constraint.IsDeclaredName}|{constraint.Kind}|{string.Join(",", constraint.Columns)}|" +
            $"{constraint.ReferencedTable}|{constraint.OnUpdate}|{constraint.OnDelete}").Order(StringComparer.Ordinal)];

    private string PathFor(string mode, string name) =>
        Path.Combine(this._root, mode == "single-file" ? $"{name}.scdb" : name);

    private IDatabase Open(string mode, string name) => OpenAt(mode, PathFor(mode, name));

    private IDatabase OpenAt(string mode, string path)
    {
        var db = mode == "single-file"
            ? this._factory.CreateWithOptions(path, "pw", DatabaseOptions.CreateSingleFileDefault())
            : this._factory.Create(path, "pw");

        this._opened.Add(db);
        return db;
    }

    private void Close(IDatabase db)
    {
        db.Flush();
        (db as IDisposable)?.Dispose();
        this._opened.Remove(db);
    }
}
