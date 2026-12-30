// <copyright file="SimpleSelectFastPathTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// R5/R14 parity table for the simple-SELECT point-lookup fast path (spec 019 T009): every edge case that the
/// simple path cannot prove must fall back to (or produce exactly the same result/error as) the general parser.
/// </summary>
public sealed class SimpleSelectFastPathTests : IDisposable
{
    private readonly string testDbPath;
    private readonly Database db;

    public SimpleSelectFastPathTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        testDbPath = Path.Combine(Path.GetTempPath(), $"SCDB_SimpleSelectFastPath_{Guid.NewGuid():N}");
        db = (Database)factory.Create(testDbPath, "test_password", isReadOnly: false, config: new DatabaseConfig());
        db.ExecuteSQL("""
            CREATE TABLE t (
                id INTEGER PRIMARY KEY,
                "a""b" TEXT,
                name TEXT COLLATE NOCASE,
                created DATETIME,
                note TEXT
            )
            """);
        db.ExecuteSQL("CREATE INDEX idx_t_name ON t(name)");
        db.Insert("t", new Dictionary<string, object>
        {
            ["id"] = 1,
            ["a\"b"] = "first",
            ["name"] = "Alpha",
            ["created"] = new DateTime(2026, 12, 30, 10, 20, 30),
            ["note"] = "x",
        });
        db.Insert("t", new Dictionary<string, object>
        {
            ["id"] = 2,
            ["a\"b"] = "second",
            ["name"] = "beta",
            ["created"] = new DateTime(2026, 12, 30, 11, 22, 33),
            ["note"] = "y",
        });
        db.Flush();
    }

    public void Dispose()
    {
        try { db.Dispose(); } catch { }
        try { if (Directory.Exists(testDbPath)) Directory.Delete(testDbPath, recursive: true); } catch { }
    }

    private static Dictionary<string, object?> P(string name, object? value) => new() { [name] = value };

    private void AssertMatchesGeneral(string sql, Dictionary<string, object?>? parameters)
    {
        List<Dictionary<string, object>>? cached = null;
        List<Dictionary<string, object>>? general = null;
        Exception? cachedError = null;
        Exception? generalError = null;

        try { cached = db.ExecuteQuery(sql, parameters); }
        catch (Exception ex) { cachedError = ex.GetBaseException(); }

        try { general = db.SharedSqlParser.ExecuteQuery(sql, parameters); }
        catch (Exception ex) { generalError = ex.GetBaseException(); }

        if (generalError is not null || cachedError is not null)
        {
            Assert.NotNull(generalError);
            Assert.NotNull(cachedError);
            Assert.Equal(generalError.GetType(), cachedError.GetType());
            Assert.Equal(generalError.Message, cachedError.Message);
            return;
        }

        Assert.Equal(general!.Count, cached!.Count);
        for (int i = 0; i < general.Count; i++)
        {
            Assert.Equal(general[i].Keys, cached[i].Keys);
            foreach (var (key, value) in general[i])
            {
                Assert.Equal(Normalize(value), Normalize(cached[i][key]));
            }
        }
    }

    private static string Normalize(object? value) =>
        value is null ? "NULL" : Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;

    [Fact]
    public void QuotedAndDoubledQuoteIdentifiers_MatchesGeneralParser()
    {
        AssertMatchesGeneral("SELECT \"a\"\"b\" FROM t WHERE id = @id", P("@id", 1));
        AssertMatchesGeneral("SELECT \"name\" FROM t WHERE id = @id", P("@id", 1));
        AssertMatchesGeneral("SELECT \"xs\" FROM t WHERE id = @id", P("@id", 1));
        AssertMatchesGeneral("SELECT * FROM t WHERE \"id\" = @id", P("@id", 2));
        AssertMatchesGeneral("SELECT * FROM t WHERE \"a\"\"b\" = @v", P("@v", "first"));
    }

    [Fact]
    public void RowIdAliases_MatchesGeneralParser()
    {
        AssertMatchesGeneral("SELECT rowid FROM t WHERE id = @id", P("@id", 1));
        AssertMatchesGeneral("SELECT oid FROM t WHERE id = @id", P("@id", 1));
        AssertMatchesGeneral("SELECT _rowid_ FROM t WHERE id = @id", P("@id", 1));
        AssertMatchesGeneral("SELECT * FROM t WHERE rowid = @id", P("@id", 1));
    }

    [Fact]
    public void HiddenStorageColumns_MatchesGeneralParser()
    {
        AssertMatchesGeneral("SELECT _rowid FROM t WHERE id = @id", P("@id", 1));
        AssertMatchesGeneral("SELECT __scdb_vrowid FROM t WHERE id = @id", P("@id", 1));
        AssertMatchesGeneral("SELECT * FROM t WHERE _rowid = @id", P("@id", 1));
        AssertMatchesGeneral("SELECT * FROM t WHERE __scdb_vrowid = @id", P("@id", 1));
    }

    [Fact]
    public void TemporalValues_MatchesGeneralParser()
    {
        var rows = db.ExecuteQuery("SELECT created FROM t WHERE id = @id", P("@id", 1));
        var row = Assert.Single(rows);
        Assert.Equal("2026-12-30 10:20:30", Normalize(row["created"]));
        AssertMatchesGeneral("SELECT created FROM t WHERE id = @id", P("@id", 1));
        AssertMatchesGeneral("SELECT created FROM t WHERE id = @id", P("@id", 2));
        AssertMatchesGeneral("SELECT * FROM t ORDER BY id", parameters: null);
    }

    [Fact]
    public void NonBinaryCollation_MatchesGeneralParser()
    {
        AssertMatchesGeneral("SELECT * FROM t WHERE name = 'alpha'", parameters: null);
        AssertMatchesGeneral("SELECT id FROM t WHERE name = 'BETA'", parameters: null);
        AssertMatchesGeneral("SELECT * FROM t WHERE note = @note", P("@note", "x"));

        // Parameterized NOCASE comparison: the cached path must follow SQLite's declared column collation (1 row).
        // (The general parameterized AST route has its own pre-existing collation gap; the simple path falls back to
        // the collation-aware table scan, which is the SQLite reference result.)
        var rows = db.ExecuteQuery("SELECT * FROM t WHERE name = @name", P("@name", "alpha"));
        Assert.Single(rows);
        Assert.Equal("Alpha", rows[0]["name"]);
    }

    [Fact]
    public void OrderByLimitOffset_MatchesGeneralParser()
    {
        AssertMatchesGeneral("SELECT * FROM t WHERE id = @id ORDER BY id", P("@id", 1));
        AssertMatchesGeneral("SELECT * FROM t ORDER BY id LIMIT 1 OFFSET 1", parameters: null);
        AssertMatchesGeneral("SELECT * FROM t WHERE id >= @id ORDER BY id LIMIT 1", P("@id", 1));
        AssertMatchesGeneral("SELECT * FROM t WHERE id = @id LIMIT 1 OFFSET 0", P("@id", 2));
    }

    [Fact]
    public void MissingAndUnboundParameters_MatchesGeneralParser()
    {
        AssertMatchesGeneral("SELECT * FROM t WHERE id = @missing", P("@other", 1));
        AssertMatchesGeneral("SELECT * FROM t WHERE id = ?", parameters: null);
        AssertMatchesGeneral("SELECT * FROM t WHERE id = ?", new Dictionary<string, object?>());
        AssertMatchesGeneral("SELECT * FROM t WHERE id = ?", P("0", 1));
    }
}
