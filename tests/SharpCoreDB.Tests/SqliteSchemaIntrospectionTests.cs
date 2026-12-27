// <copyright file="SqliteSchemaIntrospectionTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Data.Provider;
using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// SQLite's schema tables against SQLite 3.53's own answers, on both storages: <c>sqlite_master</c> / <c>sqlite_schema</c>
/// read by any SELECT, each table's CREATE TABLE text as SQLite stores it (kept by ALTER TABLE and across a reopen),
/// <c>PRAGMA table_info</c> as the CREATE text declares it (views included), <c>index_list</c>, <c>index_info</c>,
/// <c>foreign_key_list</c>, and the table-valued forms, a correlated argument
/// (<c>JOIN pragma_table_info(m.name)</c>) included.
/// </summary>
public sealed class SqliteSchemaIntrospectionTests : IDisposable
{
    private static readonly string[] Wide =
    [
        "CREATE TABLE t(id INTEGER PRIMARY KEY, name TEXT NOT NULL, score REAL DEFAULT 1.5, note TEXT DEFAULT 'x', b BLOB)",
    ];

    private static readonly string[] Keyed =
    [
        "CREATE TABLE t(id INTEGER PRIMARY KEY, name TEXT NOT NULL, score REAL DEFAULT 1.5)",
    ];

    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public SqliteSchemaIntrospectionTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_Schema_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_Schema_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    /// <summary>A script: its setup, the statement under test, and either SQLite's rows or SQLite's error.</summary>
    private sealed record Script(string[] Statements, string Statement, string[]? Expected, string? Error);

