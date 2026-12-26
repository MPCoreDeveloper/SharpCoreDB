// <copyright file="CreateUniqueIndexDuplicatesTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Globalization;
using SharpCoreDB.Data.Provider;

namespace SharpCoreDB.Tests.Storage;

/// <summary>
/// Issue #978 (outside review E.5): on the directory layout <c>CREATE UNIQUE INDEX</c> over existing duplicates
/// succeeded and left a "unique" index holding two rows with the same key — a declared constraint that was not
/// enforced, created by a statement that reported success. Single file and SQLite refuse it.
/// </summary>
public sealed class CreateUniqueIndexDuplicatesTests : IDisposable
{
    private const string Password = "unique-index-password";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_unique_idx_{Guid.NewGuid():N}");

    public CreateUniqueIndexDuplicatesTests() => Directory.CreateDirectory(_root);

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

    private string PathFor(bool singleFile) => singleFile ? Path.Combine(_root, "ui.scdb") : Path.Combine(_root, "ui");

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

    /// <summary>
    /// Asserts the statement is refused for the unique key. SQLite (and the single-file layout) say
    /// <c>UNIQUE constraint failed: t.a</c>; the directory layout's insert/update message is
    /// <c>Duplicate key value '…' violates unique constraint on …</c> — both are pinned by existing tests.
    /// </summary>
    private static Exception AssertUniqueRefused(SharpCoreDBConnection connection, string sql)
    {
        var error = Assert.ThrowsAny<Exception>(() => Exec(connection, sql));
        Assert.Contains("unique", Flatten(error), StringComparison.OrdinalIgnoreCase);
        return error;
    }

    private static string Flatten(Exception error) =>
        error.InnerException is null ? error.Message : error.Message + " | " + Flatten(error.InnerException);

    private static void SeedTwoWithSameA(SharpCoreDBConnection connection)
    {
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, n INTEGER)");
        Exec(connection, "INSERT INTO t VALUES (1,'x',10)");
        Exec(connection, "INSERT INTO t VALUES (2,'x',20)");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CreateUniqueIndex_OverExistingDuplicates_IsRefused_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        SeedTwoWithSameA(connection);

        AssertUniqueRefused(connection, "CREATE UNIQUE INDEX ux ON t(a)");
        Assert.Equal(2L, Scalar(connection, "SELECT COUNT(*) FROM t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CreateUniqueIndex_CompositeOverExistingDuplicates_IsRefused_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, n INTEGER)");
        Exec(connection, "INSERT INTO t VALUES (1,'x',10)");
        Exec(connection, "INSERT INTO t VALUES (2,'x',20)");
        Exec(connection, "INSERT INTO t VALUES (3,'x',10)");

        AssertUniqueRefused(connection, "CREATE UNIQUE INDEX ux ON t(a,n)");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CreateUniqueIndex_CompositeOverDistinctPairs_Succeeds_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        SeedTwoWithSameA(connection);

        Exec(connection, "CREATE UNIQUE INDEX ux ON t(a,n)");
        Assert.Equal(1L, Scalar(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'ux'"));

        // The composite key enforces itself: the same (a, n) pair is refused, a new pair is accepted.
        AssertUniqueRefused(connection, "INSERT INTO t VALUES (3,'x',10)");
        Exec(connection, "INSERT INTO t VALUES (4,'x',30)");
        Assert.Equal(3L, Scalar(connection, "SELECT COUNT(*) FROM t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Insert_DuplicateKeyAfterUniqueIndex_IsRefused_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, n INTEGER)");
        Exec(connection, "INSERT INTO t VALUES (1,'x',10)");
        Exec(connection, "INSERT INTO t VALUES (2,'y',20)");
        Exec(connection, "CREATE UNIQUE INDEX ux ON t(a)");

        AssertUniqueRefused(connection, "INSERT INTO t VALUES (3,'x',30)");
        Assert.Equal(2L, Scalar(connection, "SELECT COUNT(*) FROM t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CreateUniqueIndex_Refused_LeavesNoIndex_BothLayouts(bool singleFile)
    {
        string path = PathFor(singleFile);
        using (var connection = Open(path))
        {
            SeedTwoWithSameA(connection);
            AssertUniqueRefused(connection, "CREATE UNIQUE INDEX ux ON t(a)");
            Assert.Equal(0L, Scalar(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'ux'"));
        }

        using var reopened = Open(path);
        Assert.Equal(0L, Scalar(reopened, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'ux'"));
        Assert.Equal(2L, Scalar(reopened, "SELECT COUNT(*) FROM t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Update_DuplicateKeyAfterUniqueIndex_IsRefused_BothLayouts(bool singleFile)
    {
        using var connection = Open(PathFor(singleFile));
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, a TEXT, n INTEGER)");
        Exec(connection, "INSERT INTO t VALUES (1,'x',10)");
        Exec(connection, "INSERT INTO t VALUES (2,'y',20)");
        Exec(connection, "CREATE UNIQUE INDEX ux ON t(a)");

        AssertUniqueRefused(connection, "UPDATE t SET a = 'x' WHERE id = 2");
        Assert.Equal(1L, Scalar(connection, "SELECT COUNT(*) FROM t WHERE a = 'y'"));
    }
}
