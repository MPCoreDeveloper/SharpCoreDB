// <copyright file="DanglingPredicateSyntaxTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Globalization;
using SharpCoreDB.Data.Provider;

namespace SharpCoreDB.Tests.Storage;

/// <summary>
/// Issue #977 (outside review E.4): a statement that stops in the middle — <c>DELETE FROM t WHERE n &gt; 15 AND</c>,
/// <c>WHERE (n &gt; 15</c> — was accepted and executed: the directory layout deleted the rows, a single file deleted
/// nothing, SQLite reports "incomplete input" and touches nothing. Both layouts must refuse it the same way.
/// </summary>
public sealed class DanglingPredicateSyntaxTests : IDisposable
{
    private const string Password = "dangling-predicate-password";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_dangling_{Guid.NewGuid():N}");

    public DanglingPredicateSyntaxTests() => Directory.CreateDirectory(_root);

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

    private string PathFor(bool singleFile) => singleFile ? Path.Combine(_root, "dp.scdb") : Path.Combine(_root, "dp");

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

    private static long Scalar(SharpCoreDBConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>Base table of the acceptance table: rows (1,'x',10), (2,'y',20), (3,'z',30).</summary>
    private static void Seed(SharpCoreDBConnection connection)
    {
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, n INTEGER)");
        Exec(connection, "INSERT INTO t VALUES (1,'x',10)");
        Exec(connection, "INSERT INTO t VALUES (2,'y',20)");
        Exec(connection, "INSERT INTO t VALUES (3,'z',30)");
    }

    private static void AssertRefused(SharpCoreDBConnection connection, string sql)
    {
        var error = Assert.ThrowsAny<Exception>(() => Exec(connection, sql));
        Assert.Contains("incomplete input", Flatten(error), StringComparison.OrdinalIgnoreCase);
    }

    private static string Flatten(Exception error) =>
        error.InnerException is null ? error.Message : error.Message + " | " + Flatten(error.InnerException);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Delete_DanglingAnd_IsRefusedAndDeletesNothing_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Seed(connection);

        AssertRefused(connection, "DELETE FROM t WHERE n > 15 AND");
        Assert.Equal(3L, Scalar(connection, "SELECT COUNT(*) FROM t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Update_DanglingAnd_IsRefusedAndChangesNothing_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Seed(connection);

        AssertRefused(connection, "UPDATE t SET n = 0 WHERE n > 15 AND");
        Assert.Equal(60L, Scalar(connection, "SELECT SUM(n) FROM t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Select_DanglingOr_IsRefused_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Seed(connection);

        AssertRefused(connection, "SELECT * FROM t WHERE n > 15 OR");
        Assert.Equal(3L, Scalar(connection, "SELECT COUNT(*) FROM t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Delete_UnbalancedParenthesis_IsRefused_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Seed(connection);

        AssertRefused(connection, "DELETE FROM t WHERE (n > 15");
        Assert.Equal(3L, Scalar(connection, "SELECT COUNT(*) FROM t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Delete_DanglingOperatorSymbol_IsRefused_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Seed(connection);

        AssertRefused(connection, "DELETE FROM t WHERE n >");
        Assert.Equal(3L, Scalar(connection, "SELECT COUNT(*) FROM t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Delete_InListWithoutClosingParenthesis_IsRefused_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Seed(connection);

        AssertRefused(connection, "DELETE FROM t WHERE n IN (15,");
        Assert.Equal(3L, Scalar(connection, "SELECT COUNT(*) FROM t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Delete_CompleteAndPredicate_IsStillExecuted_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Seed(connection);

        Exec(connection, "DELETE FROM t WHERE n > 15 AND n < 50");
        Assert.Equal(1L, Scalar(connection, "SELECT COUNT(*) FROM t"));
        Assert.Equal(10L, Scalar(connection, "SELECT SUM(n) FROM t"));
    }
}
