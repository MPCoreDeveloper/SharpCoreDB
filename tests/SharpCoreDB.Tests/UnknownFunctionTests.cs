// <copyright file="UnknownFunctionTests.cs" company="MPCoreDeveloper">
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
/// A call to a function the engine does not have is refused with SQLite's <c>no such function: name</c>. It used to
/// be dropped without an error: <c>SELECT format_type(23, -1)</c> answered with its own text, a select list holding one
/// answered with every column of the table, a WHERE testing one matched no row, and on the AST path it was NULL.
/// </summary>
public sealed class UnknownFunctionTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public UnknownFunctionTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_UnknownFn_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_UnknownFn_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    public static TheoryData<string, string, bool> Refused => new()
    {
        { "SELECT format_type(23, -1) AS x", "format_type", false },
        { "SELECT format_type(23, -1) AS x", "format_type", true },
        { "SELECT no_such_fn() AS x", "no_such_fn", false },
        { "SELECT no_such_fn(id) AS x FROM t", "no_such_fn", false },
        { "SELECT no_such_fn(id) AS x FROM t", "no_such_fn", true },
        { "SELECT id, no_such_fn(name) FROM t", "no_such_fn", false },
        { "SELECT upper(no_such_fn(name)) AS x FROM t", "no_such_fn", true },
        { "SELECT id FROM t WHERE no_such_fn(name) = 'a'", "no_such_fn", false },
        { "SELECT id FROM t WHERE no_such_fn(name) = 'a'", "no_such_fn", true },
        // a subquery sends the statement down the AST path
        { "SELECT no_such_fn(name) AS x FROM t WHERE EXISTS (SELECT 1 FROM t)", "no_such_fn", false },
        { "SELECT no_such_fn(name) AS x FROM t WHERE EXISTS (SELECT 1 FROM t)", "no_such_fn", true },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public void ExecuteQuery_UnknownFunction_IsRefusedByName(string sql, string function, bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var error = Assert.ThrowsAny<InvalidOperationException>(() => db.ExecuteQuery(sql));
            Assert.Contains($"no such function: {function}", error.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    public static TheoryData<string, string> StillAnswered => new()
    {
        { "SELECT upper(name) AS x FROM t ORDER BY id", "A|B" },
        { "SELECT abs(-3) AS x", "3" },
        { "SELECT id FROM t WHERE id IN (1, 2) ORDER BY id", "1|2" },
        { "SELECT id FROM t WHERE EXISTS (SELECT 1 FROM t) ORDER BY id", "1|2" },
        { "SELECT coalesce(NULL, name) AS x FROM t ORDER BY id", "a|b" },
        { "SELECT id FROM t WHERE length(name) = 1 ORDER BY id", "1|2" },
    };

    [Theory]
    [MemberData(nameof(StillAnswered))]
    public void ExecuteQuery_KnownFunctionsAndKeywords_StillAnswer(string sql, string expected)
    {
        var db = Open(singleFile: false);
        try
        {
            var rows = db.ExecuteQuery(sql);
            Assert.Equal(expected, string.Join("|", rows.Select(static r => Convert.ToString(r.Values.First(), System.Globalization.CultureInfo.InvariantCulture))));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private IDatabase Open(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'a')");
        db.ExecuteSQL("INSERT INTO t VALUES (2, 'b')");
        return db;
    }
}
