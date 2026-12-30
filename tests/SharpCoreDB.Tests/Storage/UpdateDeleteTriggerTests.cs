// <copyright file="UpdateDeleteTriggerTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Globalization;
using SharpCoreDB.Data.Provider;

namespace SharpCoreDB.Tests.Storage;

/// <summary>
/// Issue #1162: CREATE TRIGGER accepted BEFORE/AFTER UPDATE and DELETE, but every FireTriggers call used
/// TriggerEvent.Insert, so UPDATE and DELETE triggers never fired. These tests cover the reporter's audit-trigger case,
/// BEFORE/AFTER for both events, literal and parameterized statements, and the Provider.Sync tracking-table pattern.
/// </summary>
public sealed class UpdateDeleteTriggerTests : IDisposable
{
    private const string Password = "update-delete-triggers-password";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"scdb_triggers_{Guid.NewGuid():N}");

    public UpdateDeleteTriggerTests() => Directory.CreateDirectory(_root);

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

    private static void SeedWithAuditTriggers(SharpCoreDBConnection connection)
    {
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, n INTEGER, s TEXT)");
        Exec(connection, "INSERT INTO t VALUES (1, 10, 'a')");
        Exec(connection, "CREATE TABLE lg (what TEXT, old_n INTEGER, new_n INTEGER)");
        Exec(connection, "CREATE TRIGGER tr_bu BEFORE UPDATE ON t BEGIN INSERT INTO lg VALUES ('BU', OLD.n, NEW.n); END");
        Exec(connection, "CREATE TRIGGER tr_au AFTER UPDATE ON t BEGIN INSERT INTO lg VALUES ('AU', OLD.n, NEW.n); END");
        Exec(connection, "CREATE TRIGGER tr_bd BEFORE DELETE ON t BEGIN INSERT INTO lg VALUES ('BD', OLD.n, NULL); END");
        Exec(connection, "CREATE TRIGGER tr_ad AFTER DELETE ON t BEGIN INSERT INTO lg VALUES ('AD', OLD.n, NULL); END");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AfterUpdateTrigger_ReporterAuditCase_InsertsTheAuditRow(bool singleFile)
    {
        using var connection = Open(singleFile);
        Exec(connection, "CREATE TABLE t (id INTEGER PRIMARY KEY, n INTEGER)");
        Exec(connection, "INSERT INTO t VALUES (1, 10)");
        Exec(connection, "CREATE TABLE lg (what TEXT)");
        Exec(connection, "CREATE TRIGGER tr AFTER UPDATE ON t BEGIN INSERT INTO lg VALUES ('UPDATE'); END");

        Exec(connection, "UPDATE t SET n = 11");

        Assert.Equal("UPDATE", Rows(connection, "SELECT what FROM lg"));
        Assert.Equal("1,11", Rows(connection, "SELECT id, n FROM t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UpdateTriggers_BeforeAndAfter_SeeOldAndNewRowValues_Literal(bool singleFile)
    {
        using var connection = Open(singleFile);
        SeedWithAuditTriggers(connection);

        Exec(connection, "UPDATE t SET n = 11 WHERE id = 1");

        Assert.Equal("BU,10,11 AU,10,11", Rows(connection, "SELECT what, old_n, new_n FROM lg"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UpdateTriggers_BeforeAndAfter_SeeOldAndNewRowValues_Parameterized(bool singleFile)
    {
        using var connection = Open(singleFile);
        SeedWithAuditTriggers(connection);

        ExecWithParameters(connection, "UPDATE t SET n = @n WHERE id = @id", ("@n", 11), ("@id", 1));

        Assert.Equal("BU,10,11 AU,10,11", Rows(connection, "SELECT what, old_n, new_n FROM lg"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UpdateTrigger_ComputedSetValue_NewRowCarriesTheComputedValue(bool singleFile)
    {
        using var connection = Open(singleFile);
        SeedWithAuditTriggers(connection);

        Exec(connection, "UPDATE t SET n = n + 5 WHERE id = 1");

        Assert.Equal("BU,10,15 AU,10,15", Rows(connection, "SELECT what, old_n, new_n FROM lg"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DeleteTriggers_BeforeAndAfter_SeeTheOldRow_Literal(bool singleFile)
    {
        using var connection = Open(singleFile);
        SeedWithAuditTriggers(connection);

        Exec(connection, "DELETE FROM t WHERE id = 1");

        Assert.Equal("BD,10, AD,10,", Rows(connection, "SELECT what, old_n, new_n FROM lg"));
        Assert.Equal(string.Empty, Rows(connection, "SELECT id FROM t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DeleteTriggers_BeforeAndAfter_SeeTheOldRow_Parameterized(bool singleFile)
    {
        using var connection = Open(singleFile);
        SeedWithAuditTriggers(connection);

        ExecWithParameters(connection, "DELETE FROM t WHERE id = @id", ("@id", 1));

        Assert.Equal("BD,10, AD,10,", Rows(connection, "SELECT what, old_n, new_n FROM lg"));
        Assert.Equal(string.Empty, Rows(connection, "SELECT id FROM t"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SyncStyleTrackingTriggers_MarkUpdateAndDeleteWithoutRecordChangeAsync(bool singleFile)
    {
        using var connection = Open(singleFile);
        Exec(connection, "CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT)");
        Exec(connection, "CREATE TABLE users_tracking (id INTEGER PRIMARY KEY, ts INTEGER, sync_row_is_tombstone INTEGER)");
        Exec(connection, "INSERT INTO users VALUES (1, 'Alice')");
        Exec(connection, "INSERT INTO users VALUES (2, 'Bob')");
        Exec(connection, "INSERT INTO users_tracking VALUES (1, 0, 0)");
        Exec(connection, "INSERT INTO users_tracking VALUES (2, 0, 0)");
        Exec(connection, "CREATE TRIGGER trg_users_update_tracking AFTER UPDATE ON users BEGIN UPDATE users_tracking SET ts = 100, sync_row_is_tombstone = 0 WHERE id = OLD.id; END");
        Exec(connection, "CREATE TRIGGER trg_users_delete_tracking AFTER DELETE ON users BEGIN UPDATE users_tracking SET ts = 200, sync_row_is_tombstone = 1 WHERE id = OLD.id; END");

        Exec(connection, "UPDATE users SET name = 'Alicia' WHERE id = 1");
        Assert.Equal("1,100,0 2,0,0", Rows(connection, "SELECT id, ts, sync_row_is_tombstone FROM users_tracking ORDER BY id"));

        Exec(connection, "DELETE FROM users WHERE id = 2");
        Assert.Equal("1,100,0 2,200,1", Rows(connection, "SELECT id, ts, sync_row_is_tombstone FROM users_tracking ORDER BY id"));
    }
}
