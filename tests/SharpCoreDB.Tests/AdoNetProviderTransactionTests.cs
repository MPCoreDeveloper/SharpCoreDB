// <copyright file="AdoNetProviderTransactionTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using SharpCoreDB.Data.Provider;
using Xunit;

/// <summary>
/// Issue #546, item 2: a local provider transaction with a DML statement failed on commit with
/// <c>Collection was modified; enumeration operation may not execute.</c> from
/// <c>SharpCoreDB.Core.File.TransactionBuffer.Flush()</c>, so a client could not apply a staged changeset
/// atomically. The reporter's acceptance criteria: insert/update/delete inside a transaction commits, the
/// committed rows are visible after reopening, rollback discards the changes, and all of it works through the
/// normal ADO.NET provider path.
/// <para>
/// The flush fix shipped on master after the 2.2.1 package was cut, so these cases are the regression net for it;
/// executed against the published 2.2.1 package they fail with exactly the reported stack.
/// </para>
/// </summary>
public sealed class AdoNetProviderTransactionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_Tx546_{Guid.NewGuid():N}");

    public AdoNetProviderTransactionTests() => Directory.CreateDirectory(_root);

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
            // Best-effort cleanup of a temp directory.
        }
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Transaction_InsertUpdateAndDelete_CommitAndSurviveAReopen(string mode)
    {
        var connectionString = NewDatabase(mode);

        using (var connection = new SharpCoreDBConnection(connectionString))
        {
            connection.Open();
            Execute(connection, "CREATE TABLE tx_people (id INTEGER PRIMARY KEY, name TEXT)");
            Execute(connection, "INSERT INTO tx_people (id, name) VALUES (1, 'Ada')");
            Execute(connection, "INSERT INTO tx_people (id, name) VALUES (2, 'Bob')");

            using var transaction = (SharpCoreDBTransaction)connection.BeginTransaction();
            Execute(connection, "INSERT INTO tx_people (id, name) VALUES (3, 'Cyd')");
            Execute(connection, "UPDATE tx_people SET name = 'Ada Lovelace' WHERE id = 1");
            Execute(connection, "DELETE FROM tx_people WHERE id = 2");
            transaction.Commit();
        }

        using (var connection = new SharpCoreDBConnection(connectionString))
        {
            connection.Open();
            Assert.Equal(
                new[] { "1:Ada Lovelace", "3:Cyd" },
                ReadRows(connection, "SELECT id, name FROM tx_people ORDER BY id"));
        }
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Transaction_Rollback_DiscardsInsertUpdateAndDelete(string mode)
    {
        var connectionString = NewDatabase(mode);

        using (var connection = new SharpCoreDBConnection(connectionString))
        {
            connection.Open();
            Execute(connection, "CREATE TABLE tx_people (id INTEGER PRIMARY KEY, name TEXT)");
            Execute(connection, "INSERT INTO tx_people (id, name) VALUES (1, 'Ada')");
            Execute(connection, "INSERT INTO tx_people (id, name) VALUES (2, 'Bob')");

            using (var transaction = (SharpCoreDBTransaction)connection.BeginTransaction())
            {
                Execute(connection, "INSERT INTO tx_people (id, name) VALUES (3, 'Cyd')");
                Execute(connection, "UPDATE tx_people SET name = 'Changed' WHERE id = 1");
                Execute(connection, "DELETE FROM tx_people WHERE id = 2");
                transaction.Rollback();
            }

            Assert.Equal(
                new[] { "1:Ada", "2:Bob" },
                ReadRows(connection, "SELECT id, name FROM tx_people ORDER BY id"));
        }
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Commit_OnTheSameConnection_SeesTheCommittedRows(string mode)
    {
        // Issue #546 follow-up: `Database.EndBatchUpdate` rebuilt the primary-key index by clearing it and then
        // looking each row's storage position up in that same, now empty, index — so nothing was re-indexed and
        // every read through the still-open connection returned no rows (the reopen-based cases above missed it
        // because reopening rebuilds the index from storage).
        var connectionString = NewDatabase(mode);

        using var connection = new SharpCoreDBConnection(connectionString);
        connection.Open();
        Execute(connection, "CREATE TABLE tx_people (id INTEGER PRIMARY KEY, name TEXT)");
        Execute(connection, "INSERT INTO tx_people (id, name) VALUES (1, 'Ada')");

        using (var transaction = connection.BeginTransaction())
        {
            Execute(connection, "INSERT INTO tx_people (id, name) VALUES (2, 'Bob')");
            transaction.Commit();
        }

        Assert.Equal(new[] { "1:Ada", "2:Bob" }, ReadRows(connection, "SELECT id, name FROM tx_people ORDER BY id"));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Rollback_AfterAReopen_DiscardsTheInsertedRows(string mode)
    {
        // Issue #546 follow-up: the rollback removed the index entries but the record itself stayed in the file
        // (append-only storage), so the reopen's index rebuild resurrected the "rolled back" row.
        var connectionString = NewDatabase(mode);

        using (var connection = new SharpCoreDBConnection(connectionString))
        {
            connection.Open();
            Execute(connection, "CREATE TABLE tx_people (id INTEGER PRIMARY KEY, name TEXT)");
            Execute(connection, "INSERT INTO tx_people (id, name) VALUES (1, 'Ada')");

            using (var transaction = connection.BeginTransaction())
            {
                Execute(connection, "INSERT INTO tx_people (id, name) VALUES (2, 'Bob')");
                transaction.Rollback();
            }
        }

        using (var connection = new SharpCoreDBConnection(connectionString))
        {
            connection.Open();
            Assert.Equal(new[] { "1:Ada" }, ReadRows(connection, "SELECT id, name FROM tx_people ORDER BY id"));
        }
    }

    private string NewDatabase(string mode)
    {
        var path = Path.Combine(_root, mode == "single-file" ? $"db_{Guid.NewGuid():N}.scdb" : $"db_{Guid.NewGuid():N}");
        if (mode != "single-file")
        {
            Directory.CreateDirectory(path);
        }

        return $"Data Source={path};Password=pw";
    }

    private static void Execute(SharpCoreDBConnection connection, string sql)
    {
        using var command = new SharpCoreDBCommand(sql, connection);
        command.ExecuteNonQuery();
    }

    private static string[] ReadRows(SharpCoreDBConnection connection, string sql)
    {
        using var command = new SharpCoreDBCommand(sql, connection);
        using var reader = command.ExecuteReader();
        var rows = new System.Collections.Generic.List<string>();
        while (reader.Read())
        {
            rows.Add($"{Convert.ToInt64(reader["id"], CultureInfo.InvariantCulture)}:{reader["name"]}");
        }

        return [.. rows];
    }
}
