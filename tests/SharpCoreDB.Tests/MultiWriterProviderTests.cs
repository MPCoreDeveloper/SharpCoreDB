// <copyright file="MultiWriterProviderTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using SharpCoreDB.Data.Provider;
using SharpCoreDB.Interfaces;
using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Xunit;

/// <summary>
/// ADO.NET provider wiring for <see cref="ConcurrencyMode"/> through the connection string (requirement R-CW,
/// SharpCoreDB 2.3.18): <c>ConcurrencyMode=MultiWriter</c> opens a directory database on the MVCC row store and
/// the single-file layout refuses the mode.
/// </summary>
public sealed class MultiWriterProviderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"SCDB_ProviderMultiWriter_{Guid.NewGuid():N}");

    public MultiWriterProviderTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }

    [Fact]
    public void ConnectionStringBuilder_ParsesConcurrencyMode()
    {
        Assert.Equal(
            ConcurrencyMode.SingleWriter,
            new SharpCoreDBConnectionStringBuilder { ConnectionString = "Path=test" }.ConcurrencyMode);
        Assert.Equal(
            ConcurrencyMode.MultiWriter,
            new SharpCoreDBConnectionStringBuilder { ConnectionString = "Path=test;ConcurrencyMode=MultiWriter" }.ConcurrencyMode);
        Assert.Equal(
            ConcurrencyMode.MultiWriter,
            new SharpCoreDBConnectionStringBuilder { ConnectionString = "Concurrency=multi" }.ConcurrencyMode);
        Assert.Equal(
            ConcurrencyMode.SingleWriter,
            new SharpCoreDBConnectionStringBuilder { ConnectionString = "Concurrency=default" }.ConcurrencyMode);

        var builder = new SharpCoreDBConnectionStringBuilder { ConcurrencyMode = ConcurrencyMode.MultiWriter };
        Assert.Contains("concurrencymode=multiwriter", builder.ConnectionString, StringComparison.OrdinalIgnoreCase);

        Assert.Throws<ArgumentException>(() =>
            new SharpCoreDBConnectionStringBuilder { ConnectionString = "ConcurrencyMode=chaos" }.ConcurrencyMode);
    }

    [Fact]
    public void EngineConnectionStringBuilder_ParsesAndBuildsConcurrencyMode()
    {
        var builder = new SharpCoreDB.Services.ConnectionStringBuilder(
            "Data Source=test.db;ConcurrencyMode=MultiWriter");
        Assert.Equal(ConcurrencyMode.MultiWriter, builder.ConcurrencyMode);
        Assert.Contains(
            "ConcurrencyMode=MultiWriter",
            builder.BuildConnectionString(),
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "ConcurrencyMode",
            new SharpCoreDB.Services.ConnectionStringBuilder("Data Source=test.db").BuildConnectionString(),
            StringComparison.Ordinal);

        Assert.Throws<ArgumentException>(() =>
            new SharpCoreDB.Services.ConnectionStringBuilder("ConcurrencyMode=chaos"));
    }

    [Fact]
    public async Task Open_WithMultiWriter_UsesTheMvccStoreAndKeepsRowsAcrossReopen()
    {
        string path = Path.Combine(_root, "multi.db");
        await using (var connection = new SharpCoreDBConnection(MultiWriterConnectionString(path)))
        {
            await connection.OpenAsync();
            Assert.Equal(ConcurrencyMode.MultiWriter, connection.ConcurrencyMode);
            IMultiWriterDatabase database = Assert.IsAssignableFrom<IMultiWriterDatabase>(connection.DbInstance);
            Assert.Equal(ConcurrencyMode.MultiWriter, database.ConcurrencyMode);

            using var create = new SharpCoreDBCommand("CREATE TABLE items (id INTEGER PRIMARY KEY, name TEXT)", connection);
            await create.ExecuteNonQueryAsync();
            using var insert = new SharpCoreDBCommand("INSERT INTO items (id, name) VALUES (1, 'first')", connection);
            await insert.ExecuteNonQueryAsync();
            await connection.CloseAsync();
        }

        Assert.True(File.Exists(Path.Combine(path, "mvcc.log")));
        Assert.False(File.Exists(Path.Combine(path, "items.dat")));

        await using (var reopened = new SharpCoreDBConnection(MultiWriterConnectionString(path)))
        {
            await reopened.OpenAsync();
            using var select = new SharpCoreDBCommand("SELECT name FROM items", reopened);
            await using var reader = await select.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("first", Convert.ToString(reader.GetValue(0), CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public async Task Open_WithMultiWriterAndSingleFilePath_IsRefused()
    {
        string path = Path.Combine(_root, "single.scdb");
        await using var connection = new SharpCoreDBConnection(MultiWriterConnectionString(path));

        NotSupportedException error = await Assert.ThrowsAsync<NotSupportedException>(() => connection.OpenAsync());
        Assert.Contains("directory layout only", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static string MultiWriterConnectionString(string path) =>
        new SharpCoreDBConnectionStringBuilder
        {
            Path = path,
            Password = "pw",
            ReadOnly = false,
            ConcurrencyMode = ConcurrencyMode.MultiWriter
        }.ConnectionString;
}
