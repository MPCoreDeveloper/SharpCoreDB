// <copyright file="GroupByQuotedIdentifierTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using Xunit;
using SharpCoreDB;
using SharpCoreDB.Interfaces;

/// <summary>
/// GROUP BY with an aggregate over quoted identifiers. linq2db's SQLite dialect writes
/// <c>SELECT [g_1].[body], COUNT(*) FROM [notes] [g_1] GROUP BY [g_1].[body]</c>, which returned no rows.
/// </summary>
public sealed class GroupByQuotedIdentifierTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _testDbPath;

    public GroupByQuotedIdentifierTests()
    {
        _testDbPath = Path.Combine(Path.GetTempPath(), $"groupby_quoted_{Guid.NewGuid():N}");
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_testDbPath))
                Directory.Delete(_testDbPath, true);
        }
        catch { /* Best effort cleanup */ }
    }

    private IDatabase CreateNotes()
    {
        var db = _factory.Create(_testDbPath, "test123");
        db.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT)");
        db.ExecuteSQL("INSERT INTO notes VALUES (1, 'alpha'), (2, 'alpha'), (3, 'beta')");
        return db;
    }

    [Theory]
    [InlineData("SELECT body, COUNT(*) FROM notes GROUP BY body")]
    [InlineData("SELECT [body], COUNT(*) FROM [notes] GROUP BY [body]")]
    [InlineData("SELECT `body`, COUNT(*) FROM `notes` GROUP BY `body`")]
    [InlineData("SELECT x.body, COUNT(*) FROM notes x GROUP BY x.body")]
    [InlineData("SELECT [x].[body], COUNT(*) FROM [notes] [x] GROUP BY [x].[body]")]
    [InlineData("SELECT\n\t[g_1].[body],\n\tCOUNT(*)\nFROM\n\t[notes] [g_1]\nGROUP BY\n\t[g_1].[body]")]
    public void GroupBy_CountStar_GroupsQuotedAndQualifiedColumns(string sql)
    {
        var db = CreateNotes();

        var results = db.ExecuteQuery(sql);

        Assert.Equal(2, results.Count);
        var counts = results.ToDictionary(r => r["body"].ToString()!, r => Convert.ToInt64(r.Values.Last()));
        Assert.Equal(2, counts["alpha"]);
        Assert.Equal(1, counts["beta"]);
    }
}
