// <copyright file="DataParityIssue1161Tests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Globalization;
using SharpCoreDB.Data.Provider;

namespace SharpCoreDB.Tests.Storage;

/// <summary>
/// Issue #1161: parameterized UPDATE skipped foreign-key validation/cascades, and the directory primary-key fast path
/// threw on a key parameter of another type or an overflowing value instead of matching no row as SQLite does.
/// </summary>
public sealed class DataParityIssue1161Tests : IDisposable
{
    private const string Password = "data-parity-1161-password";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_issue1161_{Guid.NewGuid():N}");

    public DataParityIssue1161Tests() => Directory.CreateDirectory(_root);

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
        string dir = Path.Combine(_root, singleFile ? "sf" : "dir", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string path = singleFile ? Path.Combine(dir, "db.scdb") : Path.Combine(dir, "db");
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

    private static int ExecWithParameters(SharpCoreDBConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }

        return command.ExecuteNonQuery();
    }

    private static string Rows(SharpCoreDBConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
        {
            rows.Add(string.Join(",", Enumerable.Range(0, reader.FieldCount)
                .Select(i => Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture))));
        }

        return string.Join(" ", rows);
    }

    private static void SeedForeignKeyTables(SharpCoreDBConnection connection)
    {
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, n INTEGER)");
        Exec(connection, "INSERT INTO t VALUES (1, 10)");
        Exec(connection, "INSERT INTO t VALUES (2, 20)");
        Exec(connection, "CREATE TABLE ch (id INTEGER PRIMARY KEY, r INTEGER REFERENCES t(id))");
        Exec(connection, "INSERT INTO ch VALUES (1, 2)");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ParameterizedUpdate_ChildForeignKeyMissingParent_IsRejected(bool singleFile)
    {
        using var connection = Open(singleFile);
        SeedForeignKeyTables(connection);

        Assert.ThrowsAny<Exception>(() =>
            ExecWithParameters(connection, "UPDATE ch SET r = @p WHERE id = 1", ("@p", 77)));
        Assert.Equal("1,2", Rows(connection, "SELECT id, r FROM ch"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ParameterizedUpdate_ParentKeyWithChild_IsRejected(bool singleFile)
    {
        using var connection = Open(singleFile);
        SeedForeignKeyTables(connection);

        Assert.ThrowsAny<Exception>(() =>
            ExecWithParameters(connection, "UPDATE t SET id = @p WHERE id = @q", ("@p", 9), ("@q", 2)));
        Assert.Equal("1,10 2,20", Rows(connection, "SELECT id, n FROM t ORDER BY id"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ParameterizedUpdate_ParentKeyWithCascade_UpdatesTheChild(bool singleFile)
    {
        using var connection = Open(singleFile);
        Exec(connection, "CREATE TABLE parent (id INTEGER PRIMARY KEY, n INTEGER)");
        Exec(connection, "INSERT INTO parent VALUES (1, 10)");
        Exec(connection, "INSERT INTO parent VALUES (2, 20)");
        Exec(connection, "CREATE TABLE child (id INTEGER PRIMARY KEY, r INTEGER REFERENCES parent(id) ON UPDATE CASCADE)");
        Exec(connection, "INSERT INTO child VALUES (1, 2)");

        ExecWithParameters(connection, "UPDATE parent SET id = @p WHERE id = @q", ("@p", 9), ("@q", 2));

        Assert.Equal("1,10 9,20", Rows(connection, "SELECT id, n FROM parent ORDER BY id"));
        Assert.Equal("1,9", Rows(connection, "SELECT id, r FROM child"));
    }

    public static TheoryData<bool, object> MismatchedKeyParameters => new()
    {
        { true, 1.5 },
        { false, 1.5 },
        { true, 2.4m },
        { false, 2.4m },
        { true, "x" },
        { false, "x" },
        { true, "" },
        { false, "" },
        { true, 3000000000L },
        { false, 3000000000L },
    };

    [Theory]
    [MemberData(nameof(MismatchedKeyParameters))]
    public void ParameterizedUpdateAndDelete_KeyParameterOfAnotherType_MatchesNoRow(bool singleFile, object key)
    {
        using var connection = Open(singleFile);
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, n INTEGER)");
        Exec(connection, "INSERT INTO t VALUES (1, 10)");
        Exec(connection, "INSERT INTO t VALUES (2, 20)");

        Assert.Equal(0, ExecWithParameters(connection, "UPDATE t SET n = 99 WHERE id = @p", ("@p", key)));
        Assert.Equal("1,10 2,20", Rows(connection, "SELECT id, n FROM t ORDER BY id"));

        Assert.Equal(0, ExecWithParameters(connection, "DELETE FROM t WHERE id = @p", ("@p", key)));
        Assert.Equal("1,10 2,20", Rows(connection, "SELECT id, n FROM t ORDER BY id"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ParameterizedUpdateAndDelete_KeyParameterOfTheKeyType_StillAffectsTheRow(bool singleFile)
    {
        using var connection = Open(singleFile);
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, n INTEGER)");
        Exec(connection, "INSERT INTO t VALUES (1, 10)");
        Exec(connection, "INSERT INTO t VALUES (2, 20)");

        Assert.Equal(1, ExecWithParameters(connection, "UPDATE t SET n = 99 WHERE id = @p", ("@p", 2)));
        Assert.Equal("1,10 2,99", Rows(connection, "SELECT id, n FROM t ORDER BY id"));

        Assert.Equal(1, ExecWithParameters(connection, "DELETE FROM t WHERE id = @p", ("@p", 2L)));
        Assert.Equal("1,10", Rows(connection, "SELECT id, n FROM t ORDER BY id"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ParameterizedUpdate_RealKeyWithTextParameter_MatchesNoRowWithoutError(bool singleFile)
    {
        using var connection = Open(singleFile);
        Exec(connection, "CREATE TABLE rk (id REAL PRIMARY KEY, n INTEGER)");
        Exec(connection, "INSERT INTO rk VALUES (1.5, 10)");

        Assert.Equal(0, ExecWithParameters(connection, "UPDATE rk SET n = 99 WHERE id = @p", ("@p", "x")));
        Assert.Equal("1.5,10", Rows(connection, "SELECT id, n FROM rk"));
    }
}
