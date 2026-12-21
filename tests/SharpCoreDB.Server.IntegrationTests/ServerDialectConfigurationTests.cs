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
    public async Task ConfiguredDatabase_TsqlDialect_StartsAndRuns()
    {
        await using var registry = CreateRegistry(new DatabaseInstanceConfiguration
        {
            Name = "tdb",
            DatabasePath = Path.Combine(_tempRoot, "tdb"),
            Dialect = SqlDialectKind.TSql,
        });

        await registry.InitializeAsync();

        var db = registry.GetDatabase("tdb")!.Database;
        db.ExecuteSQL("CREATE TABLE [t] ([id] INTEGER)");
        Assert.True(db.TryGetTable("t", out _));
    }

    [Fact]
    public void SessionDialectSelection_ParsesPropertiesAndStartupOptions()
    {
        Assert.Equal(SqlDialectKind.TSql, SessionDialectSelection.Parse("sqlserver"));
        Assert.Equal(SqlDialectKind.Postgres, SessionDialectSelection.Parse("postgresql"));
        Assert.Null(SessionDialectSelection.FromProperties(null));
        var properties = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SQL_Dialect"] = "TSql",
        };
        Assert.Equal(SqlDialectKind.TSql, SessionDialectSelection.FromProperties(properties));
        Assert.Equal(
            SqlDialectKind.TSql,
            SessionDialectSelection.FromStartupParameters(new Dictionary<string, string>
            {
                ["options"] = "-c dialect=TSql application_name=tool",
            }));
        Assert.Null(SessionDialectSelection.FromStartupParameters(new Dictionary<string, string>
        {
            ["application_name"] = "tool",
        }));
        Assert.False(SessionDialectSelection.TryParse("not-a-dialect", out _));
    }

    [Fact]
    public async Task ClientSession_PushDialect_AppliesTsqlOnNativeDatabase()
    {
        await using var registry = CreateRegistry(new DatabaseInstanceConfiguration
        {
            Name = "nativedb",
            DatabasePath = Path.Combine(_tempRoot, "nativedb"),
            Dialect = SqlDialectKind.Native,
        });

        await registry.InitializeAsync();
        var instance = registry.GetDatabase("nativedb")!;
        var db = instance.Database;
        db.ExecuteSQL("CREATE TABLE base (id INTEGER, name TEXT)");
        var session = new ClientSession(
            "sess-tsql", instance, "tester", "local", DateTimeOffset.UtcNow, DatabaseRole.Admin, "default", SqlDialectKind.TSql);

        using (session.PushDialect())
        {
            db.ExecuteSQL("INSERT INTO [base] ([id], [name]) VALUES (1, 'a')");
            Assert.Single(db.ExecuteQuery("SELECT TOP 1 [id] FROM [base]"));
        }

        Assert.ThrowsAny<Exception>(() => db.ExecuteQuery("SELECT GETDATE() AS g"));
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
