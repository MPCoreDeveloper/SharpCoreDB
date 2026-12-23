// <copyright file="CompiledWherePredicateTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using SharpCoreDB.Interfaces;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// Parity tests for the compiled StructRow WHERE predicate (audit issue #1 second half): for every clause shape
/// — supported (comparison, AND/OR/NOT, IS NULL) and fallback (BETWEEN, IN, LIKE, computed) — the fast path
/// <c>ExecuteQueryFast</c> must return exactly the rows the general evaluator <c>ExecuteQuery</c> does.
/// </summary>
public sealed class CompiledWherePredicateTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;

    public CompiledWherePredicateTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_CompiledWhere_{Guid.NewGuid():N}");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
    }

    private Database CreateDb()
    {
        var db = (Database)_factory.Create(_dirPath, "pw", isReadOnly: false, config: new DatabaseConfig
        {
            StorageEngineType = StorageEngineType.AppendOnly,
            EnableHashIndexes = true,
        });
        db.ExecuteSQL("CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT, age INTEGER, score REAL)");
        for (int i = 0; i < 40; i++)
        {
            db.ExecuteSQL($"INSERT INTO docs VALUES ({i + 1}, 'User{i:D3}', {20 + i % 30}, {(i * 0.5).ToString(System.Globalization.CultureInfo.InvariantCulture)})");
        }

        db.Flush();
        return db;
    }

    [Theory]
    [InlineData("age > 30")]
    [InlineData("age >= 30 AND score < 5.0")]
    [InlineData("name = 'User003'")]
    [InlineData("name = 'User003' OR name = 'User010'")]
    [InlineData("NOT (age < 20)")]
    [InlineData("age > 30 OR name = 'User001'")]
    [InlineData("name IS NULL")]
    [InlineData("score IS NOT NULL")]
    [InlineData("age > 20 AND name IS NOT NULL")]
    [InlineData("age BETWEEN 20 AND 40")]
    [InlineData("age IN (21, 22, 23)")]
    [InlineData("name LIKE 'User0%'")]
    [InlineData("id = 5 OR name = 'User010'")]
    public void FastPath_MatchesGeneralEvaluator(string where)
    {
        var db = CreateDb();

        var fastIds = db.ExecuteQueryFast($"SELECT * FROM docs WHERE {where}")
            .Select(r => Convert.ToInt64(r.GetValueBoxed(0), System.Globalization.CultureInfo.InvariantCulture))
            .OrderBy(static id => id)
            .ToArray();

        var generalIds = db.ExecuteQuery($"SELECT * FROM docs WHERE {where}")
            .Select(row => Convert.ToInt64(row["id"], System.Globalization.CultureInfo.InvariantCulture))
            .OrderBy(static id => id)
            .ToArray();

        Assert.Equal(generalIds, fastIds);
    }
}
