// <copyright file="CreateTableDuplicateTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// A duplicate <c>CREATE TABLE</c> used to replace the catalog entry while the data block of the previous table
/// stayed on disk, so the reported columns and the stored rows disagreed (found while checking the container:
/// six columns of the server's own table answered a row written for a two-column table). SQLite answers
/// <c>table t already exists</c>; <c>IF NOT EXISTS</c> stays a silent no-op, which the server's tenant catalog
/// depends on.
/// </summary>
public sealed class CreateTableDuplicateTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dir;

    public CreateTableDuplicateTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dir = Path.Combine(Path.GetTempPath(), $"SCDB_DuplicateCreate_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { }
    }

    [Fact]
    public async Task CreateTable_DirectoryStorage_SecondCreateThrows()
    {
        await using var db = _factory.Create(Path.Combine(_dir, "dir"), "pw");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");

        var ex = Assert.Throws<InvalidOperationException>(
            () => db.ExecuteSQL("CREATE TABLE t (id INTEGER, other TEXT)"));

        Assert.Contains("already exists", ex.Message, StringComparison.OrdinalIgnoreCase);

        // The original schema is untouched.
        var rows = db.ExecuteQuery("SELECT id, name FROM t", new Dictionary<string, object?>());
        Assert.Empty(rows);
    }

    [Fact]
    public async Task CreateTable_SingleFileStorage_SecondCreateThrows()
    {
        await using var db = _factory.Create(Path.Combine(_dir, "db.scdb"), "pw");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");

        var ex = Assert.Throws<InvalidOperationException>(
            () => db.ExecuteSQL("CREATE TABLE t (id INTEGER, other TEXT)"));

        Assert.Contains("already exists", ex.Message, StringComparison.OrdinalIgnoreCase);

        var rows = db.ExecuteQuery("SELECT id, name FROM t", new Dictionary<string, object?>());
        Assert.Empty(rows);
    }

    [Fact]
    public async Task CreateTableIfNotExists_ExistingTable_IsANoOp()
    {
        await using var db = _factory.Create(Path.Combine(_dir, "dir"), "pw");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'kept')");

        db.ExecuteSQL("CREATE TABLE IF NOT EXISTS t (id INTEGER, other TEXT)");

        var rows = db.ExecuteQuery("SELECT name FROM t", new Dictionary<string, object?>());
        Assert.Equal("kept", Convert.ToString(Assert.Single(rows)["name"]));
    }

    [Fact]
    public async Task CreateTableIfNotExists_SingleFileStorage_IsANoOp()
    {
        await using var db = _factory.Create(Path.Combine(_dir, "db.scdb"), "pw");
        db.ExecuteSQL("CREATE TABLE t (id INTEGER, name TEXT)");
        db.ExecuteSQL("INSERT INTO t VALUES (1, 'kept')");

        db.ExecuteSQL("CREATE TABLE IF NOT EXISTS t (id INTEGER, other TEXT)");

        var rows = db.ExecuteQuery("SELECT name FROM t", new Dictionary<string, object?>());
        Assert.Equal("kept", Convert.ToString(Assert.Single(rows)["name"]));
    }
}
