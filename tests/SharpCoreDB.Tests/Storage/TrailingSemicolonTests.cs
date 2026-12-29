// <copyright file="TrailingSemicolonTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Globalization;
using SharpCoreDB.Data.Provider;

namespace SharpCoreDB.Tests.Storage;

/// <summary>
/// Issue #1096: a trailing <c>;</c> stayed attached to the last WHERE value, so <c>WHERE id = 1;</c> compared against
/// the text <c>"1;"</c> and returned no row, while <c>WHERE n &lt; @p;</c> returned every row and
/// <c>UPDATE … WHERE id &lt; 2;</c> changed all rows — on both layouts. The statement normalisation now removes the
/// terminator once where the statement enters the engine.
/// </summary>
public sealed class TrailingSemicolonTests : IDisposable
{
    private const string Password = "trailing-semicolon-password";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_semicolon_{Guid.NewGuid():N}");

    public TrailingSemicolonTests() => Directory.CreateDirectory(_root);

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

    private SharpCoreDBConnection Open(bool singleFile)
    {
        string dir = Path.Combine(_root, singleFile ? "sf" : "dir");
        Directory.CreateDirectory(dir);
        string path = singleFile ? Path.Combine(dir, "db.scdb") : Path.Combine(dir, "db");
        var connection = new SharpCoreDBConnection($"Path={path};Password={Password}");
        connection.Open();
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, n INTEGER)");
        Exec(connection, "INSERT INTO t VALUES (1,'x',10)");
        Exec(connection, "INSERT INTO t VALUES (2,'y',20)");
        Exec(connection, "INSERT INTO t VALUES (3,'z',30)");
        return connection;
    }

    private static void Exec(SharpCoreDBConnection connection, string sql, Dictionary<string, object?>? parameters = null)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        AddParameters(command, parameters);
        command.ExecuteNonQuery();
    }

    private static string SelectIds(SharpCoreDBConnection connection, string sql, Dictionary<string, object?>? parameters = null)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        AddParameters(command, parameters);
        using var reader = command.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read())
        {
            ids.Add(Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture) ?? string.Empty);
        }

        return string.Join(" ", ids);
    }

    private static void AddParameters(System.Data.Common.DbCommand command, Dictionary<string, object?>? parameters)
    {
        if (parameters is null)
        {
            return;
        }

        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value!;
            command.Parameters.Add(parameter);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Select_WithTrailingSemicolon_ReturnsTheSameRowsAsWithout(bool singleFile)
    {
        using var connection = Open(singleFile);

        Assert.Equal("1", SelectIds(connection, "SELECT id FROM t WHERE id = 1;"));
        Assert.Equal("1", SelectIds(connection, "SELECT id FROM t WHERE id = 1 ;  "));
        Assert.Equal("123", SelectIds(connection, "SELECT id FROM t ORDER BY id;").Replace(" ", string.Empty));
        Assert.Equal("3", SelectIds(connection, "SELECT COUNT(*) FROM t;"));
        Assert.Equal("1", SelectIds(connection, "SELECT id FROM t WHERE id = @p;", new() { ["@p"] = 1 }));
        Assert.Equal("1", SelectIds(connection, "SELECT id FROM t WHERE n < @p;", new() { ["@p"] = 20 }));
    }

    [Theory]
    [InlineData(true, "n <= 10;", "1")]
    [InlineData(false, "n <= 10;", "1")]
    [InlineData(true, "n <> 10;", "2 3")]
    [InlineData(false, "n <> 10;", "2 3")]
    [InlineData(true, "n > 15;", "2 3")]
    [InlineData(false, "n > 15;", "2 3")]
    [InlineData(true, "a = 'x';", "1")]
    [InlineData(false, "a = 'x';", "1")]
    [InlineData(true, "a > 'x';", "2 3")]
    [InlineData(false, "a > 'x';", "2 3")]
    [InlineData(true, "n BETWEEN 5 AND 15;", "1")]
    [InlineData(false, "n BETWEEN 5 AND 15;", "1")]
    [InlineData(true, "n IN (10, 20);", "1 2")]
    [InlineData(false, "n IN (10, 20);", "1 2")]
    [InlineData(true, "n IS NULL;", "")]
    [InlineData(false, "n IS NULL;", "")]
    [InlineData(true, "a LIKE 'x';", "1")]
    [InlineData(false, "a LIKE 'x';", "1")]
    public void Select_WherePredicateWithTrailingSemicolon_MatchesSqlite(bool singleFile, string predicate, string expected)
    {
        using var connection = Open(singleFile);

        Assert.Equal(expected, SelectIds(connection, $"SELECT id FROM t WHERE {predicate}"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UpdateAndDelete_WithTrailingSemicolon_AffectOnlyTheMatchingRows(bool singleFile)
    {
        using var connection = Open(singleFile);

        Exec(connection, "UPDATE t SET a = 'changed' WHERE id < 2;");
        Assert.Equal("1:changed 2:y 3:z", ReadRows(connection));
        Exec(connection, "DELETE FROM t WHERE id = 2;");
        Assert.Equal("1:changed 3:z", ReadRows(connection));
    }

    private static string ReadRows(SharpCoreDBConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, a FROM t ORDER BY id";
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
        {
            rows.Add($"{Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture)}:{Convert.ToString(reader.GetValue(1), CultureInfo.InvariantCulture)}");
        }

        return string.Join(" ", rows);
    }
}
