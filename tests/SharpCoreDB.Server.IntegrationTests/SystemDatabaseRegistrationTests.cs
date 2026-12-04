// <copyright file="SystemDatabaseRegistrationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SharpCoreDB.Server.Core;
using System.Text.Json;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// System-database registration on startup.
/// <para>
/// Issue #550 (2026-12-04): the published container died on
/// <c>Database 'master' is already registered</c>. The shipped <c>appsettings.json</c> lists master and model
/// in <c>Server:Databases</c> and leaves <c>Server:SystemDatabases:Enabled</c> at its default <c>true</c>, so
/// <see cref="DatabaseRegistry.InitializeAsync"/> registered the configured master and then the system pass
/// tried to register a second one. A default <c>docker run</c> of the image therefore never reached "healthy";
/// the only way in was to disable system databases.
/// </para>
/// </summary>
public sealed class SystemDatabaseRegistrationTests : IAsyncLifetime
{
    private readonly string _dataDir = Path.Combine(
        Path.GetTempPath(),
        "sharpcoredb-system-database-tests",
        Guid.NewGuid().ToString("N")[..8]);

    private DatabaseRegistry? _registry;

    /// <inheritdoc />
    public ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_dataDir);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_registry is not null)
        {
            await _registry.ShutdownAsync(CancellationToken.None);
        }

        try
        {
            if (Directory.Exists(_dataDir))
            {
                Directory.Delete(_dataDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    [Fact]
    public async Task InitializeAsync_WhenConfiguredDatabasesAlreadyListTheSystemDatabases_RegistersEachOnce()
    {
        // The shipped Server:Databases list (master, model, msdb, tempdb, appdb) with the default
        // SystemDatabases:Enabled = true. Storage flags that only matter to the engine (encryption,
        // read-only) are left neutral so this test isolates registration and nothing else.
        var config = CreateConfiguration(
            new SystemDatabasesConfiguration { Enabled = true },
            [
                CreateDatabase("master", "master.scdb"),
                CreateDatabase("model", "model.scdb"),
                CreateDatabase("msdb", "msdb.scdb"),
                CreateDatabase("tempdb", "tempdb.scdb"),
                CreateDatabase("appdb", "appdb.scdb"),
            ]);

        _registry = new DatabaseRegistry(Options.Create(config), NullLogger<DatabaseRegistry>.Instance);

        await _registry.InitializeAsync(CancellationToken.None);

        var names = _registry.DatabaseNames;
        Assert.Equal(5, names.Count);
        Assert.Single(names, name => name == "master");
        Assert.Single(names, name => name == "model");

        // The configured entry wins: the derived "<databases[0]>/../master.db" path must not replace it.
        Assert.Equal(
            Path.Combine(_dataDir, "master.scdb"),
            _registry.GetDatabase("master")!.Configuration.DatabasePath);
    }

    [Fact]
    public async Task InitializeAsync_WhenTheSystemDatabasesAreNotConfigured_RegistersThemAnyway()
    {
        // The other half of the same rule: with SystemDatabases enabled and no master/model entry in
        // Server:Databases, the system pass still has to create them.
        var config = CreateConfiguration(
            new SystemDatabasesConfiguration { Enabled = true },
            [CreateDatabase("appdb", "appdb.scdb")]);

        _registry = new DatabaseRegistry(Options.Create(config), NullLogger<DatabaseRegistry>.Instance);

        await _registry.InitializeAsync(CancellationToken.None);

        Assert.True(_registry.DatabaseExists("master"));
        Assert.True(_registry.DatabaseExists("model"));
        Assert.Equal(3, _registry.DatabaseNames.Count);
    }

    [Fact]
    public void ShippedAppSettings_EnableSystemDatabases_AndAlreadyListMasterAndModel()
    {
        // The contract that made the container unstartable. If either half ever changes, the registry's
        // "configured entry wins" rule stops being exercised by the shipped defaults and this fact says so.
        var path = FindShippedAppSettings();
        if (path is null)
        {
            Assert.Skip("src/SharpCoreDB.Server/appsettings.json was not found above the test output directory.");
            return;
        }

        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var server = document.RootElement.GetProperty("Server");

        Assert.True(
            server.GetProperty("SystemDatabases").GetProperty("Enabled").GetBoolean(),
            "The shipped configuration must keep the system-database pass enabled for this defect to be covered.");

        var configuredNames = server.GetProperty("Databases")
            .EnumerateArray()
            .Select(database => database.GetProperty("Name").GetString())
            .ToList();

        Assert.Contains("master", configuredNames);
        Assert.Contains("model", configuredNames);
    }

    private static string? FindShippedAppSettings()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "src", "SharpCoreDB.Server", "appsettings.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        return null;
    }

    private DatabaseInstanceConfiguration CreateDatabase(string name, string fileName) => new()
    {
        Name = name,
        DatabasePath = Path.Combine(_dataDir, fileName),
        StorageMode = "SingleFile",
        ConnectionPoolSize = 5,
        IsSystemDatabase = name is "master" or "model" or "msdb" or "tempdb",
    };

    private ServerConfiguration CreateConfiguration(
        SystemDatabasesConfiguration systemDatabases,
        List<DatabaseInstanceConfiguration> databases) => new()
        {
            ServerName = "SystemDatabaseRegistrationTests",
            BindAddress = "127.0.0.1",
            GrpcPort = 0,
            DefaultDatabase = "appdb",
            Databases = databases,
            SystemDatabases = systemDatabases,
            Security = new SecurityConfiguration
            {
                TlsEnabled = true,
                TlsCertificatePath = "dummy.pem",
                TlsPrivateKeyPath = "dummy.key",
                JwtSecretKey = "integration-test-secret-key-32chars!!",
            },
        };
}
