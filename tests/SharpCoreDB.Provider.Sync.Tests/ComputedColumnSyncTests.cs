// <copyright file="ComputedColumnSyncTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Provider.Sync.Tests;

using System.Data;
using Dotmim.Sync;
using FluentAssertions;
using SharpCoreDB.Data.Provider;
using SharpCoreDB.Provider.Sync.Adapters;
using SharpCoreDB.Provider.Sync.Metadata;
using Xunit;

/// <summary>
/// The engine refuses an INSERT that names a computed column (<c>GENERATED ALWAYS AS (expr)</c>) and an UPDATE that
/// assigns one, as SQLite does. Sync reads a computed column but never writes it: the schema reader marks it
/// <see cref="SyncColumn.IsCompute"/>, and the apply commands leave it out.
/// </summary>
public sealed class ComputedColumnSyncTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"scdb-sync-computed-{Guid.NewGuid():N}.scdb");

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
            // cleanup best-effort
        }
    }

    [Fact]
    public void ObjectNames_InsertAndUpdate_LeaveTheComputedColumnOut_SelectReadsIt()
    {
        var table = new SyncTable("items");
        table.Columns.Add(new SyncColumn("id") { OriginalTypeName = "INTEGER", DbType = (int)DbType.Int32 });
        table.Columns.Add(new SyncColumn("qty") { OriginalTypeName = "INTEGER", DbType = (int)DbType.Int32 });
        table.Columns.Add(new SyncColumn("total") { OriginalTypeName = "INTEGER", DbType = (int)DbType.Int32, IsCompute = true });
        table.PrimaryKeys.Add("id");
        var names = new SharpCoreDBObjectNames(table);

        names.InsertCommand.Should().Be("INSERT OR REPLACE INTO [items] ([id], [qty]) OVERRIDING SYSTEM VALUE VALUES (@id, @qty)");
        names.UpdateCommand.Should().Be("UPDATE [items] SET [qty] = @qty WHERE [id] = @id");
        names.SelectRowCommand.Should().Contain("[total]");
    }

    [Fact]
    public void SchemaReader_MarksAComputedColumn()
    {
        using var connection = new SharpCoreDBConnection($"Data Source={_dbPath};Password=SyncComputed123");
        connection.Open();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "CREATE TABLE items (id INTEGER PRIMARY KEY, qty INTEGER, total INTEGER GENERATED ALWAYS AS (qty * 2) STORED)";
            command.ExecuteNonQuery();
        }

        var columns = SharpCoreDBSchemaReader.GetColumns(connection, "items");

        columns.Where(static c => c.IsCompute).Select(static c => c.ColumnName).Should().Equal("total");
    }
}
