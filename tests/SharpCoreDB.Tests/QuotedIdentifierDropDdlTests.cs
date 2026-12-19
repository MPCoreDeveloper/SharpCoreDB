// <copyright file="QuotedIdentifierDropDdlTests.cs" company="MPCoreDeveloper">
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
/// Issue #778: directory-mode DDL must resolve a quoted identifier the same way CREATE TABLE does — <c>"t"</c>,
/// <c>[t]</c>, <c>`t`</c> and a quoted name with a space name the same object as the bare spelling. <c>DROP TABLE</c>
/// looked the raw split token up (quotes included) and so failed, and <c>DROP TABLE IF EXISTS</c> turned the miss into a
/// silent no-op that left the table in place. <c>CREATE INDEX</c> catalogued the quoted index and column names verbatim
/// and <c>DROP INDEX</c> compared the raw token; the same token-verbatim reading sat in DROP VIEW / TRIGGER / PROCEDURE,
/// CREATE VIEW / TRIGGER / PROCEDURE, EXEC and the vector-index pair, which are pinned here too.
/// </summary>
public sealed class QuotedIdentifierDropDdlTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root;
    private readonly System.Collections.Generic.List<IDatabase> _opened = [];

    public QuotedIdentifierDropDdlTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _root = Path.Combine(Path.GetTempPath(), $"SCDB_QuotedDrop_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        foreach (var db in _opened)
        {
            try { (db as IDisposable)?.Dispose(); } catch { }
        }

        try { SharpCoreDB.Services.SqlParser.ClearAllTriggersForTesting(); } catch { }

        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
        catch
        {
            // the test's own temp directory
        }
    }

    [Theory]
    [InlineData("\"t\"")]
    [InlineData("[t]")]
    [InlineData("`t`")]
    [InlineData("t")]
    public void ExecuteSql_DropTable_QuotedName_DropsTheTableAndItsFile(string form)
    {
        var dir = NewDirectory($"drop_{Math.Abs(form.GetHashCode())}");
        var db = Open(dir);

        db.ExecuteSQL($"CREATE TABLE {form} (id INTEGER PRIMARY KEY, body TEXT)");
        db.ExecuteSQL($"INSERT INTO {form} (id, body) VALUES (1, 'x')");
        Assert.True(db.TryGetTable("t", out _));

        db.ExecuteSQL($"DROP TABLE {form}");

        Assert.False(db.TryGetTable("t", out _), "DROP TABLE must remove the table the quoted name resolves to");
        Assert.False(File.Exists(Path.Combine(dir, "t.dat")), "DROP TABLE must delete the data file");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY)"); // recreating proves nothing was left behind
    }

    [Theory]
    [InlineData("\"t\"", "t")]
    [InlineData("t", "\"t\"")]
    [InlineData("[t]", "\"t\"")]
    [InlineData("`t`", "[t]")]
    public void ExecuteSql_DropTable_MixedQuoting_CreateAndDropResolveTheSameTable(string createdForm, string droppedForm)
    {
        var dir = NewDirectory($"mixed_{Math.Abs(createdForm.GetHashCode())}_{Math.Abs(droppedForm.GetHashCode())}");
        var db = Open(dir);

        db.ExecuteSQL($"CREATE TABLE {createdForm} (id INTEGER)");
        db.ExecuteSQL($"DROP TABLE {droppedForm}");

        Assert.False(db.TryGetTable("t", out _));
    }

    [Theory]
    [InlineData("\"t\"")]
    [InlineData("[t]")]
    [InlineData("`t`")]
    public void ExecuteSql_DropTableIfExists_QuotedExistingTable_ActuallyDropsIt(string form)
    {
        var dir = NewDirectory($"ifexists_{Math.Abs(form.GetHashCode())}");
        var db = Open(dir);

        db.ExecuteSQL($"CREATE TABLE {form} (id INTEGER PRIMARY KEY)");
        db.ExecuteSQL($"INSERT INTO {form} (id) VALUES (1)");

        // The most dangerous shape of #778: the statement reported success and left the table in place, so the
        // CREATE TABLE below failed with "already exists".
        db.ExecuteSQL($"DROP TABLE IF EXISTS {form}");

        Assert.False(db.TryGetTable("t", out _));
        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY)");
        Assert.True(db.TryGetTable("t", out _));
    }

    [Theory]
    [InlineData("DROP TABLE IF EXISTS \"ghost\"")]
    [InlineData("DROP TABLE IF EXISTS [ghost]")]
    [InlineData("DROP TABLE IF EXISTS `ghost`")]
    [InlineData("DROP TABLE IF EXISTS ghost")]
    public void ExecuteSql_DropTableIfExists_QuotedMissingTable_IsSilent(string sql)
    {
        var db = Open(NewDirectory($"silent_{Math.Abs(sql.GetHashCode())}"));

        var exception = Record.Exception(() => db.ExecuteSQL(sql));

        Assert.Null(exception);
    }

    [Theory]
    [InlineData("DROP TABLE \"ghost\"", "ghost")]
    [InlineData("DROP TABLE [ghost]", "ghost")]
    [InlineData("DROP TABLE `ghost`", "ghost")]
    public void ExecuteSql_DropTable_QuotedMissingTable_ReportsTheBareName(string sql, string expectedName)
    {
        var db = Open(NewDirectory($"missing_{Math.Abs(sql.GetHashCode())}"));

        var error = Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL(sql));

        Assert.Contains($"Table {expectedName} does not exist", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("\"my table\"")]
    [InlineData("[my table]")]
    [InlineData("`my table`")]
    public void ExecuteSql_DropTable_QuotedNameWithSpace_DropsTheTable(string form)
    {
        var db = Open(NewDirectory($"space_{Math.Abs(form.GetHashCode())}"));

        db.ExecuteSQL($"CREATE TABLE {form} (id INTEGER PRIMARY KEY)");
        db.ExecuteSQL($"INSERT INTO {form} (id) VALUES (1)");
        Assert.True(db.TryGetTable("my table", out _));

        db.ExecuteSQL($"DROP TABLE {form}");

        Assert.False(db.TryGetTable("my table", out _));
    }

    [Fact]
    public void ExecuteSql_AlterTableRenameTo_QuotedThenDropQuoted_DropsTheRenamedTable()
    {
        var db = Open(NewDirectory("rename_drop"));

        // The exact sequence from #778: rename works, dropping the renamed table did not.
        db.ExecuteSQL("CREATE TABLE \"t\" (id INTEGER PRIMARY KEY)");
        db.ExecuteSQL("ALTER TABLE \"t\" RENAME TO \"t2\"");
        Assert.False(db.TryGetTable("t", out _));
        Assert.True(db.TryGetTable("t2", out _));

        db.ExecuteSQL("DROP TABLE \"t2\"");

        Assert.False(db.TryGetTable("t2", out _));
    }

    [Fact]
    public void ExecuteSql_AlterTableRenameTo_QuotedNewNameWithSpace_RenamesAndDrops()
    {
        var db = Open(NewDirectory("rename_space"));

        db.ExecuteSQL("CREATE TABLE \"t\" (id INTEGER PRIMARY KEY)");
        db.ExecuteSQL("ALTER TABLE \"t\" RENAME TO \"t 2\"");
        Assert.True(db.TryGetTable("t 2", out _));

        db.ExecuteSQL("DROP TABLE \"t 2\"");

        Assert.False(db.TryGetTable("t 2", out _));
    }

    [Fact]
    public void ExecuteSql_CreateIndexQuotedNames_CataloguesBareNamesAndDropsAnySpelling()
    {
        var db = Open(NewDirectory("index_quoted"));

        db.ExecuteSQL("CREATE TABLE \"t\" (\"id\" INTEGER PRIMARY KEY, \"col\" TEXT)");
        db.ExecuteSQL("CREATE INDEX \"ix_q\" ON \"t\" (\"col\")");

        // A reader resolving the index's column by name must see the table's own `col` (bare), not `"col"`.
        var rows = IndexRows(db, "t", "ix_q");
        var row = Assert.Single(rows);
        Assert.Equal("ix_q", row["index_name"]);
        Assert.Equal("col", row["column_name"]);

        // Quoted at CREATE, unquoted at DROP — and the reverse — resolve the same index.
        db.ExecuteSQL("DROP INDEX ix_q");
        Assert.Empty(IndexRows(db, "t", "ix_q"));

        db.ExecuteSQL("CREATE INDEX \"ix_m\" ON \"t\" (\"col\")");
        db.ExecuteSQL("DROP INDEX \"ix_m\"");
        Assert.Empty(IndexRows(db, "t", "ix_m"));

        db.ExecuteSQL("CREATE INDEX [ix_b] ON [t] ([col])");
        db.ExecuteSQL("DROP INDEX [ix_b]");
        Assert.Empty(IndexRows(db, "t", "ix_b"));
    }

    [Fact]
    public void ExecuteSql_CreateIndex_QuotedNameWithSpace_CataloguesAndDrops()
    {
        var db = Open(NewDirectory("index_space"));

        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, score INTEGER)");
        db.ExecuteSQL("CREATE INDEX \"my index\" ON \"t\" (\"score\")");

        var row = Assert.Single(IndexRows(db, "t", "my index"));
        Assert.Equal("my index", row["index_name"]);
        Assert.Equal("score", row["column_name"]);

        db.ExecuteSQL("DROP INDEX \"my index\"");
        Assert.Empty(IndexRows(db, "t", "my index"));

        // The bracketed spelling of the same name drops the next one.
        db.ExecuteSQL("CREATE INDEX \"my index\" ON t (score)");
        db.ExecuteSQL("DROP INDEX [my index]");
        Assert.Empty(IndexRows(db, "t", "my index"));
    }

    [Fact]
    public void ExecuteSql_CreateIndexComposite_QuotedColumns_CataloguesEachColumnBare()
    {
        var db = Open(NewDirectory("index_composite"));

        db.ExecuteSQL("CREATE TABLE t (a INTEGER, b TEXT, c INTEGER)");
        db.ExecuteSQL("INSERT INTO t (a, b, c) VALUES (1, 'x', 1)");
        db.ExecuteSQL("INSERT INTO t (a, b, c) VALUES (1, 'y', 2)");
        db.ExecuteSQL("CREATE INDEX \"ix_comp\" ON \"t\" (\"a\", \"b\")");

        var columns = IndexRows(db, "t", "ix_comp").Select(r => (string)r["column_name"]).ToArray();
        Assert.Equal(["a", "b"], columns);

        // A composite (non-unique) index must not reject two rows that share the first column.
        db.ExecuteSQL("INSERT INTO t (a, b, c) VALUES (1, 'z', 3)");
        Assert.Equal(3, db.ExecuteQuery("SELECT a FROM t").Count);

        db.ExecuteSQL("DROP INDEX \"ix_comp\"");
        Assert.Empty(IndexRows(db, "t", "ix_comp"));
    }

    [Fact]
    public void ExecuteSql_CreateUniqueIndexComposite_AllowsDuplicateFirstColumnValues()
    {
        var db = Open(NewDirectory("index_composite_unique"));

        db.ExecuteSQL("CREATE TABLE pairs (a INTEGER, b INTEGER)");
        db.ExecuteSQL("CREATE UNIQUE INDEX ux_pairs ON pairs(a, b)");
        db.ExecuteSQL("INSERT INTO pairs (a, b) VALUES (1, 1)");
        db.ExecuteSQL("INSERT INTO pairs (a, b) VALUES (1, 2)");

        // SQLite: a composite UNIQUE index allows a duplicate of the first column when the pair differs.
        Assert.Equal(2, db.ExecuteQuery("SELECT a FROM pairs").Count);
        Assert.Equal(["a", "b"], IndexRows(db, "pairs", "ux_pairs").Select(r => (string)r["column_name"]).ToArray());
    }

    private static System.Collections.Generic.List<System.Collections.Generic.Dictionary<string, object>> IndexRows(
        IDatabase db, string tableName, string indexName) =>
        db.ExecuteQuery($"SELECT index_name, column_name FROM information_schema.indexes WHERE table_name = '{tableName}'")
            .Where(r => string.Equals((string)r["index_name"], indexName, StringComparison.OrdinalIgnoreCase))
            .ToList();

    [Fact]
    public void ExecuteSql_ViewLifecycle_QuotedNames_CreatesAndDrops()
    {
        var db = Open(NewDirectory("view_quoted"));

        db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY)");
        db.ExecuteSQL("CREATE VIEW \"v one\" AS SELECT id FROM t");

        var rows = db.ExecuteQuery("SELECT table_name FROM information_schema.views WHERE table_name = 'v one'");
        Assert.Single(rows);

        db.ExecuteSQL("DROP VIEW \"v one\"");
        Assert.Empty(db.ExecuteQuery("SELECT table_name FROM information_schema.views WHERE table_name = 'v one'"));

        // Mixed quoting between CREATE and DROP resolves the same view; IF EXISTS on the gone view is silent.
        db.ExecuteSQL("CREATE VIEW \"v_two\" AS SELECT id FROM t");
        db.ExecuteSQL("DROP VIEW v_two");
        db.ExecuteSQL("DROP VIEW IF EXISTS \"v_two\"");
        Assert.Empty(db.ExecuteQuery("SELECT table_name FROM information_schema.views WHERE table_name = 'v_two'"));
    }

    [Fact]
    public void ExecuteSql_TriggerLifecycle_QuotedNames_CreatesAndDrops()
    {
        var db = Open(NewDirectory("trigger_quoted"));

        // The trigger registry is static (process-wide) and a registered trigger fires when ANY database in the
        // process inserts into a table of its name — so this test's table name is unique. With a generic `t` a
        // parallel test class inserting into its own `t` fired this trigger and failed on the missing `body` column
        // (the CI flake on PR #782's ubuntu leg: ParameterLiteralRoundTripTests against a foreign trigger on `t`).
        db.ExecuteSQL("CREATE TABLE \"trg_target\" (id INTEGER PRIMARY KEY, body TEXT)");
        db.ExecuteSQL("CREATE TRIGGER \"tr one\" BEFORE INSERT ON \"trg_target\" BEGIN UPDATE trg_target SET body = 'fired' WHERE id = 1 END");

        var rows = db.ExecuteQuery("SELECT trigger_name, event_object_table FROM information_schema.triggers WHERE trigger_name = 'tr one'");
        var row = Assert.Single(rows);
        Assert.Equal("tr one", row["trigger_name"]);
        Assert.Equal("trg_target", row["event_object_table"]);

        db.ExecuteSQL("DROP TRIGGER \"tr one\"");
        Assert.Empty(db.ExecuteQuery("SELECT trigger_name FROM information_schema.triggers WHERE trigger_name = 'tr one'"));

        // Unquoted CREATE, quoted DROP — and the reverse — name the same trigger.
        db.ExecuteSQL("CREATE TRIGGER tr_two BEFORE INSERT ON trg_target BEGIN UPDATE trg_target SET body = 'x' WHERE id = 1 END");
        db.ExecuteSQL("DROP TRIGGER \"tr_two\"");
        db.ExecuteSQL("CREATE TRIGGER \"tr_three\" BEFORE INSERT ON trg_target BEGIN UPDATE trg_target SET body = 'y' WHERE id = 1 END");
        db.ExecuteSQL("DROP TRIGGER tr_three");
        db.ExecuteSQL("DROP TRIGGER IF EXISTS \"tr_three\"");
    }

    [Fact]
    public void ExecuteSql_ProcedureLifecycle_QuotedNames_CreatesExecutesAndDrops()
    {
        var db = Open(NewDirectory("procedure_quoted"));

        db.ExecuteSQL("CREATE TABLE emp (id INTEGER PRIMARY KEY, salary INTEGER)");
        db.ExecuteSQL("INSERT INTO emp (id, salary) VALUES (1, 100)");
        db.ExecuteSQL("CREATE PROCEDURE \"p one\" @new_sal INTEGER BEGIN UPDATE emp SET salary = @new_sal WHERE id = 1 END");

        db.ExecuteSQL("EXEC \"p one\" @new_sal=200");
        Assert.Equal(200L, Convert.ToInt64(db.ExecuteQuery("SELECT salary FROM emp WHERE id = 1").Single()["salary"]));

        db.ExecuteSQL("DROP PROCEDURE \"p one\"");
        var error = Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL("EXEC \"p one\" @new_sal=300"));
        Assert.Contains("p one", error.Message, StringComparison.Ordinal);

        // Unquoted CREATE, quoted DROP — and the reverse — name the same procedure.
        db.ExecuteSQL("CREATE PROCEDURE p_two @new_sal INTEGER BEGIN UPDATE emp SET salary = @new_sal WHERE id = 1 END");
        db.ExecuteSQL("DROP PROCEDURE \"p_two\"");
        db.ExecuteSQL("CREATE PROCEDURE \"p_three\" @new_sal INTEGER BEGIN UPDATE emp SET salary = @new_sal WHERE id = 1 END");
        db.ExecuteSQL("DROP PROCEDURE p_three");
    }

    [Fact]
    public void ExecuteSql_VectorIndexLifecycle_QuotedNames_CreatesAndDrops()
    {
        var db = Open(NewDirectory("vector_quoted"));

        db.ExecuteSQL("CREATE TABLE \"documents\" (doc_id INTEGER PRIMARY KEY, embedding VECTOR(8))");
        db.ExecuteSQL("CREATE VECTOR INDEX \"vx one\" ON \"documents\" (\"embedding\") USING HNSW");

        var rows = IndexRows(db, "documents", "vx one");
        var row = Assert.Single(rows);
        Assert.Equal("vx one", row["index_name"]);
        Assert.Equal("embedding", row["column_name"]);

        db.ExecuteSQL("DROP VECTOR INDEX \"vx one\"");
        Assert.Empty(IndexRows(db, "documents", "vx one"));

        // Unquoted CREATE, quoted DROP — and the reverse — name the same vector index.
        db.ExecuteSQL("CREATE VECTOR INDEX vx_q ON documents (embedding) USING HNSW");
        db.ExecuteSQL("DROP VECTOR INDEX \"vx_q\"");
        db.ExecuteSQL("CREATE VECTOR INDEX \"vx_m\" ON documents (embedding) USING HNSW");
        db.ExecuteSQL("DROP VECTOR INDEX vx_m");
    }

    [Fact]
    public void ExecuteSql_DmlAndVacuumOnQuotedTableWithSpace_ResolvesTheTable()
    {
        var db = Open(NewDirectory("dml_space"));

        db.ExecuteSQL("CREATE TABLE \"my table\" (id INTEGER PRIMARY KEY, body TEXT)");
        db.ExecuteSQL("INSERT INTO \"my table\" (id, body) VALUES (1, 'a')");

        db.ExecuteSQL("UPDATE \"my table\" SET body = 'b' WHERE id = 1");
        Assert.Equal("b", db.ExecuteQuery("SELECT body FROM \"my table\"").Single()["body"]);

        db.ExecuteSQL("VACUUM \"my table\"");

        db.ExecuteSQL("DELETE FROM [my table] WHERE id = 1");
        Assert.Empty(db.ExecuteQuery("SELECT body FROM [my table]"));
    }

    [Fact]
    public void ExecuteSql_SingleFile_QuotedNamesWithSpace_DdlResolvesTheBareName()
    {
        var path = Path.Combine(NewDirectory("single_file"), "single.scdb");
        var db = _factory.CreateWithOptions(path, "pw", DatabaseOptions.CreateSingleFileDefault());
        _opened.Add(db);

        db.ExecuteSQL("CREATE TABLE \"my table\" (id INTEGER PRIMARY KEY, score INTEGER)");
        db.ExecuteSQL("INSERT INTO \"my table\" (id, score) VALUES (1, 10)");
        Assert.True(db.TryGetTable("my table", out _));
        Assert.Single(db.ExecuteQuery("SELECT score FROM \"my table\""));

        db.ExecuteSQL("CREATE INDEX \"my index\" ON \"my table\" (\"score\")");
        db.ExecuteSQL("DROP INDEX [my index]"); // drops the index CREATE INDEX "my index" registered
        Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL("DROP INDEX \"my index\""));

        db.ExecuteSQL("ALTER TABLE \"my table\" ADD COLUMN \"extra col\" TEXT");
        db.ExecuteSQL("ALTER TABLE \"my table\" RENAME COLUMN \"extra col\" TO \"renamed col\"");
        db.ExecuteSQL("ALTER TABLE \"my table\" DROP COLUMN \"renamed col\"");
        db.ExecuteSQL("ALTER TABLE \"my table\" RENAME TO \"renamed table\"");
        Assert.True(db.TryGetTable("renamed table", out _));

        db.ExecuteSQL("DROP TABLE IF EXISTS \"renamed table\"");
        Assert.False(db.TryGetTable("renamed table", out _));
        db.ExecuteSQL("CREATE TABLE \"my table\" (id INTEGER)"); // proves the drop really removed it
    }

    private string NewDirectory(string name)
    {
        var dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private IDatabase Open(string dir)
    {
        var db = _factory.Create(dir, "pw", isReadOnly: false, config: new DatabaseConfig { NoEncryptMode = true });
        _opened.Add(db);
        return db;
    }
}
