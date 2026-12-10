// <copyright file="JoinProjectionColumnTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Query;

using System;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// A joined row answers for every column of both sides — including a side that has <b>no rows at all</b>.
/// <para>
/// <c>internals/DERIVED_TABLE_PROJECTION_PLAN.md</c>, phase 2. An outer join used to derive its NULL placeholders from a
/// sample row of the other side, so an empty side produced rows without that side's keys: a projection of
/// <c>v.title</c> then resolved to nothing — silently <c>NULL</c> on 2.3.7, and a hard <c>no such column: title</c> once the
/// unknown-column rule landed, which is how 6 EF Core cases broke. The declared columns of the empty side answer instead.
/// </para>
/// </summary>
public sealed class JoinProjectionColumnTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_JoinProjection_{Guid.NewGuid():N}");

    public JoinProjectionColumnTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    public static TheoryData<string> Modes => new() { "directory", "single-file" };

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of a temp directory.
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void LeftJoin_EmptyRightTable_ProjectsNullForItsColumns(string mode)
    {
        var database = NewDatabase(mode, "empty-right-plain");
        try
        {
            // No derived table, so this runs the legacy join path — the one that had no NULL template.
            var row = Assert.Single(database.ExecuteQuery(
                "SELECT c.id, v.title FROM companies c LEFT JOIN vacancies v ON v.company_id = c.id"));

            Assert.Equal(1L, Convert.ToInt64(row["id"]));
            Assert.True(row.ContainsKey("title"));
            Assert.True(row["title"] is null or DBNull);
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void LeftJoin_ThroughADerivedTable_ReturnsTheJoinedColumn(string mode)
    {
        var database = NewDatabase(mode, "derived-join");
        try
        {
            database.ExecuteSQL("INSERT INTO vacancies (id, company_id, title) VALUES (10, 1, 'Dev')");

            // The join after a derived FROM used to be dropped entirely (the derived branch returned before the join loop),
            // so this row came back without `title` at all. An empty right side is covered by the two tests above.
            var row = Assert.Single(database.ExecuteQuery(
                "SELECT c0.id, v.title FROM (SELECT c.id, c.name FROM companies c) c0 LEFT JOIN vacancies v ON v.company_id = c0.id"));

            Assert.Equal(1L, Convert.ToInt64(row["id"]));
            Assert.Equal("Dev", Convert.ToString(row["title"], System.Globalization.CultureInfo.InvariantCulture));
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void RightJoin_EmptyLeftTable_ProjectsNullForItsColumns(string mode)
    {
        var database = NewDatabase(mode, "empty-left");
        try
        {
            var row = Assert.Single(database.ExecuteQuery(
                "SELECT v.title, c.id FROM vacancies v RIGHT JOIN companies c ON c.id = v.company_id"));

            Assert.Equal(1L, Convert.ToInt64(row["id"]));
            Assert.True(row.ContainsKey("title"));
            Assert.True(row["title"] is null or DBNull);
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void NestedDerivedTables_ResolveThroughTheAliasChain(string mode)
    {
        var database = NewDatabase(mode, "nested");
        try
        {
            var row = Assert.Single(database.ExecuteQuery(
                "SELECT y.id, y.name FROM (SELECT x.id, x.name FROM (SELECT c.id, c.name FROM companies c) x) y"));

            Assert.Equal(1L, Convert.ToInt64(row["id"]));
            Assert.Equal("Acme", Convert.ToString(row["name"], System.Globalization.CultureInfo.InvariantCulture));
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void SameBareColumnOnBothSides_QualifiedProjectionGetsEachSide(string mode)
    {
        var database = NewDatabase(mode, "collision");
        try
        {
            database.ExecuteSQL("INSERT INTO vacancies (id, company_id, title) VALUES (10, 1, 'Dev')");

            // Both tables have `id`; the qualified names must not collapse onto one another.
            var row = Assert.Single(database.ExecuteQuery(
                "SELECT c.id AS company_id_value, v.id AS vacancy_id_value FROM companies c INNER JOIN vacancies v ON v.company_id = c.id"));

            Assert.Equal(1L, Convert.ToInt64(row["company_id_value"]));
            Assert.Equal(10L, Convert.ToInt64(row["vacancy_id_value"]));
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void Join_UnknownQualifiedColumn_IsRefused(string mode)
    {
        var database = NewDatabase(mode, "unknown");
        try
        {
            var failure = Assert.ThrowsAny<Exception>(() => database.ExecuteQuery(
                "SELECT c.id, v.missing FROM companies c LEFT JOIN vacancies v ON v.company_id = c.id"));

            Assert.Contains("no such column", failure.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void ChainedFullOuterJoin_KeepsTheUnmatchedRightRow(string mode)
    {
        var database = NewChainDatabase(mode);
        try
        {
            // The ON clause of the first join used to swallow `FULL OUTER` (the look-ahead knew `FULL` but not
            // `FULL OUTER`), so this answered with zero rows instead of the one unmatched right row.
            var row = Assert.Single(database.ExecuteQuery(
                "SELECT t.id AS tag_id, n.name FROM tags t INNER JOIN vacancies v ON v.id = t.id FULL OUTER JOIN notes n ON n.id = t.id"));

            Assert.True(row["tag_id"] is null or DBNull);
            Assert.Equal("N7", Convert.ToString(row["name"], System.Globalization.CultureInfo.InvariantCulture));
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void ChainedRightJoin_EmptyMergedLeftSide_ProjectsNullForEveryLeftSource(string mode)
    {
        var database = NewChainDatabase(mode);
        try
        {
            // The placeholder keys for a chained outer join come from every source merged so far, not just the first one.
            var row = Assert.Single(database.ExecuteQuery(
                "SELECT t.id AS tag_id, n.name FROM tags t INNER JOIN vacancies v ON v.id = t.id RIGHT JOIN notes n ON n.id = t.id"));

            Assert.True(row["tag_id"] is null or DBNull);
            Assert.Equal("N7", Convert.ToString(row["name"], System.Globalization.CultureInfo.InvariantCulture));
        }
        finally
        {
            (database as IDisposable)?.Dispose();
        }
    }

    private IDatabase NewChainDatabase(string mode)
    {
        var database = NewDatabase(mode, "chain-" + mode);
        database.ExecuteSQL("CREATE TABLE tags (id INTEGER PRIMARY KEY, label TEXT)");
        database.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, name TEXT)");
        database.ExecuteSQL("INSERT INTO notes (id, name) VALUES (7, 'N7')");
        return database;
    }

    private IDatabase NewDatabase(string mode, string suffix)
    {
        var path = mode == "single-file"
            ? Path.Combine(_root, suffix + ".scdb")
            : Path.Combine(_root, suffix);

        var database = _factory.Create(path, "pw");
        database.ExecuteSQL("CREATE TABLE companies (id INTEGER PRIMARY KEY, name TEXT)");
        database.ExecuteSQL("INSERT INTO companies (id, name) VALUES (1, 'Acme')");
        database.ExecuteSQL("CREATE TABLE vacancies (id INTEGER PRIMARY KEY, company_id INTEGER, title TEXT)");
        return database;
    }
}