    private static readonly Script[] Scripts =
    [
        new([.. Wide], "PRAGMA table_info(t)", ["0|id|INTEGER|0|NULL|1", "1|name|TEXT|1|NULL|0", "2|score|REAL|0|1.5|0", "3|note|TEXT|0|'x'|0", "4|b|BLOB|0|NULL|0"], null),
        new([.. Wide], "PRAGMA table_info('t')", ["0|id|INTEGER|0|NULL|1", "1|name|TEXT|1|NULL|0", "2|score|REAL|0|1.5|0", "3|note|TEXT|0|'x'|0", "4|b|BLOB|0|NULL|0"], null),
        new([.. Wide], "SELECT * FROM pragma_table_info('t')", ["0|id|INTEGER|0|NULL|1", "1|name|TEXT|1|NULL|0", "2|score|REAL|0|1.5|0", "3|note|TEXT|0|'x'|0", "4|b|BLOB|0|NULL|0"], null),
        new([.. Wide], "SELECT name, type FROM pragma_table_info('t')", ["id|INTEGER", "name|TEXT", "score|REAL", "note|TEXT", "b|BLOB"], null),
        new([.. Wide], "SELECT name FROM pragma_table_info('t') WHERE pk = 1", ["id"], null),
        new([.. Wide], "SELECT name FROM pragma_table_info('t') WHERE \"notnull\" = 1", ["name"], null),
        new([.. Wide], "SELECT name, dflt_value FROM pragma_table_info('t') WHERE dflt_value IS NOT NULL", ["score|1.5", "note|'x'"], null),
        new([.. Wide], "SELECT count(*) FROM pragma_table_info('t')", ["5"], null),
        new([.. Wide], "SELECT cid, name FROM pragma_table_info('t') ORDER BY name", ["4|b", "0|id", "1|name", "3|note", "2|score"], null),
        new([.. Wide], "SELECT group_concat(name, ',') FROM pragma_table_info('t')", ["id,name,score,note,b"], null),
        new(["CREATE TABLE k(a INTEGER, b TEXT, c INTEGER, PRIMARY KEY (a, b))"], "PRAGMA table_info(k)", ["0|a|INTEGER|0|NULL|1", "1|b|TEXT|0|NULL|2", "2|c|INTEGER|0|NULL|0"], null),
        new(["CREATE TABLE k(a INTEGER, b TEXT, c INTEGER, PRIMARY KEY (a, b))"], "SELECT name, pk FROM pragma_table_info('k')", ["a|1", "b|2", "c|0"], null),
        new(["CREATE TABLE k(a INTEGER, b TEXT, c INTEGER, PRIMARY KEY (a, b))"], "SELECT name FROM pragma_table_info('k') WHERE pk > 0 ORDER BY pk", ["a", "b"], null),
        new(["CREATE TABLE n(x INTEGER, y TEXT)"], "PRAGMA table_info(n)", ["0|x|INTEGER|0|NULL|0", "1|y|TEXT|0|NULL|0"], null),
        new(["CREATE TABLE n(x INTEGER, y TEXT)"], "SELECT * FROM pragma_table_info('n')", ["0|x|INTEGER|0|NULL|0", "1|y|TEXT|0|NULL|0"], null),
        new([.. Wide], "SELECT * FROM pragma_table_info('missing')", [], null),
        new([.. Wide], "PRAGMA table_info(missing)", [], null),
        new([.. Wide], "SELECT p.name FROM pragma_table_info('t') AS p WHERE p.type = 'TEXT'", ["name", "note"], null),
        new([.. Wide], "SELECT name FROM pragma_table_info('t') LIMIT 2", ["id", "name"], null),
        new([.. Wide], "SELECT name FROM pragma_table_info('t') WHERE name LIKE 'n%'", ["name", "note"], null),
        new([.. Wide], "SELECT * FROM pragma_table_info('T')", ["0|id|INTEGER|0|NULL|1", "1|name|TEXT|1|NULL|0", "2|score|REAL|0|1.5|0", "3|note|TEXT|0|'x'|0", "4|b|BLOB|0|NULL|0"], null),
        new([.. Wide, "CREATE VIEW v AS SELECT id, name FROM t"], "PRAGMA table_info(v)", ["0|id|INTEGER|0|NULL|0", "1|name|TEXT|0|NULL|0"], null),
        new([.. Wide, "CREATE VIEW v AS SELECT id, name FROM t"], "SELECT name FROM pragma_table_info('v')", ["id", "name"], null),
        new([.. Wide, "ALTER TABLE t ADD COLUMN extra INTEGER DEFAULT 7"], "PRAGMA table_info(t)", ["0|id|INTEGER|0|NULL|1", "1|name|TEXT|1|NULL|0", "2|score|REAL|0|1.5|0", "3|note|TEXT|0|'x'|0", "4|b|BLOB|0|NULL|0", "5|extra|INTEGER|0|7|0"], null),
        new([.. Wide, "ALTER TABLE t RENAME COLUMN note TO memo"], "SELECT name FROM pragma_table_info('t')", ["id", "name", "score", "memo", "b"], null),
        new([.. Wide, "ALTER TABLE t DROP COLUMN b"], "SELECT name FROM pragma_table_info('t')", ["id", "name", "score", "note"], null),
        new(["CREATE TABLE d(a INTEGER DEFAULT (1 + 2), b TEXT DEFAULT CURRENT_TIMESTAMP, c INTEGER DEFAULT -5, e TEXT DEFAULT NULL)"], "PRAGMA table_info(d)", ["0|a|INTEGER|0|1 + 2|0", "1|b|TEXT|0|CURRENT_TIMESTAMP|0", "2|c|INTEGER|0|-5|0", "3|e|TEXT|0|NULL|0"], null),
        new(["CREATE TABLE u(a INTEGER UNIQUE, b TEXT)"], "PRAGMA table_info(u)", ["0|a|INTEGER|0|NULL|0", "1|b|TEXT|0|NULL|0"], null),
        new(["CREATE TABLE ty(a INT, b VARCHAR(20), c DECIMAL(10,2), d BOOLEAN, e DATETIME, f)"], "PRAGMA table_info(ty)", ["0|a|INT|0|NULL|0", "1|b|VARCHAR(20)|0|NULL|0", "2|c|DECIMAL(10,2)|0|NULL|0", "3|d|BOOLEAN|0|NULL|0", "4|e|DATETIME|0|NULL|0", "5|f||0|NULL|0"], null),
        new([.. Wide], "SELECT type, name, tbl_name FROM sqlite_master", ["table|t|t"], null),
        new([.. Wide], "SELECT sql FROM sqlite_master WHERE name = 't'", ["CREATE TABLE t(id INTEGER PRIMARY KEY, name TEXT NOT NULL, score REAL DEFAULT 1.5, note TEXT DEFAULT 'x', b BLOB)"], null),
        new([.. Wide], "SELECT name FROM sqlite_master WHERE type = 'table'", ["t"], null),
        new([.. Wide, "CREATE INDEX ix ON t(name)"], "SELECT type, name, tbl_name FROM sqlite_master ORDER BY name", ["index|ix|t", "table|t|t"], null),
        new([.. Wide, "CREATE INDEX ix ON t(name)"], "SELECT sql FROM sqlite_master WHERE name = 'ix'", ["CREATE INDEX ix ON t(name)"], null),
        new([.. Wide, "CREATE UNIQUE INDEX ux ON t(name, score)"], "SELECT sql FROM sqlite_master WHERE type = 'index'", ["CREATE UNIQUE INDEX ux ON t(name, score)"], null),
        new([.. Wide, "CREATE VIEW v AS SELECT id, name FROM t"], "SELECT type, name, sql FROM sqlite_master WHERE type = 'view'", ["view|v|CREATE VIEW v AS SELECT id, name FROM t"], null),
        new([.. Wide], "SELECT count(*) FROM sqlite_master", ["1"], null),
        new([.. Wide], "SELECT name FROM sqlite_schema WHERE type = 'table'", ["t"], null),
        new([.. Wide], "PRAGMA index_list(t)", [], null),
        new([.. Wide, "CREATE INDEX ix ON t(name)"], "PRAGMA index_list(t)", ["0|ix|0|c|0"], null),
        new([.. Wide, "CREATE INDEX ix ON t(name)"], "PRAGMA index_info(ix)", ["0|1|name"], null),
        new([.. Wide, "CREATE INDEX ix ON t(name)"], "SELECT * FROM pragma_index_list('t')", ["0|ix|0|c|0"], null),
        new([.. Wide, "CREATE INDEX ix ON t(name, score)"], "SELECT name FROM pragma_index_info('ix')", ["name", "score"], null),
        new([.. Wide], "SELECT m.name, p.name FROM sqlite_master AS m JOIN pragma_table_info(m.name) AS p WHERE m.type = 'table' ORDER BY p.cid", ["t|id", "t|name", "t|score", "t|note", "t|b"], null),
        new([.. Wide, "CREATE TABLE n(x INTEGER, y TEXT)"], "SELECT m.name, p.name FROM sqlite_master m, pragma_table_info(m.name) p ORDER BY m.name, p.cid", ["n|x", "n|y", "t|id", "t|name", "t|score", "t|note", "t|b"], null),
        new([.. Wide], "PRAGMA foreign_key_list(t)", [], null),
        new(["CREATE TABLE pa(id INTEGER PRIMARY KEY)", "CREATE TABLE ch(id INTEGER, pid INTEGER REFERENCES pa(id))"], "PRAGMA foreign_key_list(ch)", ["0|0|pa|pid|id|NO ACTION|NO ACTION|NONE"], null),
        new([.. Keyed, "SELECT name FROM sqlite_master", "CREATE TABLE u(a INT)"], "SELECT name FROM sqlite_master ORDER BY name", ["t", "u"], null),
        new([.. Keyed, "SELECT name FROM pragma_table_info('t')", "ALTER TABLE t ADD COLUMN extra TEXT"], "SELECT name FROM pragma_table_info('t')", ["id", "name", "score", "extra"], null),
        new([.. Keyed, "PRAGMA table_info(t)", "ALTER TABLE t ADD COLUMN extra TEXT"], "PRAGMA table_info(t)", ["0|id|INTEGER|0|NULL|1", "1|name|TEXT|1|NULL|0", "2|score|REAL|0|1.5|0", "3|extra|TEXT|0|NULL|0"], null),
        new([.. Keyed, "ALTER TABLE t ADD COLUMN extra TEXT DEFAULT 'q'"], "SELECT sql FROM sqlite_master WHERE name = 't'", ["CREATE TABLE t(id INTEGER PRIMARY KEY, name TEXT NOT NULL, score REAL DEFAULT 1.5, extra TEXT DEFAULT 'q')"], null),
        new([.. Keyed, "ALTER TABLE t RENAME COLUMN score TO pts"], "SELECT sql FROM sqlite_master WHERE name = 't'", ["CREATE TABLE t(id INTEGER PRIMARY KEY, name TEXT NOT NULL, pts REAL DEFAULT 1.5)"], null),
        new([.. Keyed, "ALTER TABLE t RENAME COLUMN score TO pts"], "PRAGMA table_info(t)", ["0|id|INTEGER|0|NULL|1", "1|name|TEXT|1|NULL|0", "2|pts|REAL|0|1.5|0"], null),
        new([.. Keyed, "ALTER TABLE t DROP COLUMN score"], "SELECT sql FROM sqlite_master WHERE name = 't'", ["CREATE TABLE t(id INTEGER PRIMARY KEY, name TEXT NOT NULL)"], null),
        new([.. Keyed, "ALTER TABLE t RENAME TO t2"], "SELECT name, sql FROM sqlite_master", ["t2|CREATE TABLE \"t2\"(id INTEGER PRIMARY KEY, name TEXT NOT NULL, score REAL DEFAULT 1.5)"], null),
        new([.. Keyed, "ALTER TABLE t RENAME TO t2"], "PRAGMA table_info(t2)", ["0|id|INTEGER|0|NULL|1", "1|name|TEXT|1|NULL|0", "2|score|REAL|0|1.5|0"], null),
        new([.. Keyed, "DROP TABLE t"], "SELECT count(*) FROM sqlite_master", ["0"], null),
        new([.. Keyed, "CREATE TABLE u(a INT)", "DROP TABLE u"], "SELECT name FROM sqlite_master", ["t"], null),
        new(["CREATE TABLE IF NOT EXISTS t(a INT)"], "SELECT sql FROM sqlite_master", ["CREATE TABLE t(a INT)"], null),
        new(["create table t ( a int , b text )"], "SELECT sql FROM sqlite_master", ["CREATE TABLE t ( a int , b text )"], null),
        new(["CREATE TABLE t(a INT, b TEXT)", "CREATE TABLE c AS SELECT a, b FROM t"], "SELECT name FROM pragma_table_info('c')", ["a", "b"], null),
        new([.. Keyed], "SELECT type, count(*) FROM sqlite_master GROUP BY type", ["table|1"], null),
        new([.. Keyed, "CREATE INDEX ix ON t(name)"], "SELECT type, count(*) FROM sqlite_master GROUP BY type ORDER BY type", ["index|1", "table|1"], null),
        new([.. Keyed], "SELECT name FROM main.sqlite_master", ["t"], null),
        new([.. Keyed], "SELECT name FROM sqlite_master WHERE name LIKE 't%'", ["t"], null),
        new([.. Keyed], "SELECT name FROM sqlite_master WHERE type IN ('table', 'view') AND name NOT LIKE 'sqlite_%'", ["t"], null),
        new([.. Keyed], "SELECT m.name FROM sqlite_master AS m WHERE m.type = 'table'", ["t"], null),
        new([.. Keyed], "SELECT sql LIKE '%NOT NULL%' FROM sqlite_master WHERE name = 't'", ["1"], null),
        new([.. Keyed], "SELECT name FROM sqlite_master WHERE sql LIKE '%score%'", ["t"], null),
        new([.. Keyed], "SELECT tbl_name FROM sqlite_schema WHERE type = 'table'", ["t"], null),
        new([.. Keyed], "SELECT (SELECT count(*) FROM sqlite_master) AS n", ["1"], null),
        new([.. Keyed], "SELECT name FROM sqlite_master WHERE type = 'table' AND name = 't'", ["t"], null),
        new([.. Keyed], "SELECT EXISTS (SELECT 1 FROM sqlite_master WHERE name = 't')", ["1"], null),
        new([.. Keyed, "CREATE TABLE u(a INT, b TEXT)"], "SELECT m.name, count(p.name) FROM sqlite_master m JOIN pragma_table_info(m.name) p GROUP BY m.name ORDER BY m.name", ["t|3", "u|2"], null),
        new([.. Keyed, "CREATE TABLE u(a INT, b TEXT)"], "SELECT m.name, p.name, p.type FROM sqlite_master m JOIN pragma_table_info(m.name) p ON p.pk = 1 ORDER BY m.name", ["t|id|INTEGER"], null),
        new([.. Keyed, "CREATE TABLE u(a INT, b TEXT)"], "SELECT m.name, p.name FROM sqlite_master AS m, pragma_table_info(m.name) AS p WHERE p.type = 'TEXT' ORDER BY 1, 2", ["t|name", "u|b"], null),
        new([.. Keyed, "CREATE INDEX ix ON t(name)", "CREATE TABLE u(a INT UNIQUE)"], "SELECT m.name, i.name FROM sqlite_master m JOIN pragma_index_list(m.name) i WHERE m.type = 'table' ORDER BY 1, 2", ["t|ix", "u|sqlite_autoindex_u_1"], null),
        new([.. Keyed, "CREATE INDEX ix ON t(name, score)"], "SELECT i.name, c.name FROM pragma_index_list('t') AS i JOIN pragma_index_info(i.name) AS c ORDER BY 1, c.seqno", ["ix|name", "ix|score"], null),
        new([.. Keyed], "SELECT m.name, (SELECT count(*) FROM pragma_table_info(m.name)) FROM sqlite_master m", ["t|3"], null),
        new(["CREATE TABLE pa(id INTEGER PRIMARY KEY)", "CREATE TABLE ch(id INTEGER, pid INTEGER REFERENCES pa(id))"], "SELECT m.name, f.\"table\" FROM sqlite_master m JOIN pragma_foreign_key_list(m.name) f", ["ch|pa"], null),
        new(["CREATE TABLE pa(id INTEGER PRIMARY KEY)", "CREATE TABLE ch(id INTEGER, pid INTEGER REFERENCES pa(id) ON DELETE CASCADE)"], "SELECT * FROM pragma_foreign_key_list('ch')", ["0|0|pa|pid|id|NO ACTION|CASCADE|NONE"], null),
        new(["CREATE TABLE t(a TEXT PRIMARY KEY, b UNIQUE, c, UNIQUE(b, c))", "CREATE INDEX ix ON t(c)"], "PRAGMA index_list(t)", ["0|ix|0|c|0", "1|sqlite_autoindex_t_3|1|u|0", "2|sqlite_autoindex_t_2|1|u|0", "3|sqlite_autoindex_t_1|1|pk|0"], null),
        new(["CREATE TABLE t(a TEXT PRIMARY KEY, b UNIQUE, c, UNIQUE(b, c))"], "SELECT type, name, tbl_name, sql FROM sqlite_master", ["table|t|t|CREATE TABLE t(a TEXT PRIMARY KEY, b UNIQUE, c, UNIQUE(b, c))", "index|sqlite_autoindex_t_1|t|NULL", "index|sqlite_autoindex_t_2|t|NULL", "index|sqlite_autoindex_t_3|t|NULL"], null),
        new(["CREATE TABLE t(a TEXT PRIMARY KEY, b UNIQUE, c, UNIQUE(b, c))"], "PRAGMA index_info(sqlite_autoindex_t_3)", ["0|1|b", "1|2|c"], null),
        new(["CREATE TABLE t(a INT, b TEXT)", "CREATE INDEX ix ON t(b, a)"], "PRAGMA index_info(ix)", ["0|1|b", "1|0|a"], null),
        new(["CREATE TABLE t(a INT, b TEXT)", "CREATE UNIQUE INDEX ux ON t(b)"], "PRAGMA index_list(t)", ["0|ux|1|c|0"], null),
        // A filtered index (CREATE INDEX … WHERE) has no row here: since issue #936 its filter is recorded and a filtered
        // UNIQUE index constrains only the rows its predicate selects, but the engine's index still holds every row —
        // so partial stays 0, truthfully. Pinned by FilteredIndexTests.

        new(["CREATE TABLE t(a INT, b TEXT)"], "PRAGMA index_info(nope)", [], null),
        new(["CREATE TABLE t(a INT, b TEXT)"], "PRAGMA index_list(nope)", [], null),
        new(["CREATE TABLE t(a INT, b TEXT)", "CREATE VIEW v AS SELECT a AS x, b, a + 1 AS y FROM t"], "PRAGMA table_info(v)", ["0|x|INT|0|NULL|0", "1|b|TEXT|0|NULL|0", "2|y||0|NULL|0"], null),
        new(["CREATE TABLE t(a INT, b TEXT)", "CREATE VIEW v AS SELECT * FROM t"], "PRAGMA table_info(v)", ["0|a|INT|0|NULL|0", "1|b|TEXT|0|NULL|0"], null),
        new(["CREATE TABLE t(a INT, b TEXT)", "CREATE VIEW v(p, q) AS SELECT a, b FROM t"], "PRAGMA table_info(v)", ["0|p|INT|0|NULL|0", "1|q|TEXT|0|NULL|0"], null),
        new(["CREATE TABLE t(a INT, b TEXT)", "CREATE VIEW v AS SELECT a, b FROM t"], "SELECT type, name, tbl_name, sql FROM sqlite_master ORDER BY type", ["table|t|t|CREATE TABLE t(a INT, b TEXT)", "view|v|v|CREATE VIEW v AS SELECT a, b FROM t"], null),
        new(["CREATE TABLE t(a INTEGER NOT NULL PRIMARY KEY, b TEXT DEFAULT (lower('X')), c REAL DEFAULT 1e3, e INT DEFAULT +4, g DEFAULT TRUE)"], "PRAGMA table_info(t)", ["0|a|INTEGER|1|NULL|1", "1|b|TEXT|0|lower('X')|0", "2|c|REAL|0|1e3|0", "3|e|INT|0|+4|0", "4|g||0|TRUE|0"], null),
        new(["CREATE TABLE t(a INT, b TEXT, PRIMARY KEY (b, a))"], "PRAGMA table_info(t)", ["0|a|INT|0|NULL|2", "1|b|TEXT|0|NULL|1"], null),
        new(["CREATE TABLE t(a INT PRIMARY KEY, b TEXT)"], "PRAGMA index_list(t)", ["0|sqlite_autoindex_t_1|1|pk|0"], null),
        new(["CREATE TABLE t(a INTEGER PRIMARY KEY AUTOINCREMENT, b TEXT)"], "PRAGMA table_info(t)", ["0|a|INTEGER|0|NULL|1", "1|b|TEXT|0|NULL|0"], null),
        new(["CREATE TABLE t(a INT, b TEXT CHECK (b <> ''), UNIQUE (a, b))", "ALTER TABLE t RENAME COLUMN b TO bb"], "SELECT sql FROM sqlite_master WHERE name = 't'", ["CREATE TABLE t(a INT, bb TEXT CHECK (bb <> ''), UNIQUE (a, bb))"], null),
        new(["CREATE TABLE t(a INT, b TEXT, c REAL)", "ALTER TABLE t DROP COLUMN a"], "PRAGMA table_info(t)", ["0|b|TEXT|0|NULL|0", "1|c|REAL|0|NULL|0"], null),
        new([.. Keyed], "PRAGMA table_info = t", ["0|id|INTEGER|0|NULL|1", "1|name|TEXT|1|NULL|0", "2|score|REAL|0|1.5|0"], null),
        new([.. Keyed], "PRAGMA main.table_info(t)", ["0|id|INTEGER|0|NULL|1", "1|name|TEXT|1|NULL|0", "2|score|REAL|0|1.5|0"], null),
        new([.. Keyed], "SELECT * FROM pragma_table_info('t') WHERE name = 'score'", ["2|score|REAL|0|1.5|0"], null),
    ];

