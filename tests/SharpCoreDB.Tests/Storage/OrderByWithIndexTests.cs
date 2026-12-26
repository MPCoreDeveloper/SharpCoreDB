// <copyright file="OrderByWithIndexTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Globalization;
using SharpCoreDB.Data.Provider;

namespace SharpCoreDB.Tests.Storage;

/// <summary>
/// Issue #976 (outside review appendix E.14): a <c>SELECT … WHERE … ORDER BY …</c> returned the wrong order when an
/// index answered the <c>WHERE</c> and the select list held one column, and the right order without the index or with
/// two columns in the select list. The order must not depend on whether an index exists or how many columns are read.
/// </summary>
public sealed class OrderByWithIndexTests : IDisposable
{
    private const string Password = "orderby-index-password";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_orderby_index_{Guid.NewGuid():N}");

    public OrderByWithIndexTests() => Directory.CreateDirectory(_root);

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
            // cleanup best-effort
        }
    }

    private string PathFor(bool singleFile) => singleFile ? Path.Combine(_root, "oi.scdb") : Path.Combine(_root, "oi");

    private static SharpCoreDBConnection Open(string path)
    {
        var connection = new SharpCoreDBConnection($"Path={path};Password={Password}");
        connection.Open();
        return connection;
    }

    private static void Exec(SharpCoreDBConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static long[] Column(SharpCoreDBConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var values = new List<long>();
        while (reader.Read())
        {
            values.Add(Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture));
        }

        return [.. values];
    }

    private static void SeedWithIndex(string path)
    {
        using var connection = Open(path);
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, n INTEGER)");
        Exec(connection, "CREATE INDEX ix ON t(n)");
        Exec(connection, "INSERT INTO t VALUES (9,'q',7)");
        Exec(connection, "INSERT INTO t VALUES (5,'q',7)");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Select_IndexedWhereWithOrderBy_ReturnsRequestedOrder_BothLayouts(bool singleFile)
    {
        string path = PathFor(singleFile);
        SeedWithIndex(path);

        using var connection = Open(path);
        Assert.Equal([5L, 9L], Column(connection, "SELECT id FROM t WHERE n = 7 ORDER BY id"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Select_IndexedWhereWithOrderBy_TwoColumns_SameOrder_BothLayouts(bool singleFile)
    {
        string path = PathFor(singleFile);
        SeedWithIndex(path);

        using var connection = Open(path);
        Assert.Equal([5L, 9L], Column(connection, "SELECT id, a FROM t WHERE n = 7 ORDER BY id"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Select_IndexedWhereWithOrderByDesc_ReturnsRequestedOrder_BothLayouts(bool singleFile)
    {
        string path = PathFor(singleFile);
        SeedWithIndex(path);

        using var connection = Open(path);
        Assert.Equal([9L, 5L], Column(connection, "SELECT id FROM t WHERE n = 7 ORDER BY id DESC"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Select_IndexedWhereWithOrderByAndLimit_ReturnsFirstRow_BothLayouts(bool singleFile)
    {
        string path = PathFor(singleFile);
        SeedWithIndex(path);

        using var connection = Open(path);
        Assert.Equal([5L], Column(connection, "SELECT id FROM t WHERE n = 7 ORDER BY id LIMIT 1"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Select_NoIndexWithOrderBy_ReturnsRequestedOrder_BothLayouts(bool singleFile)
    {
        string path = PathFor(singleFile);

        using var connection = Open(path);
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, n INTEGER)");
        Exec(connection, "INSERT INTO t VALUES (9,'q',7)");
        Exec(connection, "INSERT INTO t VALUES (5,'q',7)");

        Assert.Equal([5L, 9L], Column(connection, "SELECT id FROM t WHERE n = 7 ORDER BY id"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Select_IndexCreatedAfterRows_OrderByStillTheRequestedOne_BothLayouts(bool singleFile)
    {
        string path = PathFor(singleFile);

        using var connection = Open(path);
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, n INTEGER)");
        Exec(connection, "INSERT INTO t VALUES (9,'q',7)");
        Exec(connection, "INSERT INTO t VALUES (5,'q',7)");
        Exec(connection, "CREATE INDEX ix ON t(n)");

        Assert.Equal([5L, 9L], Column(connection, "SELECT id FROM t WHERE n = 7 ORDER BY id"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Select_IndexedColumnUpdated_OrderByStillTheRequestedOne_BothLayouts(bool singleFile)
    {
        string path = PathFor(singleFile);

        using var connection = Open(path);
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, n INTEGER)");
        Exec(connection, "CREATE INDEX ix ON t(n)");
        Exec(connection, "INSERT INTO t VALUES (9,'q',7)");
        Exec(connection, "INSERT INTO t VALUES (5,'q',1)");
        Exec(connection, "UPDATE t SET n = 7 WHERE id = 5");

        Assert.Equal([5L, 9L], Column(connection, "SELECT id FROM t WHERE n = 7 ORDER BY id"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Select_IndexedWhereWithOrderByText_ReturnsSqliteBinaryOrder_BothLayouts(bool singleFile)
    {
        // SQLite's BINARY collation puts 'Z' (0x5A) before 'a' (0x61); the point-lookup fast path sorted text
        // with the machine's culture instead.
        string path = PathFor(singleFile);

        using var connection = Open(path);
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, b TEXT, n INTEGER)");
        Exec(connection, "CREATE INDEX ix ON t(n)");
        Exec(connection, "INSERT INTO t VALUES (1,'Z',7)");
        Exec(connection, "INSERT INTO t VALUES (2,'a',7)");

        Assert.Equal([1L, 2L], Column(connection, "SELECT id FROM t WHERE n = 7 ORDER BY b"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Select_IndexedWhereWithOrderBy_AfterReopen_ReturnsRequestedOrder_BothLayouts(bool singleFile)
    {
        string path = PathFor(singleFile);
        SeedWithIndex(path);

        using var reopened = Open(path);
        Assert.Equal([5L, 9L], Column(reopened, "SELECT id FROM t WHERE n = 7 ORDER BY id"));
    }
}
