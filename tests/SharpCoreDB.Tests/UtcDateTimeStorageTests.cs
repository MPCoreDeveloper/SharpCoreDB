// <copyright file="UtcDateTimeStorageTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using System;
using System.Globalization;
using System.IO;
using SharpCoreDB.Data.Provider;
using Xunit;

/// <summary>
/// Issue #922 at the SQL layer: a <c>DATETIME</c> column is a UTC instant, but the text written to it was read with
/// <c>DateTime.Parse(…, InvariantCulture)</c> — which turns a trailing <c>Z</c> into <em>local</em> time — and then
/// relabelled UTC, so <c>'2026-06-01T12:00:00.2500000Z'</c> was stored as 14:00 on a UTC+2 machine. The value read
/// back lost its milliseconds (the result text was <c>yyyy-MM-dd HH:mm:ss</c>), and a comparison of the column with
/// the same timestamp as text matched nothing. These are the reporter's own statements on both layouts.
/// </summary>
public sealed class UtcDateTimeStorageTests : IDisposable
{
    private const string Password = "utc-datetime-password";
    private const string UtcText = "2026-06-01T12:00:00.2500000Z";

    private static readonly DateTime UtcInstant = new(2026, 6, 1, 12, 0, 0, 250, DateTimeKind.Utc);

    private readonly string _root;

    public UtcDateTimeStorageTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"SCDB_UtcDateTime_{Guid.NewGuid():N}");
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
        Path.Combine(_root, mode == "single-file" ? $"stamp_{Guid.NewGuid():N}.scdb" : $"stamp_{Guid.NewGuid():N}");

    private static string ConnectionString(string path) => $"Data Source={path};Password={Password}";

    private static SharpCoreDBConnection Open(string path, string mode)
    {
        if (mode != "single-file")
        {
            Directory.CreateDirectory(path);
        }

        var connection = new SharpCoreDBConnection(ConnectionString(path));
        connection.Open();
        return connection;
    }

    private static void Exec(SharpCoreDBConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = new SharpCoreDBCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }

        command.ExecuteNonQuery();
    }

    private static string Scalar(SharpCoreDBConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        using var command = new SharpCoreDBCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }

        var scalar = command.ExecuteScalar();
        return Convert.ToString(scalar, CultureInfo.InvariantCulture) ?? "<null>";
    }

    private static void CreateTable(SharpCoreDBConnection connection)
    {
        Exec(connection, "CREATE TABLE dt (id INTEGER PRIMARY KEY, at DATETIME)");
        Exec(connection, "CREATE TABLE tx (id INTEGER PRIMARY KEY, at TEXT)");
    }

    [Theory]
    [InlineData("single-file")]
    [InlineData("directory")]
    public void UtcTextParameter_InADateTimeColumn_KeepsTheInstantAndTheMilliseconds(string mode)
    {
        using var connection = Open(NewPath(mode), mode);
        CreateTable(connection);

        Exec(connection, "INSERT INTO dt (id, at) VALUES (1, @v)", ("@v", UtcText));

        // 12:00:00.25 UTC — never 14:00 (the machine's offset applied), and the milliseconds are still there.
        Assert.Equal("2026-06-01 12:00:00.25", Scalar(connection, "SELECT at FROM dt WHERE id = 1"));
        Assert.Equal("1", Scalar(connection, "SELECT COUNT(*) FROM dt WHERE at = @v", ("@v", UtcText)));
        Assert.Equal("1", Scalar(connection, $"SELECT COUNT(*) FROM dt WHERE at = '{UtcText}'"));
        Assert.Equal("0", Scalar(connection, "SELECT COUNT(*) FROM dt WHERE at < @v", ("@v", UtcInstant.AddHours(-1).ToString("o", CultureInfo.InvariantCulture))));
    }

    [Theory]
    [InlineData("single-file")]
    [InlineData("directory")]
    public void UtcDateTimeParameter_InADateTimeColumn_KeepsTheInstantAndTheMilliseconds(string mode)
    {
        using var connection = Open(NewPath(mode), mode);
        CreateTable(connection);

        Exec(connection, "INSERT INTO dt (id, at) VALUES (1, @v)", ("@v", UtcInstant));

        Assert.Equal("2026-06-01 12:00:00.25", Scalar(connection, "SELECT at FROM dt WHERE id = 1"));
        Assert.Equal("1", Scalar(connection, "SELECT COUNT(*) FROM dt WHERE at = @v", ("@v", UtcInstant)));
    }

    [Theory]
    [InlineData("single-file")]
    [InlineData("directory")]
    public void UtcText_InATextColumn_IsStoredVerbatim(string mode)
    {
        using var connection = Open(NewPath(mode), mode);
        CreateTable(connection);

        Exec(connection, "INSERT INTO tx (id, at) VALUES (1, @v)", ("@v", UtcText));

        Assert.Equal(UtcText, Scalar(connection, "SELECT at FROM tx WHERE id = 1"));
        Assert.Equal("1", Scalar(connection, "SELECT COUNT(*) FROM tx WHERE at = @v", ("@v", UtcText)));
    }
}
