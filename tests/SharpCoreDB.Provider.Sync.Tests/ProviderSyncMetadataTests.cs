// <copyright file="ProviderSyncMetadataTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Provider.Sync.Tests;

using System.Data;
using Dotmim.Sync;
using FluentAssertions;
using SharpCoreDB.Data.Provider;
using SharpCoreDB.Provider.Sync.Metadata;
using Xunit;

/// <summary>
/// Regression tests for issues #1206 and #1207: sync metadata must report CLR type names and the primary key so
/// Dotmim.Sync can build the schema.
/// </summary>
public sealed class ProviderSyncMetadataTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"scdb-sync-meta-{Guid.NewGuid():N}.scdb");

    [Fact]
    public void SchemaReader_ColumnsUseClrTypeNamesAndResolve()
    {
        using var connection = OpenConnection();
        Execute(connection, "CREATE TABLE Items (Id INTEGER PRIMARY KEY, Name TEXT, UpdatedAt TEXT)");

        var columns = SharpCoreDBSchemaReader.GetColumns(connection, "Items");

        columns.Select(c => c.ColumnName).Should().Equal("Id", "Name", "UpdatedAt");
        columns[0].DataType.Should().Be(typeof(long).FullName);
        columns[1].DataType.Should().Be(typeof(string).FullName);
        columns.Select(c => c.GetDataType()).Should().Equal(typeof(long), typeof(string), typeof(string));
        columns[0].DbType.Should().Be((int)DbType.Int64);
    }

    [Fact]
    public async Task DatabaseBuilder_GetTableAsync_ReportsPrimaryKeyAndClrTypes()
    {
        using var connection = OpenConnection();
        Execute(connection, "CREATE TABLE Items (Id INTEGER PRIMARY KEY, Name TEXT, UpdatedAt TEXT)");
        var provider = new SharpCoreDBSyncProvider(
            $"Data Source={_dbPath};Password=SyncMetadata123!",
            new SyncProviderOptions());

        var table = await provider.GetDatabaseBuilder().GetTableAsync("Items", null, connection, null!);

        table.PrimaryKeys.Should().ContainSingle().Which.Should().Be("Id");
        table.Columns.Single(c => c.ColumnName == "Id").DataType.Should().Be(typeof(long).FullName);
        table.Columns.Should().OnlyContain(c => c.DataType != null);
    }

    private SharpCoreDBConnection OpenConnection()
    {
        var connection = new SharpCoreDBConnection($"Data Source={_dbPath};Password=SyncMetadata123!");
        connection.Open();
        return connection;
    }

    private static void Execute(SharpCoreDBConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        try
        {
            if (File.Exists(_dbPath))
            {
                File.Delete(_dbPath);
            }
        }
        catch (IOException)
        {
            // best-effort cleanup
        }
    }
}
