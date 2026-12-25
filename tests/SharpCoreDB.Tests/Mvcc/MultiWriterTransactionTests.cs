// <copyright file="MultiWriterTransactionTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Data.Provider;
using SharpCoreDB.Interfaces;

namespace SharpCoreDB.Tests.Mvcc;

/// <summary>
/// Issue #927: on a <c>MultiWriter</c> database used without the server, <c>ROLLBACK</c> undid nothing and reported no
/// error — every statement autocommitted, because the transaction ran through <c>BeginBatchUpdate</c>, whose loops
/// only touch <c>Table</c> instances and an <c>MvccTable</c> is not one. A transaction now opens on the MVCC store for
/// every embedded entry point: ADO.NET <c>BeginTransaction()</c>, SQL <c>BEGIN</c>, the engine API, and the EF Core
/// provider (<c>SharpCoreDB.EntityFrameworkCore.Tests</c>). These cases pin rollback, commit-survives-a-reopen,
/// isolation between two connections, two connections with their own transactions, and a connection that closes with
/// its transaction still open.
/// </summary>
public sealed class MultiWriterTransactionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_mw_tx_{Guid.NewGuid():N}");

    public MultiWriterTransactionTests() => Directory.CreateDirectory(_root);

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
        var connection = new SharpCoreDBConnection($"Path={path};Password=tx-password;ConcurrencyMode=MultiWriter");
        connection.Open();
        return connection;
    }

    private static Database OpenDatabase(string path) =>
        new(
            new ServiceCollection().AddSharpCoreDB().BuildServiceProvider(),
            path,
            "tx-password",
            config: new DatabaseConfig { ConcurrencyMode = ConcurrencyMode.MultiWriter });

    private static void Exec(SharpCoreDBConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static object? Scalar(SharpCoreDBConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static void Seed(SharpCoreDBConnection connection)
    {
        Exec(connection, "CREATE TABLE acc (id INTEGER PRIMARY KEY, n INTEGER)");
        Exec(connection, "INSERT INTO acc (id, n) VALUES (1, 100)");
    }

    [Fact]
    public void AdoNetBeginTransaction_Rollback_UndoesTheUpdateAndTheInsert()
    {
        var path = NewPath();
        using var connection = Open(path);
        Seed(connection);

        using (var transaction = connection.BeginTransaction())
        {
            Exec(connection, "UPDATE acc SET n = 0 WHERE id = 1");
            Exec(connection, "INSERT INTO acc (id, n) VALUES (2, 100)");
            transaction.Rollback();
        }

        Assert.Equal(1L, Convert.ToInt64(Scalar(connection, "SELECT COUNT(*) FROM acc")));
        Assert.Equal(100L, Convert.ToInt64(Scalar(connection, "SELECT n FROM acc WHERE id = 1")));
    }

    [Fact]
    public void AdoNetBeginTransaction_Commit_SurvivesAReopen()
    {
        var path = NewPath();
        using (var connection = Open(path))
        {
            Seed(connection);
            using var transaction = connection.BeginTransaction();
            Exec(connection, "UPDATE acc SET n = 7 WHERE id = 1");
            Exec(connection, "INSERT INTO acc (id, n) VALUES (2, 100)");
            transaction.Commit();
        }

        using var reopened = Open(path);
        Assert.Equal(2L, Convert.ToInt64(Scalar(reopened, "SELECT COUNT(*) FROM acc")));
        Assert.Equal(7L, Convert.ToInt64(Scalar(reopened, "SELECT n FROM acc WHERE id = 1")));
    }

    [Fact]
    public void AdoNetSqlBegin_Rollback_UndoesTheUpdateAndTheInsert()
    {
        var path = NewPath();
        using var connection = Open(path);
        Seed(connection);

        Exec(connection, "BEGIN");
        Exec(connection, "UPDATE acc SET n = 0 WHERE id = 1");
        Exec(connection, "INSERT INTO acc (id, n) VALUES (2, 100)");
        Exec(connection, "ROLLBACK");

        Assert.Equal(1L, Convert.ToInt64(Scalar(connection, "SELECT COUNT(*) FROM acc")));
        Assert.Equal(100L, Convert.ToInt64(Scalar(connection, "SELECT n FROM acc WHERE id = 1")));
    }

    [Fact]
    public void AdoNetSqlBegin_Commit_KeepsBothWrites()
    {
        var path = NewPath();
        using var connection = Open(path);
        Seed(connection);

        Exec(connection, "BEGIN");
        Exec(connection, "UPDATE acc SET n = 0 WHERE id = 1");
        Exec(connection, "INSERT INTO acc (id, n) VALUES (2, 100)");
        Exec(connection, "COMMIT");

        Assert.Equal(2L, Convert.ToInt64(Scalar(connection, "SELECT COUNT(*) FROM acc")));
        Assert.Equal(0L, Convert.ToInt64(Scalar(connection, "SELECT n FROM acc WHERE id = 1")));
    }

    [Fact]
    public void AnOpenTransaction_IsNotVisibleToASecondConnection_UntilCommit()
    {
        var path = NewPath();
        using var writer = Open(path);
        Seed(writer);

        using var transaction = writer.BeginTransaction();
        Exec(writer, "UPDATE acc SET n = 0 WHERE id = 1");
        Exec(writer, "INSERT INTO acc (id, n) VALUES (2, 100)");

        using var reader = Open(path);
        Assert.Equal(1L, Convert.ToInt64(Scalar(reader, "SELECT COUNT(*) FROM acc")));
        Assert.Equal(100L, Convert.ToInt64(Scalar(reader, "SELECT n FROM acc WHERE id = 1")));

        transaction.Commit();
        Assert.Equal(2L, Convert.ToInt64(Scalar(reader, "SELECT COUNT(*) FROM acc")));
    }

    [Fact]
    public void TwoConnections_HoldTheirOwnTransactions_AndBothCommit()
    {
        var path = NewPath();
        using var first = Open(path);
        Seed(first);
        using var second = Open(path);

        using var firstTransaction = first.BeginTransaction();
        using var secondTransaction = second.BeginTransaction();
        Exec(first, "UPDATE acc SET n = 1 WHERE id = 1");
        Exec(second, "INSERT INTO acc (id, n) VALUES (2, 200)");

        firstTransaction.Commit();
        secondTransaction.Commit();

        using var reader = Open(path);
        Assert.Equal(2L, Convert.ToInt64(Scalar(reader, "SELECT COUNT(*) FROM acc")));
        Assert.Equal(1L, Convert.ToInt64(Scalar(reader, "SELECT n FROM acc WHERE id = 1")));
    }

    [Fact]
    public void ClosingAConnection_WithAnOpenTransaction_RollsItBack()
    {
        var path = NewPath();
        using (var writer = Open(path))
        {
            Seed(writer);
            using var transaction = writer.BeginTransaction();
            Exec(writer, "INSERT INTO acc (id, n) VALUES (2, 100)");
        }   // the connection closes with the transaction still open

        using var reopened = Open(path);
        Assert.Equal(1L, Convert.ToInt64(Scalar(reopened, "SELECT COUNT(*) FROM acc")));
    }

    [Fact]
    public void EngineApi_BeginBatchUpdate_AndCancel_UndoesTheWrite()
    {
        var path = NewPath();
        using (var db = OpenDatabase(path))
        {
            db.ExecuteSQL("CREATE TABLE acc (id INTEGER PRIMARY KEY, n INTEGER)");
            db.ExecuteSQL("INSERT INTO acc (id, n) VALUES (1, 100)");

            db.BeginBatchUpdate();
            db.ExecuteSQL("UPDATE acc SET n = 0 WHERE id = 1");
            db.ExecuteSQL("INSERT INTO acc (id, n) VALUES (2, 100)");
            db.CancelBatchUpdate();

            var rows = db.ExecuteQuery("SELECT n FROM acc");
            Assert.Single(rows);
            Assert.Equal(100L, Convert.ToInt64(rows[0]["n"]));
        }

        using var reopened = OpenDatabase(path);
        Assert.Single(reopened.ExecuteQuery("SELECT n FROM acc"));
        Assert.Equal(100L, Convert.ToInt64(reopened.ExecuteQuery("SELECT n FROM acc")[0]["n"]));
    }

    [Fact]
    public void EngineApi_SqlBegin_Rollback_UndoesTheWrite()
    {
        var path = NewPath();
        using var db = OpenDatabase(path);
        db.ExecuteSQL("CREATE TABLE acc (id INTEGER PRIMARY KEY, n INTEGER)");
        db.ExecuteSQL("INSERT INTO acc (id, n) VALUES (1, 100)");

        db.ExecuteSQL("BEGIN");
        db.ExecuteSQL("UPDATE acc SET n = 0 WHERE id = 1");
        db.ExecuteSQL("INSERT INTO acc (id, n) VALUES (2, 100)");
        db.ExecuteSQL("ROLLBACK");

        var rows = db.ExecuteQuery("SELECT n FROM acc");
        Assert.Single(rows);
        Assert.Equal(100L, Convert.ToInt64(rows[0]["n"]));
    }
}
