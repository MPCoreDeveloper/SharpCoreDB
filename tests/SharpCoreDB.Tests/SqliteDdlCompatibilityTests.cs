// <copyright file="SqliteDdlCompatibilityTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// Table definitions SQLite accepts, against SQLite 3.53's own answers (foreign keys on), on both storages: quoted
/// column names with spaces, commas or parentheses in CREATE TABLE; <c>ALTER TABLE t ADD c …</c> without the COLUMN
/// keyword, with no type, and refused for a name already in use; and composite foreign keys —
/// <c>FOREIGN KEY (x, y) REFERENCES p (a, b)</c> — checked on INSERT and UPDATE and applied on DELETE and UPDATE of the
/// parent (CASCADE, SET NULL, refusal). Also an UPDATE that sets a column before the last one to NULL on a table without
/// a primary key, which wrote over the next column.
/// </summary>
public sealed class SqliteDdlCompatibilityTests : IDisposable
{
    private static readonly string[] Composite =
    [
        "CREATE TABLE pa(a INT, b INT, PRIMARY KEY (a, b))",
        "CREATE TABLE ch(x INT, y INT, FOREIGN KEY (x, y) REFERENCES pa(a, b))",
    ];

    private static readonly string[] Pair =
    [
        "CREATE TABLE t(a INT, b TEXT)",
    ];

