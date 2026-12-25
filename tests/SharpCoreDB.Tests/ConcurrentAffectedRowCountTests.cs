// <copyright file="ConcurrentAffectedRowCountTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SharpCoreDB.Data.Provider;
using Xunit;

/// <summary>
/// Issue #923: on the single-file layout, eight connections running the same conditional claim
/// (<c>UPDATE t SET owner = 'w&lt;n&gt;' WHERE id = 1 AND owner IS NULL</c>) updated the row exactly once, as it should
/// be, but every one of them got <c>0</c> affected rows — in 15 runs out of 15. A claim that the database honours but
/// no caller can see is a lost claim.
/// <para>
/// The counter lived in one shared <c>SqlParser</c> field (<c>_lastChanges</c>) and the ADO.NET provider reads it
/// after the statement returns, i.e. outside the statement's critical section, so the winner's <c>1</c> was
/// overwritten by the next connection's <c>0</c> before it was read. The parser is one instance per database engine
/// and the engine is shared by every connection in the process (#918 <c>SharedDatabasePool</c>), so the field was
/// process-wide state behind a per-connection answer. It is now per thread (<c>SqlParser.LastChanges</c>), which is
/// the statement's own critical section and therefore the caller's own count — SQLite's <c>changes()</c> is per
/// connection for the same reason.
/// </para>
/// <para>
/// These are the reporter's own cases: one ADO.NET connection per task, a fresh database per iteration, both layouts.
/// </para>
/// </summary>
public sealed class ConcurrentAffectedRowCountTests : IDisposable
{
    private const int Tasks = 8;
    private const string Password = "affected-rows-password";

    /// <summary>How many fresh databases one case runs. Ten as the reporter ran fifteen: an unsequenced race passes sometimes.</summary>
    private const int Runs = 10;

    private readonly string _root;

    public ConcurrentAffectedRowCountTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"SCDB_AffectedRows_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
        catch
        {
            // best effort
        }
    }

    private string NewPath(string mode) =>
        Path.Combine(_root, mode == "single-file" ? $"claim_{Guid.NewGuid():N}.scdb" : $"claim_{Guid.NewGuid():N}");

    private static string ConnectionString(string path) => $"Data Source={path};Password={Password}";

    private static int Execute(SharpCoreDBConnection connection, string sql)
    {
        using var command = new SharpCoreDBCommand(sql, connection);
        return command.ExecuteNonQuery();
    }

    private static string Scalar(string path, string sql)
    {
        using var connection = new SharpCoreDBConnection(ConnectionString(path));
        connection.Open();
        using var command = new SharpCoreDBCommand(sql, connection);
        var value = command.ExecuteScalar();
        return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "<null>";
    }

    private static string CreateDatabase(string path)
    {
        if (!path.EndsWith(".scdb", StringComparison.OrdinalIgnoreCase))
        {
            Directory.CreateDirectory(path);
        }

        using var connection = new SharpCoreDBConnection(ConnectionString(path));
        connection.Open();
        Execute(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, owner TEXT)");
        Execute(connection, "INSERT INTO t (id, owner) VALUES (1, NULL)");
        return path;
    }

    [Theory]
    [InlineData("single-file")]
    [InlineData("directory")]
    public async Task ConcurrentClaims_OnOneRow_ExactlyOneCallerSeesOneAffectedRow(string mode)
    {
        for (int run = 0; run < Runs; run++)
        {
            var path = CreateDatabase(NewPath(mode));

            // The workers report what their own ExecuteNonQuery() answered; the row says who really took it.
            ConcurrentBag<(string Worker, int Affected)> results = [];
            await Task.WhenAll(Enumerable.Range(0, Tasks).Select(n => Task.Run(() =>
            {
                var worker = "w" + n.ToString(CultureInfo.InvariantCulture);
                using var connection = new SharpCoreDBConnection(ConnectionString(path));
                connection.Open();
                results.Add((worker, Execute(connection, $"UPDATE t SET owner = '{worker}' WHERE id = 1 AND owner IS NULL")));
            })));

            var winners = results.Where(r => r.Affected == 1).Select(r => r.Worker).ToList();
            Assert.Single(winners);                                   // one connection claimed the row …
            Assert.Equal(Tasks - 1, results.Count(r => r.Affected == 0));
            Assert.Equal(winners[0], Scalar(path, "SELECT owner FROM t WHERE id = 1"));   // … and it is the one that was told so
        }
    }

    [Theory]
    [InlineData("single-file")]
    [InlineData("directory")]
    public void TwoConnections_OneAfterTheOther_AnswerOneThenZero(string mode)
    {
        var path = CreateDatabase(NewPath(mode));

        using var first = new SharpCoreDBConnection(ConnectionString(path));
        first.Open();
        using var second = new SharpCoreDBConnection(ConnectionString(path));
        second.Open();

        Assert.Equal(1, Execute(first, "UPDATE t SET owner = 'first' WHERE id = 1 AND owner IS NULL"));
        Assert.Equal(0, Execute(second, "UPDATE t SET owner = 'second' WHERE id = 1 AND owner IS NULL"));
        Assert.Equal("first", Scalar(path, "SELECT owner FROM t WHERE id = 1"));
    }

    [Theory]
    [InlineData("single-file")]
    [InlineData("directory")]
    public async Task ConcurrentClaims_OnSeparateRows_EveryCallerSeesItsOwnOneAffectedRow(string mode)
    {
        var path = CreateDatabase(NewPath(mode));
        using (var setup = new SharpCoreDBConnection(ConnectionString(path)))
        {
            setup.Open();
            for (int id = 2; id <= Tasks; id++)
            {
                Execute(setup, $"INSERT INTO t (id, owner) VALUES ({id}, NULL)");
            }
        }

        ConcurrentBag<(string Worker, int Affected)> results = [];
        await Task.WhenAll(Enumerable.Range(1, Tasks).Select(id => Task.Run(() =>
        {
            var worker = "w" + id.ToString(CultureInfo.InvariantCulture);
            using var connection = new SharpCoreDBConnection(ConnectionString(path));
            connection.Open();
            results.Add((worker, Execute(connection, $"UPDATE t SET owner = '{worker}' WHERE id = {id} AND owner IS NULL")));
        })));

        Assert.All(results, r => Assert.Equal(1, r.Affected));
        Assert.Equal(Tasks, results.Sum(r => r.Affected));
        for (int id = 1; id <= Tasks; id++)
        {
            Assert.Equal("w" + id.ToString(CultureInfo.InvariantCulture), Scalar(path, $"SELECT owner FROM t WHERE id = {id}"));
        }
    }
}
