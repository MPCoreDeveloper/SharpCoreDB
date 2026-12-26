// <copyright file="CaseInDmlPredicateTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Globalization;
using SharpCoreDB.Data.Provider;

namespace SharpCoreDB.Tests.Storage;

/// <summary>
/// Issue #973 (outside review E.2): a <c>CASE</c> expression in the <c>WHERE</c> of a <c>DELETE</c> / <c>UPDATE</c>
/// matched no row on either layout while the identical predicate answered correctly in a <c>SELECT</c> — the DML
/// reported success with 0 rows affected. For any predicate the three statements must select the same rows.
/// </summary>
public sealed class CaseInDmlPredicateTests : IDisposable
{
    private const string Password = "case-predicate-password";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_case_dml_{Guid.NewGuid():N}");

    public CaseInDmlPredicateTests() => Directory.CreateDirectory(_root);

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

    private string PathFor(bool singleFile) => singleFile ? Path.Combine(_root, "cd.scdb") : Path.Combine(_root, "cd");

    private static SharpCoreDBConnection Open(string path)
    {
        var connection = new SharpCoreDBConnection($"Path={path};Password={Password}");
        connection.Open();
        return connection;
    }

    private static int Exec(SharpCoreDBConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteNonQuery();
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

    private static string JoinedText(SharpCoreDBConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var values = new List<string>();
        while (reader.Read())
        {
            values.Add(Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture) ?? string.Empty);
        }

        return string.Join(",", values);
    }

    /// <summary>Base table of the acceptance table: rows (1,'x',10), (2,'y',20), (3,'z',30).</summary>
    private static void Seed(SharpCoreDBConnection connection)
    {
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, n INTEGER)");
        Exec(connection, "INSERT INTO t VALUES (1,'x',10)");
        Exec(connection, "INSERT INTO t VALUES (2,'y',20)");
        Exec(connection, "INSERT INTO t VALUES (3,'z',30)");
    }

    private const string CasePredicate = "CASE WHEN n > 15 THEN 1 ELSE 0 END = 1";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Delete_CaseInPredicate_RemovesMatchingRows_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Seed(connection);

        Assert.Equal(2, Exec(connection, $"DELETE FROM t WHERE {CasePredicate}"));
        Assert.Equal([1L], Column(connection, "SELECT id FROM t ORDER BY id"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Update_CaseInPredicate_ChangesMatchingRows_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Seed(connection);

        Assert.Equal(2, Exec(connection, $"UPDATE t SET a = 'q' WHERE {CasePredicate}"));
        Assert.Equal("x,q,q", JoinedText(connection, "SELECT a FROM t ORDER BY id"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Select_CaseInPredicate_MatchesSameRowsAsDml_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Seed(connection);

        Assert.Equal([2L, 3L], Column(connection, $"SELECT id FROM t WHERE {CasePredicate} ORDER BY id"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Delete_CaseInPredicate_ReportsAffectedRows_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Seed(connection);
        Exec(connection, $"DELETE FROM t WHERE {CasePredicate}");

        Assert.Equal([2L], Column(connection, "SELECT CHANGES()"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Delete_CaseWithAndInside_RemovesMatchingRows_BothLayouts(bool singleFile)
    {
        // The AND belongs to the CASE's condition, not to the DELETE's predicate.
        using var connection = Open(PathFor(singleFile));
        Seed(connection);

        Assert.Equal(2, Exec(connection, "DELETE FROM t WHERE CASE WHEN n > 15 AND a <> 'q' THEN 1 ELSE 0 END = 1"));
        Assert.Equal([1L], Column(connection, "SELECT id FROM t ORDER BY id"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Delete_NestedCaseInPredicate_RemovesMatchingRows_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Seed(connection);

        Assert.Equal(1, Exec(connection,
            "DELETE FROM t WHERE CASE WHEN n > 25 THEN 0 WHEN n > 15 THEN CASE WHEN a = 'y' THEN 1 ELSE 0 END ELSE 0 END = 1"));
        Assert.Equal([1L, 3L], Column(connection, "SELECT id FROM t ORDER BY id"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Update_CaseInPredicate_WithIndexOnPredicateColumn_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Seed(connection);
        Exec(connection, "CREATE INDEX ix ON t(n)");

        Assert.Equal(2, Exec(connection, $"UPDATE t SET a = 'q' WHERE {CasePredicate}"));
        Assert.Equal("x,q,q", JoinedText(connection, "SELECT a FROM t ORDER BY id"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Delete_CaseInPredicate_InsideTransaction_RollbackRestoresRows_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Seed(connection);
        Exec(connection, "BEGIN");

        Assert.Equal(2, Exec(connection, $"DELETE FROM t WHERE {CasePredicate}"));
        Assert.Equal([1L], Column(connection, "SELECT id FROM t ORDER BY id"));
        Exec(connection, "ROLLBACK");
        Assert.Equal([1L, 2L, 3L], Column(connection, "SELECT id FROM t ORDER BY id"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Update_CaseInPredicate_AfterReopen_MatchesReference(bool singleFile)
    {
        string path = PathFor(singleFile);
        using (var connection = Open(path))
        {
            Seed(connection);
            Assert.Equal(2, Exec(connection, $"UPDATE t SET a = 'q' WHERE {CasePredicate}"));
        }

        using var reopened = Open(path);
        Assert.Equal("x,q,q", JoinedText(reopened, "SELECT a FROM t ORDER BY id"));
    }
}
