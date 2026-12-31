// <copyright file="NetworkServerGrpcIssue1214Tests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SharpCoreDB.Server.Core;
using SharpCoreDB.Server.Core.Catalog;
using SharpCoreDB.Server.Core.Observability;
using SharpCoreDB.Server.Core.Security;
using SharpCoreDB.Server.Core.Tenancy;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Regression tests for issue #1214: NetworkServer must not report Running when its configured gRPC port is not
/// listening; it fails fast instead.
/// </summary>
public sealed class NetworkServerGrpcIssue1214Tests : IAsyncLifetime
{
    private string _testDataDir = string.Empty;
    private ServiceProvider _serviceProvider = null!;
    private NetworkServer _server = null!;

    public async ValueTask InitializeAsync()
    {
        _testDataDir = Path.Combine(Path.GetTempPath(), "sharpcoredb-grpc-1214", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_testDataDir);
        var config = CreateConfiguration(_testDataDir, GetFreePort());
        var registry = new DatabaseRegistry(Options.Create(config), NullLogger<DatabaseRegistry>.Instance);
        await registry.InitializeAsync(CancellationToken.None);
        var served = registry.GetDatabase("testdb")!;

        var services = new ServiceCollection();
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton(registry);
        services.AddSingleton(Options.Create(config));
        services.AddSingleton<PgCatalogService>();
        services.AddSingleton<SessionManager>();
        services.AddSingleton<TenantQuotaEnforcementService>();
        services.AddSingleton<TenantBackupRestoreService>();
        services.AddSingleton<TenantMigrationPlanningService>();
        services.AddSingleton<RbacService>();
        services.AddSingleton<UserAuthenticationService>();
        services.AddSingleton<TenantAccessAuditStore>();
        services.AddSingleton<TenantSecurityAuditStore>();
        services.AddSingleton<TenantSecurityAuditService>();
        services.AddSingleton<ITenantEncryptionKeyProvider, ConfigurationTenantEncryptionKeyProvider>();
        services.AddSingleton<TenantEncryptionKeyRotationService>();
        services.AddSingleton<TenantAuthorizationPolicyService>();
        services.AddSingleton(new MetricsCollector("grpc-1214-test"));
        services.AddSingleton<HealthCheckService>();
        services.AddSingleton(new JwtTokenService(config.Security.JwtSecretKey, config.Security.JwtExpirationHours));
        services.AddSingleton(sp => new TenantCatalogRepository(served, sp.GetRequiredService<ILogger<TenantCatalogRepository>>()));
        services.AddSingleton(sp => new DatabaseGrantsRepository(
            served,
            sp.GetRequiredService<TenantSecurityAuditService>(),
            sp.GetRequiredService<ILogger<DatabaseGrantsRepository>>()));
        services.AddSingleton(sp => new RowLevelPolicyEngine(sp.GetRequiredService<ILogger<RowLevelPolicyEngine>>()));
        services.AddSingleton(sp => new RowLevelPolicyRepository(
            served,
            sp.GetRequiredService<RowLevelPolicyEngine>(),
            sp.GetRequiredService<ILogger<RowLevelPolicyRepository>>()));
        services.AddSingleton<NetworkServer>();

        _serviceProvider = services.BuildServiceProvider();
        _server = _serviceProvider.GetRequiredService<NetworkServer>();
    }

    [Fact]
    public async Task StartAsync_WhenGrpcPortIsNotListening_ThrowsAndDoesNotReportRunning()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => _server.StartAsync(CancellationToken.None));
        Assert.NotEqual(ServerStatus.Running, _server.Status);
        Assert.NotEqual(ServerStatus.Running, _server.GetHealthMetrics().Status);
    }

    public async ValueTask DisposeAsync()
    {
        if (_serviceProvider is not null)
        {
            await _serviceProvider.DisposeAsync();
        }

        try
        {
            if (Directory.Exists(_testDataDir))
            {
                Directory.Delete(_testDataDir, recursive: true);
            }
        }
        catch
        {
            // best-effort cleanup
        }
    }

    private static int GetFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static ServerConfiguration CreateConfiguration(string dataDirectory, int grpcPort) => new()
    {
        ServerName = "NetworkServerGrpcIssue1214Tests",
        BindAddress = "127.0.0.1",
        GrpcPort = grpcPort,
        EnableBinaryProtocol = false,
        DefaultDatabase = "testdb",
        Databases =
        [
            new DatabaseInstanceConfiguration
            {
                Name = "testdb",
                DatabasePath = Path.Combine(dataDirectory, "testdb.db"),
                StorageMode = "Directory",
                ConnectionPoolSize = 5,
            },
        ],
        SystemDatabases = new SystemDatabasesConfiguration { Enabled = false, MasterDatabaseName = "master" },
        Security = new SecurityConfiguration
        {
            TlsEnabled = true,
            TlsCertificatePath = "dummy.pem",
            TlsPrivateKeyPath = "dummy.key",
            JwtSecretKey = "integration-test-secret-key-32chars!!",
        },
    };
}
