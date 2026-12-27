// <copyright file="MvccDdlExclusivityTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Globalization;
using SharpCoreDB.Data.Provider;

namespace SharpCoreDB.Tests.Mvcc;

/// <summary>
/// Issue #1017 (follow-up of #974): on the multi-writer (MVCC) layout DDL is exclusive (design §5 decision 4).
/// <c>DROP TABLE</c> inside an open MVCC transaction was refused by the store, while CREATE/DROP INDEX, CREATE/DROP
/// VIEW, CREATE TABLE and ALTER TABLE were accepted — and a <c>ROLLBACK</c> left them behind, because the single-writer
/// DDL transaction log does not see MVCC transactions. Every schema statement now answers the same refusal while a
/// transaction is open, and the statement succeeds again once the transaction is closed.
/// </summary>
public sealed class MvccDdlExclusivityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_mvcc_ddl_{Guid.NewGuid():N}");

    public MvccDdlExclusivityTests() => Directory.CreateDirectory(_root);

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

    private string NewPath() => Path.Combine(_root, $"db_{Guid.NewGuid():N}");

    private static SharpCoreDBConnection Open(string path)
    {
        var connection = new SharpCoreDBConnection($"Path={path};Password=mvcc-ddl-password;ConcurrencyMode=MultiWriter");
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

    private static string Flatten(Exception exception)
    {
        var messages = new List<string>();
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            messages.Add(current.Message);
        }

        return string.Join(" | ", messages);
    }

    /// <summary>Base table: (1, 10). Also creates the objects the DROP statements remove.</summary>
    private static void Seed(SharpCoreDBConnection connection)
    {
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, n INTEGER)");
        Exec(connection, "INSERT INTO t (id, n) VALUES (1, 10)");
        Exec(connection, "CREATE INDEX ix_pre ON t (n)");
        Exec(connection, "CREATE VIEW v_pre AS SELECT id, n FROM t");
    }

    public static TheoryData<string, string> RefusedStatements => new()
    {
        { "CREATE TABLE u (x INTEGER PRIMARY KEY)", "CREATE TABLE" },
        { "CREATE INDEX ix_t_n ON t (n)", "CREATE INDEX" },
        { "DROP INDEX ix_pre", "DROP INDEX" },
        { "CREATE VIEW v AS SELECT id, n FROM t", "CREATE VIEW" },
        { "DROP VIEW v_pre", "DROP VIEW" },
        { "ALTER TABLE t ADD COLUMN c INTEGER", "ALTER TABLE" },
        { "DROP TABLE t", "DROP TABLE" },
    };

    [Theory]
    [MemberData(nameof(RefusedStatements))]
    public void SchemaStatement_InAnOpenMvccTransaction_IsRefused(string statement, string label)
    {
        var path = NewPath();
        using var connection = Open(path);
        Seed(connection);

        Exec(connection, "BEGIN");
        var error = Assert.ThrowsAny<Exception>(() => Exec(connection, statement));
        Exec(connection, "ROLLBACK");

        var text = Flatten(error);
        Assert.Contains($"{label} on the MVCC store needs no open transaction or snapshot (DDL is exclusive).", text, StringComparison.Ordinal);
    }

    [Fact]
    public void SchemaStatements_AfterTheTransactionClosed_Succeed()
    {
        var path = NewPath();
        using (var connection = Open(path))
        {
            Seed(connection);

            Exec(connection, "BEGIN");
            Exec(connection, "ROLLBACK");

            // The same statements the transaction refused are accepted once no transaction is open (ALTER TABLE on an
            // MVCC table has no implementation yet and is not part of this rule).
            Exec(connection, "CREATE INDEX ix_t_n ON t (n)");
            Exec(connection, "CREATE VIEW v AS SELECT id, n FROM t");

            Assert.Equal(1L, Scalar(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'ix_t_n'"));
            Assert.Equal(1L, Scalar(connection, "SELECT COUNT(*) FROM sqlite_master WHERE type = 'view' AND name = 'v'"));
        }
    }
}
