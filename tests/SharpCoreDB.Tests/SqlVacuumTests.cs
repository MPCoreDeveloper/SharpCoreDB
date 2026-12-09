// <copyright file="SqlVacuumTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Services;
using System;
using System.IO;
using Xunit;

/// <summary>
/// SQLite compatibility for <c>VACUUM</c>. SQLite accepts <c>VACUUM;</c> without a table name, and a studio sends
/// exactly that from its maintenance panel; this engine used to answer "VACUUM requires a table name" and the server
/// surfaced that as a 500. Directory-mode storage has no page-level fragmentation to compact, so the statement
/// validates its optional table argument and succeeds — it must not throw, and it must not report on stdout.
/// </summary>
public sealed class SqlVacuumTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;

    public SqlVacuumTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_Vacuum_{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dirPath))
            {
                Directory.Delete(_dirPath, true);
            }
        }
        catch
        {
            // A leaked temp directory must not fail the test.
        }
    }

    [Fact]
    public void Vacuum_WithoutTableName_SucceedsAndKeepsTheData()
    {
        var db = _factory.Create(_dirPath, "pw");
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INT PRIMARY KEY, name TEXT)");
            db.ExecuteSQL("INSERT INTO t (id, name) VALUES (1, 'a')");

            var error = Record.Exception(() => db.ExecuteSQL("VACUUM"));

            Assert.Null(error);
            Assert.Single(db.ExecuteQuery("SELECT id FROM t"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void Vacuum_WithStatementTerminator_SucceedsLikeSqlite()
    {
        var db = _factory.Create(_dirPath, "pw");
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INT PRIMARY KEY)");

            // A single-word statement keeps its ';' through the whitespace split, so the keyword has to be trimmed
            // before dispatch or the statement falls through to "unsupported".
            Assert.Null(Record.Exception(() => db.ExecuteSQL("VACUUM;")));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void Vacuum_WithExistingTable_Succeeds()
    {
        var db = _factory.Create(_dirPath, "pw");
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INT PRIMARY KEY)");

            Assert.Null(Record.Exception(() => db.ExecuteSQL("VACUUM t;")));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }

    [Fact]
    public void Vacuum_WithUnknownTable_Throws()
    {
        var db = _factory.Create(_dirPath, "pw");
        try
        {
            db.ExecuteSQL("CREATE TABLE t (id INT PRIMARY KEY)");

            // A table argument is still validated: silently ignoring a typo would hide the mistake.
            Assert.Throws<InvalidOperationException>(() => db.ExecuteSQL("VACUUM missing_table"));
        }
        finally
        {
            (db as IDisposable)?.Dispose();
        }
    }
}
