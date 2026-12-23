// <copyright file="DdlRoundTripTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Schema;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Issue #874, round-trip DDL: <see cref="IMetadataProvider.GetCreateTableScript(string)"/> wrote a trailing comma
/// after a closing table CHECK, every declared constraint name except a table CHECK's was replaced by the
/// deterministic scheme (and the script dropped all of them), and <c>ALTER TABLE</c> on a schema-qualified table left
/// the recorded <c>CREATE TABLE</c> text (<c>sqlite_master.sql</c>) stale — on single-file storage the ALTER itself was
/// silently ignored. Every case runs on directory and single-file storage.
/// </summary>
public sealed class DdlRoundTripTests : IDisposable
{
    private const string ParentDdl = "CREATE TABLE parent (pid INTEGER, CONSTRAINT pk_parent PRIMARY KEY (pid))";

    private const string NamedDdl =
        "CREATE TABLE named_t (id INTEGER PRIMARY KEY, amount INTEGER, pid INTEGER, " +
        "CONSTRAINT ck_amount_pos CHECK (amount > 0), CONSTRAINT uq_amount UNIQUE (amount), " +
        "CONSTRAINT fk_parent FOREIGN KEY (pid) REFERENCES parent(pid))";

    private static readonly Regex TrailingComma = new(@",\s*\)\s*;\s*$", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_Ddl874_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    public DdlRoundTripTests()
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
    public void GetCreateTableScript_TableCheckLast_HasNoTrailingCommaAndReExecutes(string mode)
    {
        var db = Open(mode, "trailing");
        db.ExecuteSQL("CREATE TABLE amounts (id INTEGER PRIMARY KEY, amount INTEGER, CHECK (amount > 0))");

        var script = Script(db, "amounts");

        Assert.DoesNotMatch(TrailingComma, script);
        Assert.EndsWith($"CHECK (amount > 0){Environment.NewLine});", script, StringComparison.Ordinal);
        var copy = Open(mode, "trailing_copy");
        copy.ExecuteSQL(script);
        Assert.Equal(DescribeConstraints(db, "amounts"), DescribeConstraints(copy, "amounts"));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void GetCreateTableScript_EveryTableClauseKind_IsValidSqlThatReExecutes(string mode)
    {
        var db = Open(mode, "clauses");
        db.ExecuteSQL("CREATE TABLE parent (pid INTEGER PRIMARY KEY)");
        db.ExecuteSQL(
            "CREATE TABLE child (a INTEGER, b INTEGER, code TEXT, pid INTEGER, " +
            "PRIMARY KEY (a, b), UNIQUE (code), CHECK (a < b), FOREIGN KEY (pid) REFERENCES parent(pid))");
        db.ExecuteSQL("CREATE TABLE checks_only (x INTEGER, y INTEGER, CHECK (x < y), CHECK (x > 0))");
        db.ExecuteSQL("CREATE TABLE unique_only (x INTEGER, y INTEGER, UNIQUE (x, y))");

        var copy = Open(mode, "clauses_copy");
        copy.ExecuteSQL(Script(db, "parent"));
        foreach (var table in new[] { "child", "checks_only", "unique_only" })
        {
            var script = Script(db, table);
            Assert.DoesNotMatch(TrailingComma, script);
            copy.ExecuteSQL(script);
            Assert.Equal(DescribeConstraints(db, table), DescribeConstraints(copy, table));
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void GetConstraints_DeclaredNamesOfEveryKind_AreReportedAsDeclared(string mode)
    {
        var db = CreateNamedTables(mode, "names");
        var meta = (IMetadataProvider)db;

        var constraints = meta.GetConstraints("named_t");
        AssertDeclared(constraints, ConstraintKind.Unique, "uq_amount");
        AssertDeclared(constraints, ConstraintKind.Check, "ck_amount_pos");
        var foreignKey = AssertDeclared(constraints, ConstraintKind.ForeignKey, "fk_parent");
        Assert.Equal("pk_parent", foreignKey.ReferencedConstraint);
        AssertDeclared(meta.GetConstraints("parent"), ConstraintKind.PrimaryKey, "pk_parent");

        // An unnamed constraint keeps its deterministic name, which other code keys on.
        var primaryKey = Assert.Single(constraints, c => c.Kind == ConstraintKind.PrimaryKey);
        Assert.Equal("PRIMARY_KEY:named_t", primaryKey.Name);
        Assert.False(primaryKey.IsDeclaredName);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void InformationSchema_DeclaredNames_AppearInEveryConstraintView(string mode)
    {
        var db = CreateNamedTables(mode, "info_schema");

        var names = db.ExecuteQuery(
                "SELECT constraint_name FROM information_schema.table_constraints WHERE table_name = 'named_t'")
            .Select(row => (string)row["constraint_name"])
            .ToList();
        Assert.Contains("uq_amount", names);
        Assert.Contains("ck_amount_pos", names);
        Assert.Contains("fk_parent", names);
        Assert.Contains("PRIMARY_KEY:named_t", names);

        var referential = Assert.Single(db.ExecuteQuery(
            "SELECT constraint_name, unique_constraint_name FROM information_schema.referential_constraints"));
        Assert.Equal("fk_parent", referential["constraint_name"]);
        Assert.Equal("pk_parent", referential["unique_constraint_name"]);

        var keyUsage = db.ExecuteQuery(
            "SELECT column_name FROM information_schema.key_column_usage WHERE constraint_name = 'uq_amount'");
        Assert.Equal("amount", Assert.Single(keyUsage)["column_name"]);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void GetCreateTableScript_DeclaredNames_RoundTripIntoAnEquivalentTable(string mode)
    {
        var db = CreateNamedTables(mode, "roundtrip");
        db.ExecuteSQL("ALTER TABLE named_t ADD COLUMN note TEXT");

        var script = Script(db, "named_t");
        Assert.Contains("CONSTRAINT uq_amount UNIQUE (amount)", script, StringComparison.Ordinal);
        Assert.Contains("CONSTRAINT ck_amount_pos CHECK (amount > 0)", script, StringComparison.Ordinal);
        Assert.Contains("CONSTRAINT fk_parent FOREIGN KEY (pid) REFERENCES parent(pid)", script, StringComparison.Ordinal);
        Assert.DoesNotMatch(TrailingComma, script);
        Assert.Contains("CONSTRAINT pk_parent PRIMARY KEY (pid)", Script(db, "parent"), StringComparison.Ordinal);

        var copy = Open(mode, "roundtrip_copy");
        copy.ExecuteSQL(Script(db, "parent"));
        copy.ExecuteSQL(script);

        Assert.Equal(DescribeNamedConstraints(db, "parent"), DescribeNamedConstraints(copy, "parent"));
        Assert.Equal(DescribeNamedConstraints(db, "named_t"), DescribeNamedConstraints(copy, "named_t"));
        Assert.Equal(script, Script(copy, "named_t"));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void GetConstraints_ColumnLevelDeclaredNames_AreKept(string mode)
    {
        var db = Open(mode, "column_level");
        db.ExecuteSQL("CREATE TABLE parent (pid INTEGER PRIMARY KEY)");
        db.ExecuteSQL(
            "CREATE TABLE items (id INTEGER CONSTRAINT pk_items PRIMARY KEY, code TEXT CONSTRAINT uq_code UNIQUE, " +
            "pid INTEGER CONSTRAINT fk_items_parent REFERENCES parent(pid))");

        var constraints = ((IMetadataProvider)db).GetConstraints("items");
        AssertDeclared(constraints, ConstraintKind.PrimaryKey, "pk_items");
        AssertDeclared(constraints, ConstraintKind.Unique, "uq_code");
        AssertDeclared(constraints, ConstraintKind.ForeignKey, "fk_items_parent");

        var copy = Open(mode, "column_level_copy");
        copy.ExecuteSQL(Script(db, "parent"));
        copy.ExecuteSQL(Script(db, "items"));
        Assert.Equal(DescribeNamedConstraints(db, "items"), DescribeNamedConstraints(copy, "items"));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Reopen_DeclaredConstraintNames_AreKept(string mode)
    {
        var path = PathFor(mode, "reopen");
        var db = OpenAt(mode, path);
        db.ExecuteSQL(ParentDdl);
        db.ExecuteSQL(NamedDdl);
        db.ExecuteSQL("INSERT INTO parent (pid) VALUES (1)");
        var before = DescribeNamedConstraints(db, "named_t");
        var scriptBefore = Script(db, "named_t");
        Close(db);

        var reopened = OpenAt(mode, path);

        Assert.Equal(before, DescribeNamedConstraints(reopened, "named_t"));
        Assert.Equal(scriptBefore, Script(reopened, "named_t"));
        AssertDeclared(((IMetadataProvider)reopened).GetConstraints("parent"), ConstraintKind.PrimaryKey, "pk_parent");
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AlterTableRenameColumn_KeyColumnOfANamedUnique_KeepsTheNameThroughReopen(string mode)
    {
        var path = PathFor(mode, "rename_unique");
        var db = OpenAt(mode, path);
        db.ExecuteSQL("CREATE TABLE codes (id INTEGER PRIMARY KEY, code TEXT, CONSTRAINT uq_code UNIQUE (code))");
        db.ExecuteSQL("ALTER TABLE codes RENAME COLUMN code TO code2");

        var unique = AssertDeclared(((IMetadataProvider)db).GetConstraints("codes"), ConstraintKind.Unique, "uq_code");
        Assert.Equal(["code2"], unique.Columns);
        Assert.Contains("CONSTRAINT uq_code UNIQUE (code2)", Script(db, "codes"), StringComparison.Ordinal);
        Close(db);

        var reopened = OpenAt(mode, path);
        AssertDeclared(((IMetadataProvider)reopened).GetConstraints("codes"), ConstraintKind.Unique, "uq_code");
        reopened.ExecuteSQL("INSERT INTO codes (id, code2) VALUES (1, 'a')");
        Assert.ThrowsAny<Exception>(() => reopened.ExecuteSQL("INSERT INTO codes (id, code2) VALUES (2, 'a')"));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AlterTableRenameTo_TableWithNamedConstraints_KeepsTheNamesThroughReopen(string mode)
    {
        var path = PathFor(mode, "rename_table");
        var db = OpenAt(mode, path);
        db.ExecuteSQL("CREATE TABLE codes (id INTEGER, code TEXT, CONSTRAINT pk_codes PRIMARY KEY (id), CONSTRAINT uq_code UNIQUE (code))");
        db.ExecuteSQL("ALTER TABLE codes RENAME TO codes2");

        AssertDeclared(((IMetadataProvider)db).GetConstraints("codes2"), ConstraintKind.Unique, "uq_code");
        Assert.Equal(
            "CREATE TABLE \"codes2\" (id INTEGER, code TEXT, CONSTRAINT pk_codes PRIMARY KEY (id), CONSTRAINT uq_code UNIQUE (code))",
            StoredSql(db, "codes2"));
        Close(db);

        var reopened = OpenAt(mode, path);
        var constraints = ((IMetadataProvider)reopened).GetConstraints("codes2");
        AssertDeclared(constraints, ConstraintKind.PrimaryKey, "pk_codes");
        AssertDeclared(constraints, ConstraintKind.Unique, "uq_code");
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AlterTableAddAndDropConstraint_NamedCheck_UpdatesCreateSqlAndConstraints(string mode)
    {
        var db = CreateNamedTables(mode, "alter_check");

        db.ExecuteSQL("ALTER TABLE named_t ADD CONSTRAINT ck_small CHECK (amount < 1000)");
        Assert.EndsWith("CONSTRAINT ck_small CHECK (amount < 1000))", StoredSql(db, "named_t"), StringComparison.Ordinal);
        AssertDeclared(((IMetadataProvider)db).GetConstraints("named_t"), ConstraintKind.Check, "ck_small");

        db.ExecuteSQL("ALTER TABLE named_t DROP CONSTRAINT ck_amount_pos");
        var stored = StoredSql(db, "named_t");
        Assert.DoesNotContain("ck_amount_pos", stored, StringComparison.Ordinal);
        Assert.Contains("CONSTRAINT uq_amount UNIQUE (amount)", stored, StringComparison.Ordinal);
        Assert.DoesNotContain(((IMetadataProvider)db).GetConstraints("named_t"), c => c.Name == "ck_amount_pos");

        // The recorded text stays executable and declares the same named constraints (an added CHECK is stored without
        // its keyword, a declared one with it, so the expressions are compared by the generated script instead).
        var copy = Open(mode, "alter_check_copy");
        copy.ExecuteSQL(ParentDdl);
        copy.ExecuteSQL(stored);
        Assert.Equal(
            ((IMetadataProvider)db).GetConstraints("named_t").Select(c => $"{c.Name}|{c.Kind}").Order(),
            ((IMetadataProvider)copy).GetConstraints("named_t").Select(c => $"{c.Name}|{c.Kind}").Order());
        Assert.Equal(Script(db, "named_t"), Script(copy, "named_t"));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AlterTableDropConstraint_UnnamedCheckByDeterministicName_UpdatesCreateSql(string mode)
    {
        var db = Open(mode, "drop_unnamed");
        db.ExecuteSQL("CREATE TABLE t (a INTEGER, b INTEGER, CHECK (a > 0), CHECK (b > 0))");

        db.ExecuteSQL("ALTER TABLE t DROP CONSTRAINT \"CHECK:t:1\"");

        Assert.Equal("CREATE TABLE t (a INTEGER, b INTEGER, CHECK (b > 0))", StoredSql(db, "t"));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AlterTableDropConstraint_NamedUnique_DropsItAndItsRecordedClause(string mode)
    {
        var db = CreateNamedTables(mode, "drop_unique");

        db.ExecuteSQL("ALTER TABLE named_t DROP CONSTRAINT uq_amount");

        Assert.DoesNotContain(((IMetadataProvider)db).GetConstraints("named_t"), c => c.Kind == ConstraintKind.Unique);
        Assert.DoesNotContain("uq_amount", StoredSql(db, "named_t"), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AlterTableAddConstraint_UniqueConstraint_AddsTheConstraintWithoutAddingAColumn(string mode)
    {
        var db = CreateNamedTables(mode, "add_unique");
        var columnsBefore = ((IMetadataProvider)db).GetColumns("named_t").Select(c => c.Name).ToList();

        db.ExecuteSQL("ALTER TABLE named_t ADD CONSTRAINT uq_pid UNIQUE (pid)");

        Assert.Equal(columnsBefore, ((IMetadataProvider)db).GetColumns("named_t").Select(c => c.Name).ToList());
        AssertDeclared(((IMetadataProvider)db).GetConstraints("named_t"), ConstraintKind.Unique, "uq_pid");
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void AlterTable_SchemaQualifiedTable_KeepsCreateSqlInSyncForEveryVariant(string mode)
    {
        var path = PathFor(mode, "qualified");
        var db = OpenAt(mode, path);
        db.ExecuteSQL("CREATE SCHEMA sales");
        db.ExecuteSQL("CREATE TABLE sales.orders (id INTEGER PRIMARY KEY, qty INTEGER)");

        db.ExecuteSQL("ALTER TABLE sales.orders ADD COLUMN extra TEXT");
        Assert.Equal("CREATE TABLE sales.orders (id INTEGER PRIMARY KEY, qty INTEGER, extra TEXT)", StoredSql(db, "sales.orders"));
        Assert.Contains("extra", ((IMetadataProvider)db).GetColumns("sales.orders").Select(c => c.Name));

        db.ExecuteSQL("ALTER TABLE sales.orders RENAME COLUMN extra TO note");
        Assert.Equal("CREATE TABLE sales.orders (id INTEGER PRIMARY KEY, qty INTEGER, note TEXT)", StoredSql(db, "sales.orders"));

        db.ExecuteSQL("ALTER TABLE sales.orders ADD CONSTRAINT ck_qty CHECK (qty > 0)");
        Assert.Equal(
            "CREATE TABLE sales.orders (id INTEGER PRIMARY KEY, qty INTEGER, note TEXT, CONSTRAINT ck_qty CHECK (qty > 0))",
            StoredSql(db, "sales.orders"));

        db.ExecuteSQL("ALTER TABLE sales.orders DROP COLUMN note");
        db.ExecuteSQL("ALTER TABLE sales.orders DROP CONSTRAINT ck_qty");
        Assert.Equal("CREATE TABLE sales.orders (id INTEGER PRIMARY KEY, qty INTEGER)", StoredSql(db, "sales.orders"));
        Assert.DoesNotContain(((IMetadataProvider)db).GetConstraints("sales.orders"), c => c.Kind == ConstraintKind.Check);

        db.ExecuteSQL("ALTER TABLE sales.orders ADD COLUMN extra TEXT");
        Close(db);

        var reopened = OpenAt(mode, path);
        Assert.Equal("CREATE TABLE sales.orders (id INTEGER PRIMARY KEY, qty INTEGER, extra TEXT)", StoredSql(reopened, "sales.orders"));
        Assert.Contains("extra", ((IMetadataProvider)reopened).GetColumns("sales.orders").Select(c => c.Name));

        // RENAME TO registers the table under the name written, and the recorded text follows it.
        reopened.ExecuteSQL("ALTER TABLE sales.orders RENAME TO sales.orders_archive");
        Assert.Equal(
            "CREATE TABLE sales.orders_archive (id INTEGER PRIMARY KEY, qty INTEGER, extra TEXT)",
            StoredSql(reopened, "sales.orders_archive"));
    }

    private static ConstraintDescriptor AssertDeclared(
        IReadOnlyList<ConstraintDescriptor> constraints,
        ConstraintKind kind,
        string name)
    {
        var constraint = Assert.Single(constraints, c => c.Kind == kind && c.Name == name);
        Assert.True(constraint.IsDeclaredName);
        return constraint;
    }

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

    private static string[] DescribeConstraints(IDatabase db, string tableName) =>
        [.. ((IMetadataProvider)db).GetConstraints(tableName).Select(constraint =>
            $"{constraint.Kind}|{string.Join(",", constraint.Columns)}|{constraint.Expression}|{constraint.ReferencedTable}|{constraint.ReferencedColumn}|{constraint.OnUpdate}|{constraint.OnDelete}")];

    private static string[] DescribeNamedConstraints(IDatabase db, string tableName) =>
        [.. ((IMetadataProvider)db).GetConstraints(tableName).Select(constraint =>
            $"{constraint.Name}|{constraint.IsDeclaredName}|{constraint.Kind}|{string.Join(",", constraint.Columns)}|{constraint.Expression}|{constraint.ReferencedTable}|{constraint.ReferencedConstraint}")];

    private IDatabase CreateNamedTables(string mode, string name)
    {
        var db = Open(mode, name);
        db.ExecuteSQL(ParentDdl);
        db.ExecuteSQL(NamedDdl);
        return db;
    }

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
