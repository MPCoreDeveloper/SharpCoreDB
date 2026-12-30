// <copyright file="CollationWherePredicateParityTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Globalization;
using SharpCoreDB.Data.Provider;

namespace SharpCoreDB.Tests.Storage;

/// <summary>
/// Issue #1163: WHERE predicates on a column declared <c>COLLATE NOCASE</c> must compare case-insensitively in every
/// form (=, &lt;&gt;, &gt;=, IS / IS NOT, IN / NOT IN, BETWEEN, column-to-column) for SELECT, UPDATE and DELETE on both
/// layouts, with and without spaces, while an explicit COLLATE overrides the declared collation.
/// </summary>
public sealed class CollationWherePredicateParityTests : IDisposable
{
    private const string Password = "collation-where-parity-password";
    private const string SeedRows =
        "INSERT INTO t VALUES (1, 'X', 'x');" +
        "INSERT INTO t VALUES (2, 'x', 'x');" +
        "INSERT INTO t VALUES (3, 'y', 'Y');" +
        "INSERT INTO t VALUES (4, NULL, NULL);" +
        "INSERT INTO t VALUES (5, 'z', 'Z');";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_collation_where_{Guid.NewGuid():N}");

    public CollationWherePredicateParityTests() => Directory.CreateDirectory(_root);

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

    public static TheoryData<bool, string, string> Predicates => new()
    {
        { true, "a = 'x'", "1 2" },
        { false, "a = 'x'", "1 2" },
        { true, "a='x'", "1 2" },
        { false, "a='x'", "1 2" },
        { true, "a <> 'x'", "3 5" },
        { false, "a <> 'x'", "3 5" },
        { true, "a<>'x'", "3 5" },
        { false, "a<>'x'", "3 5" },
        { true, "a >= 'x'", "1 2 3 5" },
        { false, "a >= 'x'", "1 2 3 5" },
        { true, "a>='x'", "1 2 3 5" },
        { false, "a>='x'", "1 2 3 5" },
        { true, "a IS 'x'", "1 2" },
        { false, "a IS 'x'", "1 2" },
        { true, "a IS NOT 'x'", "3 4 5" },
        { false, "a IS NOT 'x'", "3 4 5" },
        { true, "a IN ('x','y')", "1 2 3" },
        { false, "a IN ('x','y')", "1 2 3" },
        { true, "a NOT IN ('x')", "3 5" },
        { false, "a NOT IN ('x')", "3 5" },
        { true, "a BETWEEN 'x' AND 'y'", "1 2 3" },
        { false, "a BETWEEN 'x' AND 'y'", "1 2 3" },
        { true, "a = b", "1 2 3 5" },
        { false, "a = b", "1 2 3 5" },
        { true, "b = a", "2" },
        { false, "b = a", "2" },
        { true, "a COLLATE BINARY = 'x'", "2" },
        { false, "a COLLATE BINARY = 'x'", "2" },
    };

    private (SharpCoreDBConnection Connection, string Path) Open(bool singleFile)
    {
        string dir = Path.Combine(_root, singleFile ? "sf" : "dir", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = singleFile ? Path.Combine(dir, "db.scdb") : Path.Combine(dir, "db");
        var connection = new SharpCoreDBConnection($"Path={path};Password={Password}");
        connection.Open();
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT COLLATE NOCASE, b TEXT)");
        foreach (var insert in SeedRows.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            Exec(connection, insert);
        }

        return (connection, path);
    }

    private static SharpCoreDBConnection Reopen(bool singleFile, string path)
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

    private static string Scalar(SharpCoreDBConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private static string SelectIds(SharpCoreDBConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var ids = new List<string>();
        while (reader.Read())
        {
            ids.Add(Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture) ?? string.Empty);
        }

        return string.Join(" ", ids);
    }

    [Theory]
    [MemberData(nameof(Predicates))]
    public void Select_NoCaseColumn_ReturnsTheSameRowsAsSqlite(bool singleFile, string predicate, string expected)
    {
        var (connection, _) = Open(singleFile);
        using var _ = connection;

        Assert.Equal(expected, SelectIds(connection, $"SELECT id FROM t WHERE {predicate} ORDER BY id"));
    }

    [Theory]
    [MemberData(nameof(Predicates))]
    public void Update_NoCaseColumn_ChangesExactlyTheRowsSqliteSelects(bool singleFile, string predicate, string expected)
    {
        var (connection, _) = Open(singleFile);
        using var _ = connection;

        Exec(connection, $"UPDATE t SET b = 'updated' WHERE {predicate}");
        Assert.Equal(expected, SelectIds(connection, "SELECT id FROM t WHERE b = 'updated' ORDER BY id"));
    }

    [Theory]
    [MemberData(nameof(Predicates))]
    public void Delete_NoCaseColumn_RemovesExactlyTheRowsSqliteSelects(bool singleFile, string predicate, string expected)
    {
        var (connection, path) = Open(singleFile);
        using (connection)
        {
            Exec(connection, $"DELETE FROM t WHERE {predicate}");
            var expectedRemaining = string.Join(" ", new[] { "1", "2", "3", "4", "5" }
                .Where(id => !expected.Split(' ').Contains(id)));
            Assert.Equal(expectedRemaining, SelectIds(connection, "SELECT id FROM t ORDER BY id"));
        }

        using var reopened = Reopen(singleFile, path);
        var expectedAgain = string.Join(" ", new[] { "1", "2", "3", "4", "5" }
            .Where(id => !expected.Split(' ').Contains(id)));
        Assert.Equal(expectedAgain, SelectIds(reopened, "SELECT id FROM t ORDER BY id"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReporterCase_SameCaseSpacingSelectsAndDeletesTheSameRowsAsSqlite(bool singleFile)
    {
        string dir = Path.Combine(_root, "reporter_" + (singleFile ? "sf" : "dir"), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = singleFile ? Path.Combine(dir, "db.scdb") : Path.Combine(dir, "db");
        using (var connection = new SharpCoreDBConnection($"Path={path};Password={Password}"))
        {
            connection.Open();
            Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT COLLATE NOCASE)");
            Exec(connection, "INSERT INTO t VALUES (1, 'X')");
            Exec(connection, "INSERT INTO t VALUES (2, 'x')");

            Assert.Equal("1 2", SelectIds(connection, "SELECT id FROM t WHERE a = 'x' ORDER BY id"));
            Assert.Equal("1 2", SelectIds(connection, "SELECT id FROM t WHERE a='x' ORDER BY id"));

            Exec(connection, "DELETE FROM t WHERE a<>'x'");
            Assert.Equal("1 2", SelectIds(connection, "SELECT id FROM t ORDER BY id"));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ParameterizedSelectAndUpdate_NoCaseColumn_UsesDeclaredCollation(bool singleFile)
    {
        var (connection, _) = Open(singleFile);
        using var _ = connection;

        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT COUNT(*) FROM t WHERE a = @p";
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@p";
            parameter.Value = "x";
            command.Parameters.Add(parameter);
            Assert.Equal(2L, Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture));
        }

        using (var command = connection.CreateCommand())
        {
            command.CommandText = "UPDATE t SET b = 'hit' WHERE a = @p";
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@p";
            parameter.Value = "x";
            command.Parameters.Add(parameter);
            Assert.Equal(2, command.ExecuteNonQuery());
        }

        Assert.Equal("1 2", SelectIds(connection, "SELECT id FROM t WHERE b = 'hit' ORDER BY id"));
    }
}
