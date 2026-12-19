// <copyright file="InsertRowIdAndDefaultsTests.cs" company="MPCoreDeveloper">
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
/// SQLite's <c>INTEGER PRIMARY KEY</c> rowid and <c>INSERT INTO t DEFAULT VALUES</c> on both storages. Directory
/// storage refused an INSERT that omitted an INTEGER primary key ("cannot be NULL") and <c>DEFAULT VALUES</c> inserted
/// zero rows silently on both storages. Every expected result is SQLite 3.49's.
/// </summary>
public sealed class InsertRowIdAndDefaultsTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public InsertRowIdAndDefaultsTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_RowIdDefaults_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_RowIdDefaults_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    private static string Dump(IDatabase db, string sql)
        => string.Join(";", db.ExecuteQuery(sql).Select(row => string.Join("|", row.Values.Select(Val))));

    private static string Val(object? value) => value switch
    {
        null or DBNull => "NULL",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty,
    };

    private static long Long(IDatabase db, string sql)
        => Convert.ToInt64(Assert.Single(Assert.Single(db.ExecuteQuery(sql)).Values), CultureInfo.InvariantCulture);

    private void OnBoth(string[] setup, Action<IDatabase> action)
    {
        IDatabase? dir = null;
        IDatabase? scdb = null;
        try
        {
            dir = _factory.Create(_dirPath, "pw");
            scdb = _factory.Create(_scdbPath, "pw");
            foreach (var stmt in setup)
            {
                dir.ExecuteSQL(stmt);
                scdb.ExecuteSQL(stmt);
            }

            action(dir);
            action(scdb);
        }
        finally
        {
            (dir as IDisposable)?.Dispose();
            (scdb as IDisposable)?.Dispose();
        }
    }

    private static readonly string[] RowIdTable = ["CREATE TABLE d (id INTEGER PRIMARY KEY, name TEXT)"];

    [Fact]
    public void OmittedIntegerPrimaryKey_GeneratesIncreasingIds()
    {
        OnBoth(RowIdTable, db =>
        {
            db.ExecuteSQL("INSERT INTO d (name) VALUES ('a')");
            db.ExecuteSQL("INSERT INTO d (name) VALUES ('b')");
            Assert.Equal("1|a;2|b", Dump(db, "SELECT id, name FROM d ORDER BY id"));

            db.ExecuteSQL("INSERT INTO d (name) VALUES ('c')");
            Assert.Equal(3L, Long(db, "SELECT last_insert_rowid() AS r"));
        });
    }

    [Fact]
    public void NullIntegerPrimaryKey_GeneratesId()
    {
        OnBoth(RowIdTable, db =>
        {
            db.ExecuteSQL("INSERT INTO d VALUES (NULL, 'x')");
            db.ExecuteSQL("INSERT INTO d VALUES (NULL, 'y')");
            Assert.Equal("1|x;2|y", Dump(db, "SELECT id, name FROM d ORDER BY id"));
        });
    }

    [Fact]
    public void ExplicitKey_ThenGenerated_ContinuesAboveMax()
    {
        OnBoth(RowIdTable, db =>
        {
            db.ExecuteSQL("INSERT INTO d (id, name) VALUES (10, 'a')");
            db.ExecuteSQL("INSERT INTO d (name) VALUES ('b')");
            Assert.Equal("10|a;11|b", Dump(db, "SELECT id, name FROM d ORDER BY id"));
        });
    }

    [Fact]
    public void GeneratedSequence_SurvivesReopen()
    {
        foreach (var path in new[] { _dirPath, _scdbPath })
        {
            var db = _factory.Create(path, "pw");
            db.ExecuteSQL("CREATE TABLE d (id INTEGER PRIMARY KEY, name TEXT)");
            db.ExecuteSQL("INSERT INTO d (name) VALUES ('a')");
            db.ExecuteSQL("INSERT INTO d (name) VALUES ('b')");
            (db as IDisposable)?.Dispose();

            var reopened = _factory.Create(path, "pw");
            try
            {
                reopened.ExecuteSQL("INSERT INTO d (name) VALUES ('c')");
                Assert.Equal("1|a;2|b;3|c", Dump(reopened, "SELECT id, name FROM d ORDER BY id"));
            }
            finally
            {
                (reopened as IDisposable)?.Dispose();
            }
        }
    }

    private static readonly string[] DefaultsTable =
    [
        "CREATE TABLE d (id INTEGER PRIMARY KEY, name TEXT DEFAULT 'none', n INTEGER DEFAULT 5)",
    ];

    [Fact]
    public void DefaultValues_InsertsOneRowFromDefaults()
    {
        OnBoth(DefaultsTable, db =>
        {
            db.ExecuteSQL("INSERT INTO d DEFAULT VALUES");
            Assert.Equal("1|none|5", Dump(db, "SELECT id, name, n FROM d"));

            db.ExecuteSQL("INSERT INTO d DEFAULT VALUES");
            Assert.Equal("1|none|5;2|none|5", Dump(db, "SELECT id, name, n FROM d ORDER BY id"));
            Assert.Equal(2L, Long(db, "SELECT count(*) AS c FROM d"));
        });
    }

    [Fact]
    public void DefaultValues_WithColumnList_IsRefused()
    {
        OnBoth(DefaultsTable, db =>
        {
            Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("INSERT INTO d (name) DEFAULT VALUES"));
            Assert.Equal(0L, Long(db, "SELECT count(*) AS c FROM d"));
        });
    }
}
