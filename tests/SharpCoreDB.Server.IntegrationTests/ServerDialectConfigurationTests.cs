// <copyright file="ServerDialectConfigurationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SharpCoreDB.Server.Core;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Per-database server configuration of the SQL dialect profile and SQLite rowid mode (spec 010).
/// </summary>
public sealed class ServerDialectConfigurationTests : IAsyncDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "sharpcoredb-dialect", Guid.NewGuid().ToString("N"));

    public ServerDialectConfigurationTests() => Directory.CreateDirectory(_tempRoot);

    [Fact]
    public async Task ConfiguredDatabase_HonoursSqliteDialectAndVirtualRowIdMode()
    {
        await using var registry = CreateRegistry(new DatabaseInstanceConfiguration
        {
            Name = "dialectdb",
            DatabasePath = Path.Combine(_tempRoot, "dialectdb"),
            Dialect = SqlDialectKind.Sqlite,
            SqliteRowIdMode = SqliteRowIdMode.VirtualInteger,
        });

        await registry.InitializeAsync();

        var db = registry.GetDatabase("dialectdb")!.Database;
        db.ExecuteSQL("CREATE TABLE t (id INTEGER, b TEXT)");
        Assert.True(db.TryGetTable("t", out var table));
        Assert.Equal(DataType.Long, table.ColumnTypes[table.Columns.IndexOf("id")]);
        Assert.Contains("__scdb_vrowid", table.Columns);
    }

    [Fact]
    public async Task ConfiguredDatabase_UnimplementedDialect_FailsClosedAtStartup()
    {
        await using var registry = CreateRegistry(new DatabaseInstanceConfiguration
        {
            Name = "pdb",
            DatabasePath = Path.Combine(_tempRoot, "pdb"),
            Dialect = SqlDialectKind.Postgres,
        });

        var error = await Assert.ThrowsAsync<NotSupportedException>(() => registry.InitializeAsync());
        Assert.Contains("PostgreSQL", error.Message);
        Assert.Contains("Phase 3", error.Message);
    }

    private DatabaseRegistry CreateRegistry(params DatabaseInstanceConfiguration[] databases)
    {
        var config = new ServerConfiguration
        {
            ServerName = "DialectConfigTests",
            BindAddress = "127.0.0.1",
            GrpcPort = 0,
            DefaultDatabase = databases.Length > 0 ? databases[0].Name : "master",
            Databases = [.. databases],
            SystemDatabases = new SystemDatabasesConfiguration { Enabled = false },
            Security = new SecurityConfiguration
            {
                TlsCertificatePath = "dummy.pem",
                TlsPrivateKeyPath = "dummy.key",
                JwtSecretKey = "integration-test-secret-key-32chars!!",
            },
        };

        return new DatabaseRegistry(Options.Create(config), NullLogger<DatabaseRegistry>.Instance);
    }

    public ValueTask DisposeAsync()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return ValueTask.CompletedTask;
    }
}