    private static readonly string[] Spaced =
    [
        "CREATE TABLE t(\"a b\" INT, c TEXT)",
    ];

    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public SqliteDdlCompatibilityTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_Ddl_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_Ddl_Scdb_{Guid.NewGuid():N}.scdb");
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
        new([.. Spaced, "INSERT INTO t VALUES (1, 'x')"], "SELECT * FROM t", ["1|x"], null),
        new([.. Spaced, "INSERT INTO t VALUES (1, 'x')"], "SELECT \"a b\", c FROM t", ["1|x"], null),
        new([.. Spaced, "INSERT INTO t (\"a b\", c) VALUES (2, 'y')"], "SELECT \"a b\" FROM t WHERE c = 'y'", ["2"], null),
        new(["CREATE TABLE t([a b] INT, `c d` TEXT)", "INSERT INTO t VALUES (1, 'x')"], "SELECT [a b], `c d` FROM t", ["1|x"], null),
        new(["CREATE TABLE t(\"a,b\" INT, c TEXT)", "INSERT INTO t VALUES (1, 'x')"], "SELECT \"a,b\" FROM t", ["1"], null),
        new(["CREATE TABLE t(\"a(b)\" INT, c TEXT)", "INSERT INTO t VALUES (1, 'x')"], "SELECT \"a(b)\", c FROM t", ["1|x"], null),
        new(["CREATE TABLE \"my t\"(\"a b\" INT PRIMARY KEY, \"c d\" TEXT NOT NULL DEFAULT 'z')", "INSERT INTO \"my t\" (\"a b\") VALUES (5)"], "SELECT * FROM \"my t\"", ["5|z"], null),
        new([.. Spaced, "INSERT INTO t VALUES (1, 'x')", "UPDATE t SET \"a b\" = 9"], "SELECT \"a b\" FROM t", ["9"], null),
        new([.. Spaced, "CREATE INDEX ix ON t(\"a b\")", "INSERT INTO t VALUES (1, 'x')"], "SELECT c FROM t WHERE \"a b\" = 1", ["x"], null),
        new(["CREATE TABLE t(\"a b\" INT UNIQUE, c TEXT)", "INSERT INTO t VALUES (1, 'x')", "INSERT INTO t VALUES (1, 'y')"], "SELECT count(*) FROM t", null, "UNIQUE constraint failed: t.a b"),
        new([.. Pair, "ALTER TABLE t ADD c INTEGER", "INSERT INTO t VALUES (1, 'x', 3)"], "SELECT * FROM t", ["1|x|3"], null),
        new([.. Pair, "INSERT INTO t VALUES (1, 'x')", "ALTER TABLE t ADD c INTEGER NOT NULL DEFAULT 0"], "SELECT * FROM t", ["1|x|0"], null),
        new([.. Pair, "ALTER TABLE t ADD \"c d\" TEXT DEFAULT 'q'", "INSERT INTO t (a) VALUES (1)"], "SELECT * FROM t", ["1|NULL|q"], null),
        new([.. Pair, "ALTER TABLE t ADD COLUMN c INTEGER", "ALTER TABLE t ADD d REAL"], "SELECT name FROM pragma_table_info('t')", ["a", "b", "c", "d"], null),
        new([.. Pair, "ALTER TABLE t ADD b INTEGER"], "SELECT 1", null, "duplicate column name: b"),
        new([.. Pair, "ALTER TABLE t ADD COLUMN b INTEGER"], "SELECT 1", null, "duplicate column name: b"),
        new([.. Pair, "ALTER TABLE t ADD COLUMN B INTEGER"], "SELECT 1", null, "duplicate column name: B"),
        new([.. Pair, "ALTER TABLE t ADD CHECK(a > 0)", "INSERT INTO t VALUES (-1, 'x')"], "SELECT count(*) FROM t", null, "CHECK constraint failed: a > 0"),
        new([.. Pair, "ALTER TABLE t ADD CONSTRAINT ck CHECK (a > 0)", "INSERT INTO t VALUES (-1, 'x')"], "SELECT count(*) FROM t", null, "CHECK constraint failed: ck"),
        new([.. Pair, "ALTER TABLE t ADD unique_id INT", "INSERT INTO t VALUES (1, 'x', 4)"], "SELECT unique_id FROM t", ["4"], null),
        new([.. Pair, "ALTER TABLE t ADD [c d] TEXT", "INSERT INTO t VALUES (1, 'x', 'y')"], "SELECT [c d] FROM t", ["y"], null),
        new([.. Pair, "ALTER TABLE t ADD c", "INSERT INTO t (a, b) VALUES (1, 'x')"], "SELECT a, b, c FROM t", ["1|x|NULL"], null),
        new([.. Composite, "INSERT INTO pa VALUES (1, 2)", "INSERT INTO ch VALUES (1, 2)"], "SELECT * FROM ch", ["1|2"], null),
        new([.. Composite, "INSERT INTO pa VALUES (1, 2)", "INSERT INTO ch VALUES (1, 3)"], "SELECT count(*) FROM ch", null, "FOREIGN KEY constraint failed"),
        new([.. Composite, "INSERT INTO pa VALUES (1, 2)", "INSERT INTO ch VALUES (2, 1)"], "SELECT count(*) FROM ch", null, "FOREIGN KEY constraint failed"),
        new([.. Composite, "INSERT INTO pa VALUES (1, 2)", "INSERT INTO ch VALUES (NULL, 7)"], "SELECT count(*) FROM ch", ["1"], null),
        new([.. Composite, "INSERT INTO pa VALUES (1, 2)", "INSERT INTO ch VALUES (1, NULL)"], "SELECT count(*) FROM ch", ["1"], null),
        new(["CREATE TABLE pa(a INT, b INT, PRIMARY KEY (a, b))", "CREATE TABLE ch(x INT, y INT, FOREIGN KEY (x, y) REFERENCES pa(a, b) ON DELETE CASCADE)", "INSERT INTO pa VALUES (1, 2)", "INSERT INTO pa VALUES (1, 3)", "INSERT INTO ch VALUES (1, 2)", "INSERT INTO ch VALUES (1, 3)", "DELETE FROM pa WHERE b = 2"], "SELECT * FROM ch", ["1|3"], null),
        new([.. Composite, "INSERT INTO pa VALUES (1, 2)", "INSERT INTO ch VALUES (1, 2)", "DELETE FROM pa"], "SELECT count(*) FROM pa", null, "FOREIGN KEY constraint failed"),
        new([.. Composite, "INSERT INTO pa VALUES (1, 2)", "INSERT INTO pa VALUES (1, 3)", "INSERT INTO ch VALUES (1, 2)", "DELETE FROM pa WHERE b = 3"], "SELECT * FROM pa", ["1|2"], null),
        new(["CREATE TABLE pa(a INT, b INT, UNIQUE (a, b))", "CREATE TABLE ch(x INT, y INT, z TEXT, CONSTRAINT fk FOREIGN KEY (x, y) REFERENCES pa(a, b) ON DELETE SET NULL)", "INSERT INTO pa VALUES (1, 2)", "INSERT INTO ch VALUES (1, 2, 'k')", "DELETE FROM pa"], "SELECT * FROM ch", ["NULL|NULL|k"], null),
        new(["CREATE TABLE pa(a INT, b INT, PRIMARY KEY (a, b))", "CREATE TABLE ch(x INT, y INT, FOREIGN KEY (x, y) REFERENCES pa(a, b) ON UPDATE CASCADE)", "INSERT INTO pa VALUES (1, 2)", "INSERT INTO ch VALUES (1, 2)", "UPDATE pa SET b = 5"], "SELECT * FROM ch", ["1|5"], null),
        new(["CREATE TABLE pa(a INT, b INT, PRIMARY KEY (a, b))", "CREATE TABLE ch(x INT, y INT, FOREIGN KEY (x, y) REFERENCES pa(a, b) ON UPDATE SET NULL)", "INSERT INTO pa VALUES (1, 2)", "INSERT INTO ch VALUES (1, 2)", "UPDATE pa SET a = 7"], "SELECT * FROM ch", ["NULL|NULL"], null),
        new([.. Composite, "INSERT INTO pa VALUES (1, 2)", "INSERT INTO ch VALUES (1, 2)", "UPDATE pa SET b = 9"], "SELECT * FROM pa", null, "FOREIGN KEY constraint failed"),
        new([.. Composite, "INSERT INTO pa VALUES (1, 2)", "INSERT INTO pa VALUES (1, 3)", "INSERT INTO ch VALUES (1, 2)", "UPDATE ch SET y = 3"], "SELECT * FROM ch", ["1|3"], null),
        new([.. Composite, "INSERT INTO pa VALUES (1, 2)", "INSERT INTO ch VALUES (1, 2)", "UPDATE ch SET y = 4"], "SELECT * FROM ch", null, "FOREIGN KEY constraint failed"),
        new([.. Composite, "INSERT INTO pa VALUES (1, 2)", "INSERT INTO ch VALUES (1, 2)", "UPDATE ch SET y = NULL"], "SELECT * FROM ch", ["1|NULL"], null),
        new([.. Composite, "INSERT INTO pa VALUES (1, 2)", "INSERT INTO ch VALUES (1, 2)", "UPDATE pa SET a = 1, b = 2"], "SELECT * FROM pa", ["1|2"], null),
        new(["CREATE TABLE pa(a TEXT, b TEXT, c INT, PRIMARY KEY (a, b))", "CREATE TABLE ch(id INTEGER PRIMARY KEY, x TEXT, y TEXT, FOREIGN KEY (y, x) REFERENCES pa (b, a))", "INSERT INTO pa VALUES ('p', 'q', 1)", "INSERT INTO ch VALUES (1, 'p', 'q')"], "SELECT * FROM ch", ["1|p|q"], null),
        new(["CREATE TABLE pa(a TEXT, b TEXT, c INT, PRIMARY KEY (a, b))", "CREATE TABLE ch(id INTEGER PRIMARY KEY, x TEXT, y TEXT, FOREIGN KEY (y, x) REFERENCES pa (b, a))", "INSERT INTO pa VALUES ('p', 'q', 1)", "INSERT INTO ch VALUES (1, 'q', 'p')"], "SELECT count(*) FROM ch", null, "FOREIGN KEY constraint failed"),
        new(["CREATE TABLE pa(a INT, b INT, PRIMARY KEY (a, b))", "CREATE TABLE ch(x INT, y INT, FOREIGN KEY (\"x\", [y]) REFERENCES \"pa\"(`a`, b))", "INSERT INTO pa VALUES (1, 2)", "INSERT INTO ch VALUES (1, 2)"], "SELECT * FROM ch", ["1|2"], null),
        new(["CREATE TABLE pa(a INT, b INT, PRIMARY KEY (a, b))", "CREATE TABLE ch(x INT, y INT, FOREIGN KEY(x,y)REFERENCES pa(a,b))", "INSERT INTO pa VALUES (1, 2)", "INSERT INTO ch VALUES (5, 5)"], "SELECT count(*) FROM ch", null, "FOREIGN KEY constraint failed"),
        new(["CREATE TABLE pa(a INT, b INT, PRIMARY KEY (a, b))", "CREATE TABLE ch(x INT, y INT, FOREIGN KEY (x, y) REFERENCES pa(a))"], "SELECT 1", null, "number of columns in foreign key does not match the number of columns in the referenced table"),
        new(["CREATE TABLE pa(a INT, b INT, PRIMARY KEY (a, b))", "CREATE TABLE ch(x INT, y INT, FOREIGN KEY (x, z) REFERENCES pa(a, b))"], "SELECT 1", null, "unknown column \"z\" in foreign key definition"),
        new([.. Composite, "INSERT INTO pa VALUES (1, 2)", "INSERT INTO ch VALUES (1, 2)", "DROP TABLE pa"], "SELECT 1", null, "FOREIGN KEY constraint failed"),
        new(["CREATE TABLE pa(id INTEGER PRIMARY KEY)", "CREATE TABLE ch(x INT, FOREIGN KEY (x) REFERENCES pa(id))", "INSERT INTO ch VALUES (5)"], "SELECT count(*) FROM ch", null, "FOREIGN KEY constraint failed"),
        new(["CREATE TABLE pa(id INTEGER PRIMARY KEY)", "CREATE TABLE ch(x INT REFERENCES pa (id) ON DELETE CASCADE)", "INSERT INTO pa VALUES (1)", "INSERT INTO ch VALUES (1)", "DELETE FROM pa"], "SELECT count(*) FROM ch", ["0"], null),
        new(["CREATE TABLE pa(id INTEGER PRIMARY KEY)", "CREATE TABLE ch(x INT, FOREIGN KEY (x) REFERENCES pa (id) ON DELETE SET NULL)", "INSERT INTO pa VALUES (1)", "INSERT INTO ch VALUES (1)", "DELETE FROM pa"], "SELECT * FROM ch", ["NULL"], null),
        new(["CREATE TABLE pa(id INTEGER PRIMARY KEY)", "CREATE TABLE ch(\"the x\" INT REFERENCES pa(id))", "INSERT INTO pa VALUES (1)", "INSERT INTO ch VALUES (2)"], "SELECT count(*) FROM ch", null, "FOREIGN KEY constraint failed"),
        new(["CREATE TABLE pa(id INTEGER PRIMARY KEY, a INT)", "CREATE TABLE ch(x INT REFERENCES pa(id, a))"], "SELECT 1", null, "foreign key on x should reference only one column of table pa"),
        new(["CREATE TABLE ch(id INT PRIMARY KEY, x INT, y INT)", "INSERT INTO ch VALUES (9, 1, 2)", "UPDATE ch SET x = NULL, y = NULL"], "SELECT * FROM ch", ["9|NULL|NULL"], null),
        new(["CREATE TABLE ch(x INT, y INT)", "INSERT INTO ch VALUES (1, 2)", "UPDATE ch SET x = NULL", "UPDATE ch SET y = NULL"], "SELECT * FROM ch", ["NULL|NULL"], null),
        new(["CREATE TABLE ch(x INT, y INT)", "INSERT INTO ch VALUES (1, 2)", "UPDATE ch SET x = 5, y = NULL"], "SELECT * FROM ch", ["5|NULL"], null),
        new(["CREATE TABLE ch(x INT, y INT)", "INSERT INTO ch VALUES (1, 2)", "UPDATE ch SET x = NULL, y = 6"], "SELECT * FROM ch", ["NULL|6"], null),
        new(["CREATE TABLE ch(x TEXT, y TEXT)", "INSERT INTO ch VALUES ('a', 'b')", "UPDATE ch SET x = NULL, y = NULL"], "SELECT * FROM ch", ["NULL|NULL"], null),
        new(["CREATE TABLE ch(x INT, y INT, z INT)", "INSERT INTO ch VALUES (1, 2, 3)", "UPDATE ch SET x = NULL, z = NULL"], "SELECT * FROM ch", ["NULL|2|NULL"], null),
        new(["CREATE TABLE ch(x INT, y INT)", "INSERT INTO ch VALUES (NULL, NULL)"], "SELECT * FROM ch", ["NULL|NULL"], null),
        new(["CREATE TABLE ch(x INT, y INT)", "INSERT INTO ch VALUES (1, 2)", "UPDATE ch SET x = 3, y = 4"], "SELECT * FROM ch", ["3|4"], null),
        new(["CREATE TABLE ch(x INT, y INT, z TEXT)", "INSERT INTO ch VALUES (1, 2, 'k')", "UPDATE ch SET x = NULL, y = NULL WHERE x = 1 AND y = 2"], "SELECT * FROM ch", ["NULL|NULL|k"], null),
        new(["CREATE TABLE ch(x INT, y INT)", "INSERT INTO ch VALUES (1, 2)", "UPDATE ch SET x = NULL, y = NULL"], "SELECT * FROM ch", ["NULL|NULL"], null),
        new(["CREATE TABLE ch(x INT, y INT)", "INSERT INTO ch VALUES (1, 2)", "UPDATE ch SET y = NULL"], "SELECT * FROM ch", ["1|NULL"], null),
        new(["CREATE TABLE pa(id INTEGER PRIMARY KEY)", "CREATE TABLE ch(x INT REFERENCES pa(id))", "INSERT INTO pa VALUES (1)", "INSERT INTO ch VALUES (1)", "DROP TABLE pa"], "SELECT 1", null, "FOREIGN KEY constraint failed"),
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
            if (script.Error is not null)
            {
                // SQLite refuses the script (at a setup statement or the last one); the engine refuses it too.
                Assert.ThrowsAny<Exception>(() =>
                {
                    foreach (var statement in script.Statements)
                    {
                        db.ExecuteSQL(statement);
                    }

                    _ = Rows(db, script.Statement);
                });
                return;
            }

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
    public void CompositeForeignKey_AfterReopen_IsStillEnforced(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE pa(a INT, b INT, PRIMARY KEY (a, b))");
            db.ExecuteSQL("CREATE TABLE ch(x INT, y INT, FOREIGN KEY (x, y) REFERENCES pa(a, b) ON DELETE CASCADE)");
            db.ExecuteSQL("INSERT INTO pa VALUES (1, 2)");
            db.ExecuteSQL("INSERT INTO pa VALUES (1, 3)");
            db.ExecuteSQL("INSERT INTO ch VALUES (1, 2)");
            db.ExecuteSQL("INSERT INTO ch VALUES (1, 3)");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        db = Open(singleFile);
        try
        {
            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO ch VALUES (2, 1)"));
            db.ExecuteSQL("DELETE FROM pa WHERE b = 2");
            Assert.Equal(["1|3"], Rows(db, "SELECT * FROM ch"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void QuotedColumnWithSpace_AfterReopen_KeepsItsName(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE t(\"a b\" INT, c TEXT)");
            db.ExecuteSQL("INSERT INTO t VALUES (1, 'x')");
            db.ExecuteSQL("ALTER TABLE t ADD \"d e\" TEXT DEFAULT 'q'");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        db = Open(singleFile);
        try
        {
            Assert.Equal(["1|x|q"], Rows(db, "SELECT \"a b\", c, \"d e\" FROM t"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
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
