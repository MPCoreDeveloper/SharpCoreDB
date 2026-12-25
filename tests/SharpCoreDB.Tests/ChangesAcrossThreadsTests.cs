// <copyright file="ChangesAcrossThreadsTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using SharpCoreDB.Data.Provider;
using Xunit;

/// <summary>
/// Issue #923 follow-up: SQLite's <c>changes()</c> belongs to the <b>connection</b>, not to the thread. The first fix
/// for #923 made the affected-row count per thread, so <c>SELECT CHANGES()</c> read that thread's own counter — and
/// after an <c>await</c> the next command often runs on another thread: the reporter measured the right answer in 4 of
/// 20 runs (single-file) and 5 of 20 (directory) on a single connection. The provider now hands the engine its
/// connection as a token (<c>SqlConnectionScope</c>) for the duration of each command, so the count follows the
/// connection wherever it runs, and two connections on one engine answer their own counts.
/// </summary>
public sealed class ChangesAcrossThreadsTests : IDisposable
{
    private const string Password = "changes-password";

    private readonly string _root;

    public ChangesAcrossThreadsTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"SCDB_ChangesThreads_{Guid.NewGuid():N}");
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
        Path.Combine(_root, mode == "single-file" ? $"changes_{Guid.NewGuid():N}.scdb" : $"changes_{Guid.NewGuid():N}");

    private static string ConnectionString(string path) => $"Data Source={path};Password={Password}";

    private static string CreateDatabase(string path, string mode)
    {
        if (mode != "single-file")
        {
            Directory.CreateDirectory(path);
        }

        using var connection = new SharpCoreDBConnection(ConnectionString(path));
        connection.Open();
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, v TEXT)");
        Exec(connection, "INSERT INTO t (id, v) VALUES (1, 'a')");
        Exec(connection, "INSERT INTO t (id, v) VALUES (2, 'b')");
        return path;
    }

    private static void Exec(SharpCoreDBConnection connection, string sql)
    {
        using var command = new SharpCoreDBCommand(sql, connection);
        command.ExecuteNonQuery();
    }

    private static string Scalar(SharpCoreDBConnection connection, string sql)
    {
        using var command = new SharpCoreDBCommand(sql, connection);
        var value = command.ExecuteScalar();
        return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "<null>";
    }

    [Theory]
    [InlineData("single-file")]
    [InlineData("directory")]
    public async Task Changes_AnswersTheConnectionsLastStatement_WhicheverThreadItRanOn(string mode)
    {
        var path = CreateDatabase(NewPath(mode), mode);
        using var connection = new SharpCoreDBConnection(ConnectionString(path));
        connection.Open();

        // Twenty rounds, as the reporter ran: an update on one pooled thread, the CHANGES() query on another.
        for (int round = 0; round < 20; round++)
        {
            await Task.Run(() => Exec(connection, "UPDATE t SET v = 'x'")).ConfigureAwait(false);
            await Task.Delay(1).ConfigureAwait(false);
            Assert.Equal("2", await Task.Run(() => Scalar(connection, "SELECT CHANGES()")).ConfigureAwait(false));
        }
    }

    [Theory]
    [InlineData("single-file")]
    [InlineData("directory")]
    public async Task Changes_OfTwoConnectionsOnOneEngine_AreTheirOwn(string mode)
    {
        var path = CreateDatabase(NewPath(mode), mode);
        using var first = new SharpCoreDBConnection(ConnectionString(path));
        first.Open();
        using var second = new SharpCoreDBConnection(ConnectionString(path));
        second.Open();

        await Task.Run(() => Exec(first, "UPDATE t SET v = 'first'")).ConfigureAwait(false);   // 2 rows
        await Task.Run(() => Exec(second, "UPDATE t SET v = 'second' WHERE id = 1")).ConfigureAwait(false);   // 1 row

        Assert.Equal("2", await Task.Run(() => Scalar(first, "SELECT CHANGES()")).ConfigureAwait(false));
        Assert.Equal("1", await Task.Run(() => Scalar(second, "SELECT CHANGES()")).ConfigureAwait(false));
    }
}
