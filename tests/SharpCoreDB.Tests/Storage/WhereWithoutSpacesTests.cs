// <copyright file="WhereWithoutSpacesTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Globalization;
using SharpCoreDB.Data.Provider;

namespace SharpCoreDB.Tests.Storage;

/// <summary>
/// Issue #1003: on the directory layout a comparison written without spaces around the operator (<c>WHERE n&lt;20</c>)
/// was not evaluated — it matched no row without an error, while <c>WHERE n &lt; 20</c> was correct; with <c>NOT</c>
/// the opposite happened (<c>DELETE FROM t WHERE NOT n&lt;20</c> deleted every row). The whitespace splitter kept
/// <c>n&lt;20</c> as one token and the truth test read the whole token as a column name. The answers below are
/// SQLite's for the seeded table (1, 10), (2, 20), (3, 30).
/// </summary>
public sealed class WhereWithoutSpacesTests : IDisposable
{
    private const string Password = "where-without-spaces-password";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_where_nospace_{Guid.NewGuid():N}");

    public WhereWithoutSpacesTests() => Directory.CreateDirectory(_root);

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

    private SharpCoreDBConnection Open(bool singleFile, string name)
    {
        string dir = Path.Combine(_root, name);
        Directory.CreateDirectory(dir);
        string path = singleFile ? Path.Combine(dir, "ws.scdb") : Path.Combine(dir, "ws");
        var connection = new SharpCoreDBConnection($"Path={path};Password={Password}");
        connection.Open();
        Seed(connection);
        return connection;
    }

    private static void Seed(SharpCoreDBConnection connection)
    {
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, n INTEGER)");
        Exec(connection, "INSERT INTO t (id, n) VALUES (1, 10)");
        Exec(connection, "INSERT INTO t (id, n) VALUES (2, 20)");
        Exec(connection, "INSERT INTO t (id, n) VALUES (3, 30)");
    }

    private static void Exec(SharpCoreDBConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static long Scalar(SharpCoreDBConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static string Rows(SharpCoreDBConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, n FROM t ORDER BY id";
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
        {
            rows.Add($"{Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture)}:{Convert.ToInt64(reader.GetValue(1), CultureInfo.InvariantCulture)}");
        }

        return string.Join(",", rows);
    }

    [Theory]
    [InlineData(true, "n<20", 1)]
    [InlineData(false, "n<20", 1)]
    [InlineData(true, "n>20", 1)]
    [InlineData(false, "n>20", 1)]
    [InlineData(true, "n>=20", 2)]
    [InlineData(false, "n>=20", 2)]
    [InlineData(true, "n<=20", 2)]
    [InlineData(false, "n<=20", 2)]
    [InlineData(true, "n<>20", 2)]
    [InlineData(false, "n<>20", 2)]
    [InlineData(true, "n!=20", 2)]
    [InlineData(false, "n!=20", 2)]
    [InlineData(true, "n=20", 1)]
    [InlineData(false, "n=20", 1)]
    [InlineData(true, "t.n<20", 1)]
    [InlineData(false, "t.n<20", 1)]
    [InlineData(true, "\"n\"<20", 1)]
    [InlineData(false, "\"n\"<20", 1)]
    [InlineData(true, "n<20 AND id>0", 1)]
    [InlineData(false, "n<20 AND id>0", 1)]
    [InlineData(true, "n<20 OR id=3", 2)]
    [InlineData(false, "n<20 OR id=3", 2)]
    [InlineData(true, "n<20 AND (id<=1 OR id>=2)", 1)]
    [InlineData(false, "n<20 AND (id<=1 OR id>=2)", 1)]
    [InlineData(true, "NOT n<20", 2)]
    [InlineData(false, "NOT n<20", 2)]
    [InlineData(true, "NOT (n<20)", 2)]
    [InlineData(false, "NOT (n<20)", 2)]
    public void SelectCount_WithoutSpaces_GivesTheSqliteAnswer_BothLayouts(bool singleFile, string where, long expected)
    {
        using var connection = Open(singleFile, $"s_{Guid.NewGuid():N}");

        Assert.Equal(expected, Scalar(connection, $"SELECT COUNT(*) FROM t WHERE {where}"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Update_WithoutSpaces_UpdatesTheMatchingRow_BothLayouts(bool singleFile)
    {
        using var connection = Open(singleFile, $"u_{Guid.NewGuid():N}");

        Exec(connection, "UPDATE t SET n = 11 WHERE n<20");

        Assert.Equal("1:11,2:20,3:30", Rows(connection));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Delete_WithoutSpaces_DeletesTheMatchingRow_BothLayouts(bool singleFile)
    {
        using var connection = Open(singleFile, $"d_{Guid.NewGuid():N}");

        Exec(connection, "DELETE FROM t WHERE n<20");

        Assert.Equal("2:20,3:30", Rows(connection));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Delete_NotWithoutSpaces_DeletesTheRest_BothLayouts(bool singleFile)
    {
        using var connection = Open(singleFile, $"dn_{Guid.NewGuid():N}");

        Exec(connection, "DELETE FROM t WHERE NOT n<20");

        // NOT n<20 is n >= 20: rows 2 and 3 go, row 1 stays (SQLite leaves 1 row too).
        Assert.Equal("1:10", Rows(connection));
    }

    [Theory]
    [InlineData(false)]
    public void Delete_WithParameterWithoutSpaces_DeletesTheMatchingRow_BothLayouts(bool singleFile)
    {
        using var connection = Open(singleFile, $"dp_{Guid.NewGuid():N}");

        using (var command = connection.CreateCommand())
        {
            command.CommandText = "DELETE FROM t WHERE n<@p";
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@p";
            parameter.Value = 20;
            command.Parameters.Add(parameter);
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        Assert.Equal("2:20,3:30", Rows(connection));
    }

    [Theory]
    [InlineData(false)]
    public void UnknownInlinePredicate_IsRefused_NeverNoRowOrEveryRow(bool singleFile)
    {
        // The acceptance of #1003: a WHERE text the evaluator does not understand is refused (the same rule as
        // #977) — it never means "no row" or "every row". `n<<20` cannot be compiled as a comparison.
        using var connection = Open(singleFile, $"x_{Guid.NewGuid():N}");

        Assert.ThrowsAny<Exception>(() => Scalar(connection, "SELECT COUNT(*) FROM t WHERE n<<20"));
    }
}
