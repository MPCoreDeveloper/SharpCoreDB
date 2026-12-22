// <copyright file="ServerDialectConfigurationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SharpCoreDB.Server.Core;
using SharpCoreDB.Server.Core.Observability;
using SharpCoreDB.Server.Core.Tenancy;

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

        var instance = registry.GetDatabase("tdb")!;
        var defaultSession = new ClientSession(
            "sess-default", instance, "tester", "local", DateTimeOffset.UtcNow, DatabaseRole.Reader, "default");
        Assert.Equal(SqlDialectKind.TSql, defaultSession.Dialect);
    }

    [Theory]
    [InlineData("native", SqlDialectKind.Native)]
    [InlineData("SharpCoreDB", SqlDialectKind.Native)]
    [InlineData("sharpcore", SqlDialectKind.Native)]
    [InlineData("sqlite", SqlDialectKind.Sqlite)]
    [InlineData("SQLITE3", SqlDialectKind.Sqlite)]
    [InlineData("postgres", SqlDialectKind.Postgres)]
    [InlineData("postgresql", SqlDialectKind.Postgres)]
    [InlineData("pgsql", SqlDialectKind.Postgres)]
    [InlineData("tsql", SqlDialectKind.TSql)]
    [InlineData("sqlserver", SqlDialectKind.TSql)]
    [InlineData("SQL Server", SqlDialectKind.TSql)]
    [InlineData("mssql", SqlDialectKind.TSql)]
    [InlineData("  TsQl  ", SqlDialectKind.TSql)]
    public void SessionDialectSelection_Parse_AcceptsEveryAlias(string input, SqlDialectKind expected) =>
        Assert.Equal(expected, SessionDialectSelection.Parse(input));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("oracle")]
    [InlineData("not-a-dialect")]
    public void SessionDialectSelection_Parse_RejectsUnknownValues(string input)
    {
        var exception = Assert.ThrowsAny<ArgumentException>(() => SessionDialectSelection.Parse(input));
        if (!string.IsNullOrWhiteSpace(input))
        {
            Assert.Contains(input, exception.Message);
            Assert.Contains("Native", exception.Message);
            Assert.Contains("TSql", exception.Message);
        }
    }

    [Fact]
    public void SessionDialectSelection_Parse_RejectsNull()
    {
        Assert.ThrowsAny<ArgumentException>(() => SessionDialectSelection.Parse(null!));
    }

    [Fact]
    public void SessionDialectSelection_TryParse_HandlesValidInvalidAndMissingValues()
    {
        Assert.True(SessionDialectSelection.TryParse("tsql", out var parsed));
        Assert.Equal(SqlDialectKind.TSql, parsed);
        Assert.False(SessionDialectSelection.TryParse(null, out _));
        Assert.False(SessionDialectSelection.TryParse("", out _));
        Assert.False(SessionDialectSelection.TryParse("   ", out _));
        Assert.False(SessionDialectSelection.TryParse("not-a-dialect", out _));
    }

    [Fact]
    public void SessionDialectSelection_FromProperties_ReadsAllKeySpellings()
    {
        Assert.Null(SessionDialectSelection.FromProperties(null));
        Assert.Null(SessionDialectSelection.FromProperties([]));
        Assert.Null(SessionDialectSelection.FromProperties(new Dictionary<string, string> { ["application_name"] = "tool" }));
        Assert.Equal(SqlDialectKind.TSql, SessionDialectSelection.FromProperties(new Dictionary<string, string>
        {
            ["SQL_Dialect"] = "TSql",
        }));
        Assert.Equal(SqlDialectKind.Postgres, SessionDialectSelection.FromProperties(new Dictionary<string, string>
        {
            ["application_name"] = "tool",
            ["dialect"] = "postgresql",
        }));
        Assert.Equal(SqlDialectKind.Sqlite, SessionDialectSelection.FromProperties(new Dictionary<string, string>
        {
            ["sqldialect"] = "sqlite3",
        }));
        Assert.ThrowsAny<ArgumentException>(() => SessionDialectSelection.FromProperties(new Dictionary<string, string>
        {
            ["dialect"] = "oracle",
        }));
    }

    [Fact]
    public void SessionDialectSelection_FromStartupParameters_ReadsDirectKeysAndOptions()
    {
        Assert.Null(SessionDialectSelection.FromStartupParameters(null));
        Assert.Null(SessionDialectSelection.FromStartupParameters(new Dictionary<string, string>()));
        Assert.Null(SessionDialectSelection.FromStartupParameters(new Dictionary<string, string>
        {
            ["application_name"] = "tool",
        }));
        Assert.Equal(SqlDialectKind.TSql, SessionDialectSelection.FromStartupParameters(new Dictionary<string, string>
        {
            ["dialect"] = "TSql",
        }));
        Assert.Equal(SqlDialectKind.Postgres, SessionDialectSelection.FromStartupParameters(new Dictionary<string, string>
        {
            ["sql_dialect"] = "postgresql",
        }));
        Assert.Equal(SqlDialectKind.Sqlite, SessionDialectSelection.FromStartupParameters(new Dictionary<string, string>
        {
            ["sqldialect"] = "sqlite",
        }));

        Assert.Null(SessionDialectSelection.FromStartupParameters(new Dictionary<string, string> { ["options"] = "" }));
        Assert.Null(SessionDialectSelection.FromStartupParameters(new Dictionary<string, string> { ["options"] = "   " }));
        Assert.Null(SessionDialectSelection.FromStartupParameters(new Dictionary<string, string> { ["options"] = "application_name=tool" }));
        Assert.Null(SessionDialectSelection.FromStartupParameters(new Dictionary<string, string> { ["options"] = "-c" }));
        Assert.Null(SessionDialectSelection.FromStartupParameters(new Dictionary<string, string> { ["options"] = "-c only" }));
        Assert.Equal(SqlDialectKind.TSql, SessionDialectSelection.FromStartupParameters(new Dictionary<string, string>
        {
            ["options"] = "-c dialect=TSql application_name=tool",
        }));
        Assert.Equal(SqlDialectKind.Postgres, SessionDialectSelection.FromStartupParameters(new Dictionary<string, string>
        {
            ["options"] = "--command dialect=postgresql",
        }));
        Assert.Equal(SqlDialectKind.Sqlite, SessionDialectSelection.FromStartupParameters(new Dictionary<string, string>
        {
            ["options"] = "--DIALECT=sqlite3",
        }));
        Assert.Equal(SqlDialectKind.Native, SessionDialectSelection.FromStartupParameters(new Dictionary<string, string>
        {
            ["options"] = "dialect=native",
        }));
        Assert.Equal(SqlDialectKind.TSql, SessionDialectSelection.FromStartupParameters(new Dictionary<string, string>
        {
            ["options"] = "-c application_name=tool dialect=tsql",
        }));
        Assert.ThrowsAny<ArgumentException>(() => SessionDialectSelection.FromStartupParameters(new Dictionary<string, string>
        {
            ["options"] = "-c dialect=oracle",
        }));
        Assert.ThrowsAny<ArgumentException>(() => SessionDialectSelection.FromStartupParameters(new Dictionary<string, string>
        {
            ["options"] = "--dialect=",
        }));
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

    [Fact]
    public async Task SessionManager_CreateSession_UsesDatabaseDialectAndSessionOverride()
    {
        var config = CreateConfiguration(new DatabaseInstanceConfiguration
        {
            Name = "smdb",
            DatabasePath = Path.Combine(_tempRoot, "smdb"),
            Dialect = SqlDialectKind.Native,
        });
        await using var registry = new DatabaseRegistry(Options.Create(config), NullLogger<DatabaseRegistry>.Instance);
        await registry.InitializeAsync();
        using var metrics = new MetricsCollector("dialect-config-tests");
        var quota = new TenantQuotaEnforcementService(
            Options.Create(config), metrics, NullLogger<TenantQuotaEnforcementService>.Instance);
        var manager = new SessionManager(registry, quota, NullLogger<SessionManager>.Instance);

        var overridden = await manager.CreateSessionAsync(
            "smdb", "tester", "local", DatabaseRole.Admin, "default", dialect: SqlDialectKind.TSql);
        Assert.Equal(SqlDialectKind.TSql, overridden.Dialect);

        var defaulted = await manager.CreateSessionAsync(
            "smdb", "tester", "local", DatabaseRole.Admin, "default");
        Assert.Equal(SqlDialectKind.Native, defaulted.Dialect);
    }

    private DatabaseRegistry CreateRegistry(params DatabaseInstanceConfiguration[] databases) =>
        new(Options.Create(CreateConfiguration(databases)), NullLogger<DatabaseRegistry>.Instance);

    private static ServerConfiguration CreateConfiguration(params DatabaseInstanceConfiguration[] databases) => new()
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
