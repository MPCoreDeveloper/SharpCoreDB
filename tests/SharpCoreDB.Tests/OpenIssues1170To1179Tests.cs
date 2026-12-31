// <copyright file="OpenIssues1170To1179Tests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Data.Provider;
using SharpCoreDB.EntityFrameworkCore;
using SharpCoreDB.Interfaces;
using Xunit;

/// <summary>
/// Regression tests for the black-box differential findings tracked as issues #1170 and #1172-#1179.
/// </summary>
public sealed class OpenIssues1170To1179Tests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _root;

    public OpenIssues1170To1179Tests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _root = Path.Combine(Path.GetTempPath(), $"SCDB_OpenIssues_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    private IDatabase Open(bool singleFile, string name, SqlDialectKind dialect = SqlDialectKind.Native)
    {
        var path = Path.Combine(_root, singleFile ? $"{name}.scdb" : name);
        return _factory.Create(path, "issue-password", false, new DatabaseConfig { SqlDialect = dialect });
    }

    private static void Dispose(IDatabase db) => db.DisposeAsync().AsTask().GetAwaiter().GetResult();

    // #1170: a NoEncryptMode database must reopen with the same config and password.
    [Fact]
    public async Task NoEncryptMode_ReopenWithSameConfigAndPassword_ReadsPersistedRow()
    {
        var path = Path.Combine(_root, "noencrypt_reopen.scdb");
        var config = new DatabaseConfig { SqlDialect = SqlDialectKind.Native, NoEncryptMode = true };

        await using (var db = (IDatabase)_factory.Create(path, "some-password", false, config, SecurityConfig.Default))
        {
            db.ExecuteSQL("CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
            db.ExecuteSQL("INSERT INTO t VALUES (1, 'persisted')");
        }

        await using var reopen = (IDatabase)_factory.Create(path, "some-password", false, config, SecurityConfig.Default);
        var rows = reopen.ExecuteQuery("SELECT v FROM t");
        Assert.Equal("persisted", Convert.ToString(Assert.Single(rows)["v"]));
    }

    // #1172: length() counts Unicode code points and stops at the first NUL, as SQLite does.
    [Theory]
    [InlineData(true, SqlDialectKind.Native)]
    [InlineData(false, SqlDialectKind.Native)]
    [InlineData(true, SqlDialectKind.Sqlite)]
    [InlineData(true, SqlDialectKind.Postgres)]
    [InlineData(true, SqlDialectKind.TSql)]
    public async Task Length_SpecialCharacters_MatchesSqlite(bool singleFile, SqlDialectKind dialect)
    {
        await using var db = Open(singleFile, "length_special", dialect);
        db.ExecuteSQL("CREATE TABLE strt (id INTEGER PRIMARY KEY, s TEXT)");
        db.ExecuteSQL("INSERT INTO strt VALUES (1, 'it''s a quote')");
        db.ExecuteSQL("INSERT INTO strt VALUES (2, 'double \"quote\" inside')");
        db.ExecuteSQL(@"INSERT INTO strt VALUES (3, 'back\slash')");
        db.ExecuteSQL("INSERT INTO strt VALUES (4, 'line1' || char(10) || 'line2')");
        db.ExecuteSQL("INSERT INTO strt VALUES (5, 'caf\u00e9 \u2615 \u65e5\u672c\u8a9e \U0001F680')");
        db.ExecuteSQL("INSERT INTO strt VALUES (6, char(0) || 'nullbyte')");
        db.ExecuteSQL("INSERT INTO strt VALUES (7, '')");

        var rows = db.ExecuteQuery("SELECT id, length(s) AS len FROM strt ORDER BY id");
        var lengths = rows.ToDictionary(r => Convert.ToInt64(r["id"]), r => Convert.ToInt64(r["len"]));
        Assert.Equal(12, lengths[1]);
        Assert.Equal(21, lengths[2]);
        Assert.Equal(10, lengths[3]);
        Assert.Equal(11, lengths[4]);
        Assert.Equal(12, lengths[5]);
        Assert.Equal(0, lengths[6]);
        Assert.Equal(0, lengths[7]);
    }

    // #1173: CREATE TABLE rejects duplicate column names.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateTable_DuplicateColumn_IsRejected(bool singleFile)
    {
        await using var db = Open(singleFile, "dup_col");
        var ex = Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("CREATE TABLE d (x INT, x INT)"));
        Assert.Contains("duplicate column name", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    // #1174: DROP TABLE on a missing table is an error unless IF EXISTS is specified.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DropTable_MissingTable_IsRejectedUnlessIfExists(bool singleFile)
    {
        await using var db = Open(singleFile, "drop_missing");
        var ex = Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("DROP TABLE also_missing"));
        Assert.True(
            ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) ||
            ex.Message.Contains("does not exist", StringComparison.OrdinalIgnoreCase),
            ex.Message);

        db.ExecuteSQL("DROP TABLE IF EXISTS also_missing");
    }

    // #1175: an unquoted reserved keyword cannot be a table name; a quoted one can.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateTable_UnquotedReservedKeyword_IsRejectedAndQuotedIsAccepted(bool singleFile)
    {
        await using var db = Open(singleFile, "reserved_name");
        var ex = Assert.ThrowsAny<Exception>(() => db.ExecuteSQL("CREATE TABLE order (x INT)"));
        Assert.Contains("syntax error", ex.Message, StringComparison.OrdinalIgnoreCase);

        db.ExecuteSQL("CREATE TABLE \"order\" (x INT)");
        db.ExecuteSQL("INSERT INTO \"order\" (x) VALUES (7)");
        var rows = db.ExecuteQuery("SELECT x FROM \"order\"");
        Assert.Equal(7L, Convert.ToInt64(Assert.Single(rows)["x"]));
    }

    // #1175: every keyword SQLite refuses as an unquoted table name is rejected here as well.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreateTable_AllSqliteReservedKeywords_AreRejected(bool singleFile)
    {
        string[] reserved =
        [
            "SELECT", "FROM", "WHERE", "JOIN", "ON", "USING", "GROUP", "HAVING", "ORDER", "LIMIT",
            "UNION", "INTERSECT", "EXCEPT", "RETURNING",
            "AND", "OR", "NOT", "IS", "IN", "BETWEEN", "EXISTS",
            "CASE", "WHEN", "THEN", "ELSE", "DISTINCT", "ALL", "AS",
            "VALUES", "INSERT", "INTO", "UPDATE", "DELETE", "SET", "CREATE", "TABLE", "DROP", "ALTER",
            "INDEX", "PRIMARY", "FOREIGN", "CONSTRAINT", "REFERENCES", "UNIQUE", "CHECK", "DEFAULT",
        ];

        await using var db = Open(singleFile, "all_reserved");
        foreach (var keyword in reserved)
        {
            var ex = Assert.ThrowsAny<Exception>(() => db.ExecuteSQL($"CREATE TABLE {keyword} (x INT)"));
            Assert.Contains("syntax error", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    // #1176: redundant nested parentheses around a literal SELECT expression evaluate normally.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Select_NestedParentheses_ReturnsInnerValue(bool singleFile)
    {
        await using var db = Open(singleFile, "nested_parens");
        db.ExecuteSQL("SELECT (((((1)))))");
        var rows = db.ExecuteQuery("SELECT (((((1)))))");
        Assert.Equal(1L, Convert.ToInt64(Assert.Single(rows).Values.First()));
    }

    // #1177: unnamed aggregate and expression columns use the SQLite canonical source expression text.
    [Theory]
    [InlineData(true, SqlDialectKind.Native)]
    [InlineData(false, SqlDialectKind.Native)]
    [InlineData(true, SqlDialectKind.Sqlite)]
    [InlineData(true, SqlDialectKind.Postgres)]
    [InlineData(true, SqlDialectKind.TSql)]
    public async Task ImplicitResultColumnNames_MatchSqliteExpressionText(bool singleFile, SqlDialectKind dialect)
    {
        await using var db = Open(singleFile, "implicit_names", dialect);
        db.ExecuteSQL("CREATE TABLE gt (v TEXT, n INTEGER)");
        db.ExecuteSQL("INSERT INTO gt VALUES ('a', 1)");
        db.ExecuteSQL("INSERT INTO gt VALUES ('a', NULL)");
        db.ExecuteSQL("INSERT INTO gt VALUES (NULL, 2)");
        db.ExecuteSQL("INSERT INTO gt VALUES (NULL, NULL)");

        var grouped = db.ExecuteQuery("SELECT v, COUNT(*), SUM(n), MIN(n), MAX(n) FROM gt GROUP BY v ORDER BY v");
        Assert.Equal(
            ["v", "COUNT(*)", "SUM(n)", "MIN(n)", "MAX(n)"],
            grouped[0].Keys);

        var counted = db.ExecuteQuery("SELECT COUNT(*) FROM gt");
        Assert.Equal(["COUNT(*)"], counted[0].Keys);

        db.ExecuteSQL("CREATE TABLE ddl_keep (id INTEGER PRIMARY KEY, name TEXT, n INTEGER)");
        db.ExecuteSQL("INSERT INTO ddl_keep VALUES (1, NULL, 2)");
        var expressions = db.ExecuteQuery(
            "SELECT id, COALESCE(name, 'NA'), COALESCE(n, 0), CASE WHEN n > 0 THEN 'pos' ELSE 'nopos' END FROM ddl_keep");
        Assert.Equal(
            ["id", "COALESCE(name, 'NA')", "COALESCE(n, 0)", "CASE WHEN n > 0 THEN 'pos' ELSE 'nopos' END"],
            expressions[0].Keys);
    }

    // #1179: the official connection-string builder's Path= keyword is accepted by the EF Core provider.
    [Fact]
    public async Task EfCore_UseSharpCoreDB_AcceptsConnectionStringFromOfficialBuilder()
    {
        var path = Path.Combine(_root, "ef_path_keyword.scdb");
        var csb = new SharpCoreDBConnectionStringBuilder
        {
            Path = path,
            Password = "issue-password",
            Dialect = SqlDialectKind.Sqlite,
        };

        var options = new DbContextOptionsBuilder<Issue1179Context>()
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.CoreEventId.ManyServiceProvidersCreatedWarning))
            .UseSharpCoreDB(csb.ConnectionString)
            .Options;

        await using var context = new Issue1179Context(options);
        context.Database.EnsureCreated();
        context.Items.Add(new Issue1179Item { Id = 1, Name = "from-builder" });
        context.SaveChanges();

        Assert.Equal("from-builder", context.Items.Single().Name);
    }

    private sealed class Issue1179Context(DbContextOptions<Issue1179Context> options) : DbContext(options)
    {
        public DbSet<Issue1179Item> Items => Set<Issue1179Item>();
    }

    private sealed class Issue1179Item
    {
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;
    }

    // #1178: SharpCoreDB.Extensions declares its FluentMigrator runtime dependencies in its NuGet metadata.
    [Fact]
    public async Task ExtensionsPackage_DeclaresFluentMigratorRuntimeDependencies()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
        var csproj = Path.Combine(root, "src", "SharpCoreDB.Extensions", "SharpCoreDB.Extensions.csproj");
        var document = XDocument.Load(csproj);
        var references = document.Descendants("PackageReference")
            .Where(e => (string?)e.Attribute("Include") is string include && include.StartsWith("FluentMigrator", StringComparison.Ordinal))
            .ToList();

        Assert.Contains(references, e => (string?)e.Attribute("Include") == "FluentMigrator.Runner.Core");
        Assert.All(references, e =>
        {
            var privateAssets = (string?)e.Attribute("PrivateAssets");
            Assert.True(
                string.IsNullOrEmpty(privateAssets),
                $"FluentMigrator package {e.Attribute("Include")?.Value} must not be PrivateAssets=all");
        });
    }
}



