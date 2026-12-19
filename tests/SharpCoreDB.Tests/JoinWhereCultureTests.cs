// <copyright file="JoinWhereCultureTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// A JOIN's <c>WHERE</c> evaluates the row's value against the literal text of the statement, so the value must be
/// formatted culture-invariantly: <c>EvaluateSingleJoinCondition</c> compared <c>val.ToString()</c> with the text, and on a
/// comma-decimal machine (nl-NL) <c>(-2.5).ToString()</c> is <c>"-2,5"</c>, so <c>JOIN … WHERE a.x = -2.5</c> matched no
/// row while the en-US CI stayed green (found by <c>AstNegativeLiteralTests</c> on a Dutch Windows box).
/// </summary>
public sealed class JoinWhereCultureTests : IDisposable
{
    private readonly string _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_JoinWhereCulture_{Guid.NewGuid():N}");

    [Theory]
    [InlineData("en-US")]
    [InlineData("nl-NL")]
    [InlineData("de-DE")]
    public void JoinWhere_WithARealFilter_MatchesTheSameRowInEveryCulture(string culture)
    {
        var db = Open();

        var ids = WithCulture(culture, () => db.ExecuteQuery(
                "SELECT a.id FROM nums a JOIN nums b ON a.id = b.id WHERE a.x = -2.5")
            .Select(static row => Convert.ToInt32(row.Values.First(), CultureInfo.InvariantCulture))
            .ToList());

        Assert.Equal([2], ids);
    }

    [Theory]
    [InlineData("en-US")]
    [InlineData("de-DE")]
    public void JoinWhere_WithAStringFilter_MatchesTheSameRowInEveryCulture(string culture)
    {
        var db = Open();

        var ids = WithCulture(culture, () => db.ExecuteQuery(
                "SELECT a.id FROM nums a JOIN nums b ON a.id = b.id WHERE a.label = 'two'")
            .Select(static row => Convert.ToInt32(row.Values.First(), CultureInfo.InvariantCulture))
            .ToList());

        Assert.Equal([2], ids);
    }

    [Fact]
    public void JoinWhere_WithAColumnNoTableHas_IsRefusedAsSqlite()
    {
        var db = Open();

        // SQLite refuses the statement ("no such column: a.no_such_column"); it used to match nothing, an empty result
        // that read as an answer.
        var error = Assert.Throws<InvalidOperationException>(() =>
            db.ExecuteQuery("SELECT a.id FROM nums a JOIN nums b ON a.id = b.id WHERE a.no_such_column = 'x'"));

        Assert.Equal("no such column: a.no_such_column", error.Message);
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
        catch (IOException)
        {
            // Best-effort cleanup of a temp directory.
        }
    }

    private IDatabase Open()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_dirPath);
        var db = factory.Create(_dirPath, "pw", isReadOnly: false, config: new DatabaseConfig { NoEncryptMode = true });
        db.ExecuteSQL("CREATE TABLE nums (id INTEGER, x REAL, label TEXT, note TEXT)");
        db.ExecuteSQL("INSERT INTO nums VALUES (1, 1.5, 'one', NULL)");
        db.ExecuteSQL("INSERT INTO nums VALUES (2, -2.5, 'two', NULL)");
        db.ExecuteSQL("INSERT INTO nums VALUES (3, 0.5, 'three', NULL)");
        return db;
    }

    private static T WithCulture<T>(string name, Func<T> action)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(name);
        try
        {
            return action();
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}
