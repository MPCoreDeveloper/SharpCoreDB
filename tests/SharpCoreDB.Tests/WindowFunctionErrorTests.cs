// <copyright file="WindowFunctionErrorTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.IO;
using Xunit;

/// <summary>
/// SQLite compatibility: a window function SQLite refuses is refused, with SQLite 3.53's message, on directory and
/// single-file storage.
/// </summary>
public sealed class WindowFunctionErrorTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public WindowFunctionErrorTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_WindowFunctionErrorTests_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_WindowFunctionErrorTests_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
    }

    [Theory]
    [InlineData("SELECT id FROM a WHERE ROW_NUMBER() OVER (ORDER BY id) = 1", "misuse of window function ROW_NUMBER()", false)]
    [InlineData("SELECT id, upper(name) OVER (ORDER BY id) FROM a", "upper() may not be used as a window function", false)]
    [InlineData("SELECT id, NTILE(0) OVER (ORDER BY id) FROM a", "argument of ntile must be a positive integer", false)]
    [InlineData("SELECT id, SUM(id) OVER (ORDER BY id, name RANGE BETWEEN 1 PRECEDING AND CURRENT ROW) FROM a", "RANGE with offset PRECEDING/FOLLOWING requires one ORDER BY expression", false)]
    [InlineData("SELECT id, COUNT(DISTINCT id) OVER () FROM a", "DISTINCT is not supported for window functions", false)]
    [InlineData("SELECT id, ROW_NUMBER() OVER nope FROM a", "no such window: nope", false)]
    [InlineData("SELECT id, SUM(id) OVER (ORDER BY id ROWS BETWEEN -1 PRECEDING AND CURRENT ROW) FROM a", "frame starting offset must be a non-negative integer", false)]
    [InlineData("SELECT id FROM a WHERE ROW_NUMBER() OVER (ORDER BY id) = 1", "misuse of window function ROW_NUMBER()", true)]
    [InlineData("SELECT id, upper(name) OVER (ORDER BY id) FROM a", "upper() may not be used as a window function", true)]
    [InlineData("SELECT id, NTILE(0) OVER (ORDER BY id) FROM a", "argument of ntile must be a positive integer", true)]
    [InlineData("SELECT id, SUM(id) OVER (ORDER BY id, name RANGE BETWEEN 1 PRECEDING AND CURRENT ROW) FROM a", "RANGE with offset PRECEDING/FOLLOWING requires one ORDER BY expression", true)]
    [InlineData("SELECT id, COUNT(DISTINCT id) OVER () FROM a", "DISTINCT is not supported for window functions", true)]
    [InlineData("SELECT id, ROW_NUMBER() OVER nope FROM a", "no such window: nope", true)]
    [InlineData("SELECT id, SUM(id) OVER (ORDER BY id ROWS BETWEEN -1 PRECEDING AND CURRENT ROW) FROM a", "frame starting offset must be a non-negative integer", true)]
    public void ExecuteQuery_InvalidWindowFunction_ThrowsSqliteMessage(string sql, string message, bool singleFile)
    {
        var db = Open(singleFile);
        try
        {
            var error = Record.Exception(() => db.ExecuteQuery(sql));

            Assert.NotNull(error);
            Assert.Contains(message, error.Message, StringComparison.Ordinal);
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    private IDatabase Open(bool singleFile)
    {
        var db = _factory.Create(singleFile ? _scdbPath : _dirPath, "pw");
        db.ExecuteSQL("CREATE TABLE a (id INTEGER, name TEXT)");
        db.ExecuteSQL("INSERT INTO a VALUES (1, 'x')");
        db.ExecuteSQL("INSERT INTO a VALUES (2, 'y')");
        db.ExecuteSQL("INSERT INTO a VALUES (3, 'z')");
        return db;
    }
}