    public static TheoryData<bool, int> Cases()
    {
        var data = new TheoryData<bool, int>();
        foreach (var singleFile in new[] { false, true })
        {
            for (int i = 0; i < Scripts.Length; i++)
            {
                data.Add(singleFile, i);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Script_AgainstSqlite_AnswersAsSqliteDoes(bool singleFile, int index)
    {
        var script = Scripts[index];
        var db = Open(singleFile);
        try
        {
            foreach (var statement in script.Statements)
            {
                db.ExecuteSQL(statement);
            }

            Assert.Equal(script.Expected!, Rows(db, script.Statement));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateText_AfterAlterAndReopen_IsKeptAsSqliteKeepsIt(bool singleFile)
    {
        // Expected values: SQLite 3.53 on the same statements.
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE t(a INT PRIMARY KEY, b VARCHAR(20) NOT NULL DEFAULT 'q')");
            db.ExecuteSQL("CREATE INDEX ix ON t(b)");
            db.ExecuteSQL("ALTER TABLE t ADD COLUMN c REAL DEFAULT 2.5");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        db = Open(singleFile);
        try
        {
            Assert.Equal(
                [
                    "table|t|t|CREATE TABLE t(a INT PRIMARY KEY, b VARCHAR(20) NOT NULL DEFAULT 'q', c REAL DEFAULT 2.5)",
                    "index|sqlite_autoindex_t_1|t|NULL",
                    "index|ix|t|CREATE INDEX ix ON t(b)",
                ],
                Rows(db, "SELECT type, name, tbl_name, sql FROM sqlite_master"));
            Assert.Equal(
                ["0|a|INT|0|NULL|1", "1|b|VARCHAR(20)|1|'q'|0", "2|c|REAL|0|2.5|0"],
                Rows(db, "PRAGMA table_info(t)"));
            Assert.Equal(
                ["0|ix|0|c|0", "1|sqlite_autoindex_t_1|1|pk|0"],
                Rows(db, "PRAGMA index_list(t)"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CreateText_AfterRenameAndReopen_NamesTheNewTable(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE t(a INT PRIMARY KEY, b TEXT DEFAULT 'q')");
            db.ExecuteSQL("ALTER TABLE t RENAME TO u");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        db = Open(singleFile);
        try
        {
            Assert.Equal(
                ["CREATE TABLE \"u\"(a INT PRIMARY KEY, b TEXT DEFAULT 'q')"],
                Rows(db, "SELECT sql FROM sqlite_master WHERE type = 'table'"));
            Assert.Equal(["0|a|INT|0|NULL|1", "1|b|TEXT|0|'q'|0"], Rows(db, "PRAGMA table_info(u)"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SqliteMaster_ThroughAdoNet_ReturnsTheColumnsTheQueryNames(bool singleFile)
    {
        var path = singleFile ? _scdbPath : _dirPath;
        using var connection = new SharpCoreDBConnection($"Data Source={path};Password=pw");
        connection.Open();
        using (var create = connection.CreateCommand())
        {
            create.CommandText = "CREATE TABLE t(a INTEGER PRIMARY KEY, b TEXT)";
            create.ExecuteNonQuery();
        }

        using var query = connection.CreateCommand();
        query.CommandText = "SELECT type, name, tbl_name, sql FROM sqlite_master WHERE type = 'table'";
        using var reader = query.ExecuteReader();

        // The provider answered every sqlite_master query with name and type alone (type 'TABLE'), whatever it selected.
        Assert.Equal(4, reader.FieldCount);
        Assert.True(reader.Read());
        Assert.Equal("table", reader.GetString(0));
        Assert.Equal("t", reader.GetString(1));
        Assert.Equal("t", reader.GetString(2));
        Assert.Equal("CREATE TABLE t(a INTEGER PRIMARY KEY, b TEXT)", reader.GetString(3));
        Assert.False(reader.Read());
    }

    private static List<string> Rows(IDatabase db, string sql) =>
        [.. db.ExecuteQuery(sql).Select(static r => string.Join("|", r.Values.Select(Text)))];

    private static string Text(object? value) => value switch
    {
        null or DBNull => "NULL",
        bool b => b ? "1" : "0",
        byte[] => "BLOB",
        double d when d == Math.Floor(d) && Math.Abs(d) < 9e18 => ((long)d).ToString(CultureInfo.InvariantCulture),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
    };

    private IDatabase Open(bool singleFile) => _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
}
