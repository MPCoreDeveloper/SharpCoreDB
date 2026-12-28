// <copyright file="IndexUsageSurfaceLayoutTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests.Schema;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// The surfaces of issue #933 on every layout: <c>information_schema.index_usage</c>,
/// <c>information_schema.index_redundancy</c> and <c>PRAGMA index_usage</c> answer the same catalogue on directory,
/// page-based and single-file storage, before and after a reopen, and the correlated table-valued
/// <c>pragma_index_usage(t.name)</c> form reads the same rows as the pragma.
/// </summary>
public sealed class IndexUsageSurfaceLayoutTests : IDisposable
{
    /// <summary>The usage columns <c>PRAGMA index_usage</c> and <c>information_schema.index_usage</c> share.</summary>
    private const string UsageColumns = "index_name, index_type, is_primary, seeks, scans, rows_returned, last_used";

    /// <summary>The columns <c>information_schema.index_redundancy</c> exposes.</summary>
    private const string RedundancyColumns = "index_name, index_columns, redundant_with, reason";

    /// <summary>The usage columns compared row by row between the pragma and the view.</summary>
    private static readonly string[] UsageProjection =
        ["index_name", "index_type", "is_primary", "seeks", "scans", "rows_returned", "last_used"];

    private readonly DatabaseFactory _factory;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_IndexUsageSurface_{Guid.NewGuid():N}");
    private readonly List<IDatabase> _opened = [];

