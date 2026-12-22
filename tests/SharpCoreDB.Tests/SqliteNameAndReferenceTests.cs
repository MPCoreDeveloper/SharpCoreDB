// <copyright file="SqliteNameAndReferenceTests.cs" company="MPCoreDeveloper">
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
/// Names and references against SQLite 3.53's own answers (foreign keys on), on both storages: a quoted name holding its
/// own quote character (<c>"a""b"</c>, <c>`a``b`</c>) in SELECT, WHERE, ORDER BY, INSERT and UPDATE; a foreign key that
/// names no parent column (<c>REFERENCES p</c>), which references the parent's primary key; foreign keys that follow
/// <c>ALTER TABLE … RENAME TO</c> and <c>RENAME COLUMN</c> of the parent or the child; and a primary-key lookup on a
/// single-file table after RENAME TO.
/// </summary>
public sealed class SqliteNameAndReferenceTests : IDisposable
{
    private static readonly string[] Quoted =
    [
        "CREATE TABLE t(\"a\"\"b\" INT, c TEXT)",
    ];

    private static readonly string[] Parent =
    [
        "CREATE TABLE pa(id INTEGER PRIMARY KEY)",
    ];

    private static readonly string[] Named =
    [
        "CREATE TABLE pa(id INTEGER PRIMARY KEY, v TEXT)",
    ];

    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public SqliteNameAndReferenceTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_NameRef_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_NameRef_Scdb_{Guid.NewGuid():N}.scdb");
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
        new([.. Quoted, "INSERT INTO t VALUES (1, 'x')"], "SELECT \"a\"\"b\" FROM t", ["1"], null),
        new([.. Quoted, "INSERT INTO t VALUES (1, 'x')"], "SELECT \"a\"\"b\", c FROM t WHERE \"a\"\"b\" = 1", ["1|x"], null),
        new([.. Quoted, "INSERT INTO t (\"a\"\"b\", c) VALUES (2, 'y')"], "SELECT * FROM t", ["2|y"], null),
        new([.. Quoted, "INSERT INTO t VALUES (1, 'x')", "UPDATE t SET \"a\"\"b\" = 5"], "SELECT \"a\"\"b\" FROM t", ["5"], null),
        new([.. Quoted, "INSERT INTO t VALUES (1, 'x')"], "SELECT t.\"a\"\"b\" FROM t", ["1"], null),
        new([.. Quoted, "INSERT INTO t VALUES (1, 'x')"], "SELECT \"a\"\"b\" AS v FROM t ORDER BY \"a\"\"b\"", ["1"], null),
        new(["CREATE TABLE t(`a``b` INT, c TEXT)", "INSERT INTO t VALUES (1, 'x')"], "SELECT `a``b` FROM t", ["1"], null),
        new([.. Quoted], "SELECT name FROM pragma_table_info('t')", ["a\"b", "c"], null),
        new([.. Quoted, "INSERT INTO t VALUES (1, 'x')"], "SELECT * FROM t", ["1|x"], null),
        new([.. Quoted, "INSERT INTO t VALUES (1, 'x')"], "SELECT c FROM t WHERE \"a\"\"b\" = 1", ["x"], null),
        new([.. Quoted, "INSERT INTO t VALUES (1, 'x')"], "SELECT \"a\"\"b\" + 0 FROM t", ["1"], null),
        new([.. Quoted, "INSERT INTO t VALUES (1, 'x')"], "SELECT \"a\"\"b\", c FROM t", ["1|x"], null),
        new([.. Quoted, "INSERT INTO t VALUES (1, 'x')"], "SELECT c, \"a\"\"b\" FROM t WHERE \"a\"\"b\" = 1", ["x|1"], null),
        new([.. Quoted, "INSERT INTO t VALUES (1, 'x')"], "SELECT \"a\"\"b\" FROM t WHERE c = 'x'", ["1"], null),
        new([.. Quoted, "INSERT INTO t VALUES (1, 'x')"], "SELECT \"a\"\"b\", c FROM t WHERE c = 'x'", ["1|x"], null),
        new([.. Parent, "CREATE TABLE ch(x INT REFERENCES pa)", "INSERT INTO pa VALUES (1)", "INSERT INTO ch VALUES (1)"], "SELECT * FROM ch", ["1"], null),
        new([.. Parent, "CREATE TABLE ch(x INT REFERENCES pa)", "INSERT INTO pa VALUES (1)", "INSERT INTO ch VALUES (2)"], "SELECT count(*) FROM ch", null, "FOREIGN KEY constraint failed"),
        new([.. Parent, "CREATE TABLE ch(x INT, FOREIGN KEY (x) REFERENCES pa)", "INSERT INTO pa VALUES (1)", "INSERT INTO ch VALUES (2)"], "SELECT count(*) FROM ch", null, "FOREIGN KEY constraint failed"),
        new([.. Parent, "CREATE TABLE ch(x INT REFERENCES pa ON DELETE CASCADE)", "INSERT INTO pa VALUES (1)", "INSERT INTO ch VALUES (1)", "DELETE FROM pa"], "SELECT count(*) FROM ch", ["0"], null),
        new(["CREATE TABLE pa(k TEXT PRIMARY KEY)", "CREATE TABLE ch(x TEXT REFERENCES pa)", "INSERT INTO pa VALUES ('a')", "INSERT INTO ch VALUES ('b')"], "SELECT count(*) FROM ch", null, "FOREIGN KEY constraint failed"),
        new([.. Parent, "CREATE TABLE ch(x INT REFERENCES pa)", "INSERT INTO pa VALUES (1)", "INSERT INTO ch VALUES (1)", "DELETE FROM pa"], "SELECT count(*) FROM pa", null, "FOREIGN KEY constraint failed"),
        new([.. Parent, "CREATE TABLE ch(x INT REFERENCES pa(id))", "INSERT INTO pa VALUES (1)", "INSERT INTO ch VALUES (1)", "ALTER TABLE pa RENAME TO pb", "INSERT INTO ch VALUES (2)"], "SELECT count(*) FROM ch", null, "FOREIGN KEY constraint failed"),
        new([.. Parent, "CREATE TABLE ch(x INT REFERENCES pa(id))", "INSERT INTO pa VALUES (1)", "INSERT INTO ch VALUES (1)", "ALTER TABLE pa RENAME TO pb", "INSERT INTO ch VALUES (1)"], "SELECT count(*) FROM ch", ["2"], null),
        new([.. Parent, "CREATE TABLE ch(x INT REFERENCES pa(id) ON DELETE CASCADE)", "INSERT INTO pa VALUES (1)", "INSERT INTO ch VALUES (1)", "ALTER TABLE pa RENAME TO pb", "DELETE FROM pb"], "SELECT count(*) FROM ch", ["0"], null),
        new([.. Parent, "CREATE TABLE ch(x INT REFERENCES pa(id))", "INSERT INTO pa VALUES (1)", "INSERT INTO ch VALUES (1)", "ALTER TABLE pa RENAME TO pb", "DROP TABLE pb"], "SELECT 1", null, "FOREIGN KEY constraint failed"),
        new([.. Named, "CREATE TABLE ch(x INT REFERENCES pa(id))", "INSERT INTO pa VALUES (1, 'a')", "INSERT INTO ch VALUES (1)", "ALTER TABLE pa RENAME COLUMN id TO pid", "INSERT INTO ch VALUES (3)"], "SELECT count(*) FROM ch", null, "FOREIGN KEY constraint failed"),
        new([.. Named, "CREATE TABLE ch(x INT REFERENCES pa(id))", "INSERT INTO pa VALUES (1, 'a')", "INSERT INTO ch VALUES (1)", "ALTER TABLE pa RENAME COLUMN id TO pid", "INSERT INTO ch VALUES (1)"], "SELECT count(*) FROM ch", ["2"], null),
        new([.. Named, "CREATE TABLE ch(x INT REFERENCES pa(id) ON DELETE CASCADE)", "INSERT INTO pa VALUES (1, 'a')", "INSERT INTO ch VALUES (1)", "ALTER TABLE pa RENAME COLUMN id TO pid", "DELETE FROM pa"], "SELECT count(*) FROM ch", ["0"], null),
        new([.. Parent, "CREATE TABLE ch(x INT REFERENCES pa(id))", "INSERT INTO pa VALUES (1)", "INSERT INTO ch VALUES (1)", "ALTER TABLE ch RENAME COLUMN x TO y", "INSERT INTO ch VALUES (5)"], "SELECT count(*) FROM ch", null, "FOREIGN KEY constraint failed"),
        new([.. Parent, "CREATE TABLE ch(x INT REFERENCES pa(id))", "INSERT INTO pa VALUES (1)", "INSERT INTO ch VALUES (1)", "ALTER TABLE ch RENAME COLUMN x TO y", "INSERT INTO ch VALUES (1)"], "SELECT y FROM ch", ["1", "1"], null),
        new([.. Parent, "CREATE TABLE ch(x INT REFERENCES pa(id) ON DELETE CASCADE)", "INSERT INTO pa VALUES (1)", "INSERT INTO ch VALUES (1)", "ALTER TABLE ch RENAME COLUMN x TO y", "DELETE FROM pa"], "SELECT count(*) FROM ch", ["0"], null),
        new([.. Parent, "CREATE TABLE ch(x INT REFERENCES pa(id))", "ALTER TABLE ch RENAME TO ch2", "INSERT INTO ch2 VALUES (5)"], "SELECT count(*) FROM ch2", null, "FOREIGN KEY constraint failed"),
        new([.. Parent, "INSERT INTO pa VALUES (1)", "ALTER TABLE pa RENAME TO pb"], "SELECT * FROM pb WHERE id = 1", ["1"], null),
        new([.. Parent, "INSERT INTO pa VALUES (1)", "ALTER TABLE pa RENAME TO pb"], "SELECT * FROM pb", ["1"], null),
        new([.. Named, "INSERT INTO pa VALUES (1, 'a')", "ALTER TABLE pa RENAME TO pb"], "SELECT v FROM pb WHERE id = 1", ["a"], null),
        new(["CREATE TABLE pa(a INT, b INT, PRIMARY KEY (a, b))", "CREATE TABLE ch(x INT, y INT, FOREIGN KEY (x, y) REFERENCES pa(a, b))", "INSERT INTO pa VALUES (1, 2)", "ALTER TABLE pa RENAME COLUMN b TO bb", "INSERT INTO ch VALUES (1, 2)"], "SELECT * FROM ch", ["1|2"], null),
        new(["CREATE TABLE pa(a INT, b INT, PRIMARY KEY (a, b))", "CREATE TABLE ch(x INT, y INT, FOREIGN KEY (x, y) REFERENCES pa(a, b))", "INSERT INTO pa VALUES (1, 2)", "ALTER TABLE pa RENAME COLUMN b TO bb", "INSERT INTO ch VALUES (1, 5)"], "SELECT * FROM ch", null, "FOREIGN KEY constraint failed"),
        new(["CREATE TABLE t(id INTEGER PRIMARY KEY, up INT REFERENCES t(id))", "INSERT INTO t VALUES (1, NULL)", "ALTER TABLE t RENAME COLUMN id TO tid", "INSERT INTO t VALUES (2, 1)"], "SELECT * FROM t", ["1|NULL", "2|1"], null),
        new(["CREATE TABLE t(id INTEGER PRIMARY KEY, up INT REFERENCES t(id))", "INSERT INTO t VALUES (1, NULL)", "ALTER TABLE t RENAME TO u", "INSERT INTO u VALUES (2, 9)"], "SELECT * FROM u", null, "FOREIGN KEY constraint failed"),
        new(["CREATE TABLE pa(v TEXT)", "CREATE TABLE ch(x INT REFERENCES pa)", "INSERT INTO ch VALUES (1)"], "SELECT * FROM ch", null, "foreign key mismatch - \"ch\" referencing \"pa\""),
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
    public void RenamedParent_AfterReopen_IsStillReferenced(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE pa(id INTEGER PRIMARY KEY, v TEXT)");
            db.ExecuteSQL("CREATE TABLE ch(x INT REFERENCES pa(id) ON DELETE CASCADE)");
            db.ExecuteSQL("INSERT INTO pa VALUES (1, 'a')");
            db.ExecuteSQL("INSERT INTO ch VALUES (1)");
            db.ExecuteSQL("ALTER TABLE pa RENAME TO pb");
            db.ExecuteSQL("ALTER TABLE pb RENAME COLUMN id TO pid");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        db = Open(singleFile);
        try
        {
            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO ch VALUES (2)"));
            db.ExecuteSQL("INSERT INTO ch VALUES (1)");
            db.ExecuteSQL("DELETE FROM pb");
            Assert.Equal(["0"], Rows(db, "SELECT count(*) FROM ch"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReferenceToPrimaryKey_AfterReopen_IsStillEnforced(bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            db.ExecuteSQL("CREATE TABLE pa(id INTEGER PRIMARY KEY)");
            db.ExecuteSQL("CREATE TABLE ch(x INT REFERENCES pa)");
            db.ExecuteSQL("INSERT INTO pa VALUES (1)");
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }

        db = Open(singleFile);
        try
        {
            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO ch VALUES (2)"));
            db.ExecuteSQL("INSERT INTO ch VALUES (1)");
            Assert.Equal(["1"], Rows(db, "SELECT x FROM ch"));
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
