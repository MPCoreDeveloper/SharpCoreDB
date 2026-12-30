// <copyright file="WherePredicateParityTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Globalization;
using SharpCoreDB.Data.Provider;

namespace SharpCoreDB.Tests.Storage;

/// <summary>
/// Issue #1098 (epic #989, step 1 — one predicate evaluator for both layouts and every statement kind). The table
/// below is SQLite's answer for the seeded rows (1,'x',10), (2,'y',20), (3,'z',30), (4,'q',NULL), (5,'w',0): IS / IS NOT
/// with a value, arithmetic operands written with and without spaces, NOT of a numeric value and of NULL, compound
/// conditions missing spaces around OR, unary plus, a floating literal and a parenthesised negation. Before the fix
/// directory storage read several of them as an unknown operator (matching every non-NULL row), refused the unspaced
/// OR, and its UPDATE fast path looked up <c>1e1</c> / <c>-(-10)</c> by the raw text as an index key; single-file
/// storage read <c>n&lt;20 IS 1</c>, <c>+n = 10</c>, NOT n and the unspaced compounds wrong.
/// </summary>
public sealed class WherePredicateParityTests : IDisposable
{
    private const string Password = "where-predicate-parity-password";
    private const string InsertRows =
        "INSERT INTO t VALUES (1,'x',10); INSERT INTO t VALUES (2,'y',20); INSERT INTO t VALUES (3,'z',30); " +
        "INSERT INTO t VALUES (4,'q',NULL); INSERT INTO t VALUES (5,'w',0);";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_where_parity_{Guid.NewGuid():N}");

    public WherePredicateParityTests() => Directory.CreateDirectory(_root);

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
        { true, "n IS 10", "1" },
        { false, "n IS 10", "1" },
        { true, "n IS NOT 10", "2 3 4 5" },
        { false, "n IS NOT 10", "2 3 4 5" },
        { true, "a IS NOT 'x'", "2 3 4 5" },
        { false, "a IS NOT 'x'", "2 3 4 5" },
        { true, "n-10", "2 3 5" },
        { false, "n-10", "2 3 5" },
        { true, "n - 10", "2 3 5" },
        { false, "n - 10", "2 3 5" },
        { true, "NOT (n-10)", "1" },
        { false, "NOT (n-10)", "1" },
        { true, "NOT (n - 10)", "1" },
        { false, "NOT (n - 10)", "1" },
        { true, "n<20 IS 1", "1 5" },
        { false, "n<20 IS 1", "1 5" },
        { true, "n < 20 IS 1", "1 5" },
        { false, "n < 20 IS 1", "1 5" },
        { true, "+n = 10", "1" },
        { false, "+n = 10", "1" },
        { true, "+n=10", "1" },
        { false, "+n=10", "1" },
        { true, "a='x'OR a='y'", "1 2" },
        { false, "a='x'OR a='y'", "1 2" },
        { true, "((n<20)OR(n>25))", "1 3 5" },
        { false, "((n<20)OR(n>25))", "1 3 5" },
        { true, "NOT n", "5" },
        { false, "NOT n", "5" },
        { true, "n = 1e1", "1" },
        { false, "n = 1e1", "1" },
        { true, "n = -(-10)", "1" },
        { false, "n = -(-10)", "1" },
    };

    private (SharpCoreDBConnection Connection, string Path) Open(bool singleFile)
    {
        string dir = Path.Combine(_root, singleFile ? "sf" : "dir");
        Directory.CreateDirectory(dir);
        string path = singleFile ? Path.Combine(dir, "db.scdb") : Path.Combine(dir, "db");
        var connection = new SharpCoreDBConnection($"Path={path};Password={Password}");
        connection.Open();
        // Issue #1163: the text column also runs with COLLATE NOCASE so these parity cases exercise declared collations.
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT COLLATE NOCASE, n INTEGER)");
        foreach (var insert in InsertRows.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            Exec(connection, insert);
        }

        return (connection, path);
    }

    private SharpCoreDBConnection Reopen(bool singleFile, string path)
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
    public void Select_WherePredicate_ReturnsTheSameRowsAsSqlite(bool singleFile, string predicate, string expected)
    {
        var (connection, _) = Open(singleFile);
        using var _ = connection;

        Assert.Equal(expected, SelectIds(connection, $"SELECT id FROM t WHERE {predicate}"));
    }

    [Theory]
    [MemberData(nameof(Predicates))]
    public void Update_WherePredicate_ChangesExactlyTheRowsSqliteSelects(bool singleFile, string predicate, string expected)
    {
        var (connection, _) = Open(singleFile);
        using var _ = connection;

        Exec(connection, $"UPDATE t SET a = 'updated' WHERE {predicate}");
        Assert.Equal(expected, SelectIds(connection, "SELECT id FROM t WHERE a = 'updated' ORDER BY id"));
    }

    [Theory]
    [MemberData(nameof(Predicates))]
    public void Delete_WherePredicate_RemovesExactlyTheRowsSqliteSelects(bool singleFile, string predicate, string expected)
    {
        var (connection, path) = Open(singleFile);
        using (connection)
        {
            Exec(connection, $"DELETE FROM t WHERE {predicate}");
            var remaining = SelectIds(connection, "SELECT id FROM t ORDER BY id");
            var expectedRemaining = string.Join(" ", new[] { "1", "2", "3", "4", "5" }
                .Where(id => !expected.Split(' ').Contains(id)));
            Assert.Equal(expectedRemaining, remaining);
        }

        using var reopened = Reopen(singleFile, path);
        var expectedAgain = string.Join(" ", new[] { "1", "2", "3", "4", "5" }
            .Where(id => !expected.Split(' ').Contains(id)));
        Assert.Equal(expectedAgain, SelectIds(reopened, "SELECT id FROM t ORDER BY id"));
    }
}