    /// <summary>Builds the factory and the temp directory.</summary>
    public IndexUsageSurfaceLayoutTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        Directory.CreateDirectory(_root);
    }

    /// <summary>The three storage layouts.</summary>
    public static TheoryData<string> Modes => new() { "directory", "page-based", "single-file" };

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var db in _opened)
        {
            try
            {
                (db as IDisposable)?.Dispose();
            }
            catch (Exception)
            {
                // A database that is already closed is not a test failure.
            }
        }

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

    /// <summary>
    /// <c>PRAGMA index_usage</c> and the view answer the same indexes with the same counters on every layout, and the
    /// rows survive a reopen (the counter values reset with the handle).
    /// </summary>
    /// <param name="mode">The storage layout.</param>
    [Theory]
    [MemberData(nameof(Modes))]
    public void PragmaIndexUsage_AgreesWithTheView_OnEveryLayout_AndAfterAReopen(string mode)
    {
        var path = Path.Combine(_root, "pragma_" + mode);
        var db = Open(mode, path);
        CreateNotes(db);
        db.ExecuteSQL("CREATE INDEX ix_notes_body ON notes (body)");
        db.ExecuteSQL("CREATE INDEX ix_notes_class1 ON notes (classification1)");
        _ = db.ExecuteQuery("SELECT id FROM notes WHERE body = 'second'");

        var pragmaRows = db.ExecuteQuery("PRAGMA index_usage('notes')");
        var tableValued = db.ExecuteQuery("SELECT * FROM pragma_index_usage('notes')");
        var viewRows = db.ExecuteQuery(
            $"SELECT {UsageColumns} FROM information_schema.index_usage WHERE table_name = 'notes'");

        Assert.NotEmpty(pragmaRows);
        Assert.Equal(pragmaRows.Count, tableValued.Count);
        Assert.Equal(
            Projection(viewRows, UsageProjection),
            Projection(pragmaRows, UsageProjection));

        db.Flush();
        (db as IDisposable)?.Dispose();
        _opened.Remove(db);

        var reopened = Open(mode, path);
        var after = reopened.ExecuteQuery("PRAGMA index_usage('notes')");
        Assert.Equal(pragmaRows.Count, after.Count);
        Assert.All(after, row =>
        {
            Assert.Equal(0L, Convert.ToInt64(row["seeks"]));
            Assert.Equal(0L, Convert.ToInt64(row["scans"]));
            Assert.Equal(0L, Convert.ToInt64(row["rows_returned"]));
            Assert.True(row["last_used"] is null or DBNull, "the counters reset when the database is opened");
        });
    }

    /// <summary>
    /// The redundancy advice is catalogue metadata, so it answers the same row on every layout after a reopen: an index
    /// declared on the primary key column is redundant with the key.
    /// </summary>
    /// <param name="mode">The storage layout.</param>
    [Theory]
    [MemberData(nameof(Modes))]
    public void Redundancy_AnswersTheSameRow_OnEveryLayout_AfterAReopen(string mode)
    {
        var path = Path.Combine(_root, "advice_" + mode);
        var db = Open(mode, path);
        CreateNotes(db);
        db.ExecuteSQL("CREATE INDEX ix_plain ON notes (id)");
        var before = db.ExecuteQuery(
            $"SELECT {RedundancyColumns} FROM information_schema.index_redundancy WHERE table_name = 'notes'");
        var advice = Assert.Single(before);
        Assert.Equal("ix_plain", Convert.ToString(advice["index_name"]));
        Assert.Equal("PRIMARY KEY", Convert.ToString(advice["reason"]));

        db.Flush();
        (db as IDisposable)?.Dispose();
        _opened.Remove(db);

        var after = Open(mode, path).ExecuteQuery(
            $"SELECT {RedundancyColumns} FROM information_schema.index_redundancy WHERE table_name = 'notes'");

        Assert.Equal(RowsAsText(before), RowsAsText(after));
    }

    /// <summary>
    /// The correlated table-valued form answers the rows of the table the outer source names, and never the rows of
    /// another table (spec FR-4 of 011-index-usage-redundancy).
    /// </summary>
    [Fact]
    public void PragmaIndexUsage_CorrelatedForm_ReadsTheRowsOfTheOuterTable()
    {
        var db = Open("directory", Path.Combine(_root, "correlated"));
        CreateNotes(db);
        db.ExecuteSQL("CREATE INDEX ix_notes_body ON notes (body)");
        db.ExecuteSQL("CREATE TABLE other (id INTEGER PRIMARY KEY, tag TEXT)");
        db.ExecuteSQL("CREATE INDEX ix_other_tag ON other (tag)");

        var correlated = db.ExecuteQuery(
            "SELECT p.index_name FROM sqlite_master m JOIN pragma_index_usage(m.name) p WHERE m.name = 'notes'");
        var pragma = db.ExecuteQuery("PRAGMA index_usage('notes')");
        var expected = pragma
            .Select(row => Convert.ToString(row["index_name"])!)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        Assert.Equal(
            expected,
            correlated.Select(row => Convert.ToString(row["index_name"])!)
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToList());
        Assert.Contains("ix_notes_body", expected);
        Assert.DoesNotContain("ix_other_tag", expected);
    }

    private static void CreateNotes(IDatabase db)
    {
        db.ExecuteSQL("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT, classification1 INTEGER)");
        db.ExecuteSQL("INSERT INTO notes (id, body, classification1) VALUES (1, 'first', 10)");
        db.ExecuteSQL("INSERT INTO notes (id, body, classification1) VALUES (2, 'second', 11)");
    }

    private static List<string> Projection(List<Dictionary<string, object>> rows, params string[] columns) =>
        [.. rows.Select(row => string.Join("|", columns.Select(column => Convert.ToString(row[column]))))];

    private static DatabaseConfig PageConfig() => new() { StorageEngineType = StorageEngineType.PageBased };

    private static List<string> RowsAsText(List<Dictionary<string, object>> rows) =>
    [
        .. rows.Select(row => string.Join(
            "|",
            row.OrderBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase)
                .Select(entry => $"{entry.Key}={entry.Value}")))
    ];

    private IDatabase Open(string mode, string path)
    {
        var db = mode switch
        {
            "single-file" => _factory.CreateWithOptions(path, "pw", DatabaseOptions.CreateSingleFileDefault()),
            "page-based" => _factory.Create(path, "pw", config: PageConfig()),
            _ => _factory.Create(path, "pw"),
        };

        _opened.Add(db);
        return db;
    }
}
