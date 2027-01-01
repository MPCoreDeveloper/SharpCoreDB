// <copyright file="TestServerFixture.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using Grpc.Net.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SharpCoreDB.Server.Core;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using SharpCoreDB.Server.Core.Catalog;
using SharpCoreDB.Server.Core.Observability;
using SharpCoreDB.Server.Core.Security;
using SharpCoreDB.Server.Core.Tenancy;
using CoreDatabaseService = SharpCoreDB.Server.Core.DatabaseService;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// Provides an in-process server environment for integration testing.
/// Bootstraps DatabaseRegistry, SessionManager, and DatabaseService
/// without requiring network ports or TLS certificates.
/// C# 15: Primary constructor, collection expressions.
/// </summary>
public sealed class TestServerFixture : IAsyncLifetime
{
    private const string TestTlsPassword = "integration-test-pass";
    private readonly string _testDataDir;
    private ServiceProvider? _serviceProvider;
    private string _testTlsCertificatePath = string.Empty;
    private X509Certificate2? _binaryProtocolCertificate;
    private BinaryProtocolTlsOptions? _binaryProtocolTlsOptions;

    /// <summary>Gets the gRPC DatabaseService under test.</summary>
    public SharpCoreDB.Server.Protocol.DatabaseService.DatabaseServiceClient? Client { get; private set; }

    /// <summary>Gets the session manager for test assertions.</summary>
    public SessionManager? SessionManager { get; private set; }

    /// <summary>Gets the database registry for test assertions.</summary>
    public DatabaseRegistry? DatabaseRegistry { get; private set; }

    /// <summary>Gets a valid session ID created during initialization.</summary>
    public string? TestSessionId { get; private set; }

    /// <summary>Gets the JWT token service for creating test tokens.</summary>
    public JwtTokenService? TokenService { get; private set; }

    /// <summary>Gets tenant security audit store for test assertions.</summary>
    public TenantSecurityAuditStore? TenantSecurityAuditStore { get; private set; }

    /// <summary>Gets the row-level policy engine the binary protocol handler enforces with (issue #916).</summary>
    public RowLevelPolicyEngine? PolicyEngine { get; private set; }

    /// <summary>Gets the row-level policy repository (the master database's catalog) the SQL surface writes to (issue #916).</summary>
    public RowLevelPolicyRepository? PolicyRepository { get; private set; }

    /// <summary>Gets the database-grants repository wired into binary, gRPC, and REST authorization.</summary>
    public DatabaseGrantsRepository? GrantsRepository { get; private set; }

    /// <summary>Gets the database authorization service wired into the binary handler and session manager.</summary>
    public DatabaseAuthorizationService? AuthorizationService { get; private set; }

    /// <summary>
    /// Gets the MetricsCollector instance for observability assertions.
    /// </summary>
    public MetricsCollector GetMetricsCollector()
        => _serviceProvider!.GetRequiredService<MetricsCollector>();

    /// <summary>
    /// Gets an arbitrary service from the fixture's container (used by tests that build a middleware
    /// component such as <see cref="SharpCoreDB.Server.Core.Grpc.GrpcAuthorizationInterceptor"/> with the
    /// same dependencies the server host injects).
    /// </summary>
    public T GetRequiredService<T>()
        where T : notnull
        => _serviceProvider!.GetRequiredService<T>();

    /// <summary>
    /// Gets the HealthCheckService instance for observability assertions.
    /// </summary>
    public HealthCheckService GetHealthCheckService()
        => _serviceProvider!.GetRequiredService<HealthCheckService>();

    public TestServerFixture()
    {
        _testDataDir = Path.Combine(
            Path.GetTempPath(),
            "sharpcoredb-integration-tests",
            Guid.NewGuid().ToString("N")[..8]);
    }

    /// <summary>
    /// Gets the storage mode the <c>testdb</c> database is hosted in: <c>Directory</c> (the default) or
    /// <c>SingleFile</c>, for tests that run the same server behaviour on both storage layouts.
    /// </summary>
    public string StorageMode { get; init; } = "Directory";

    /// <summary>
    /// Gets the concurrency mode the <c>testdb</c> database is hosted with: <see cref="ConcurrencyMode.SingleWriter"/>
    /// (the default) or <see cref="ConcurrencyMode.MultiWriter"/> (requirement R-CW, the MVCC store).
    /// </summary>
    public ConcurrencyMode ConcurrencyMode { get; init; } = ConcurrencyMode.SingleWriter;

    /// <summary>
    /// Gets whether the wire listener is configured to fall back to the legacy cleartext password challenge over TLS
    /// when a user has no SCRAM-SHA-256 verifier. Defaults to <see langword="false"/>.
    /// </summary>
    public bool AllowCleartextPasswordFallback { get; init; }

    /// <summary>Gets whether the optional change notification service is enabled in the test server.</summary>
    public bool EnableNotifications { get; init; }

    /// <summary>Gets the optional node identity for the change notification feed.</summary>
    public string? NotificationsNodeId { get; init; }

    /// <summary>
    /// Initializes the in-process test server.
    /// </summary>
    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_testDataDir);
        _testTlsCertificatePath = Path.Combine(_testDataDir, "server-test.pfx");
        CreateServerCertificate(_testTlsCertificatePath, TestTlsPassword);

        var services = new ServiceCollection();

        // Add logging
        services.AddLogging(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Warning));

        // Add SharpCoreDB core services
        services.AddSharpCoreDB();

        // Configure server with test settings
        var testConfig = new ServerConfiguration
        {
            ServerName = "IntegrationTest",
            BindAddress = "127.0.0.1",
            GrpcPort = 0, // not used in-process
            DefaultDatabase = "testdb",
            Databases =
            [
                new DatabaseInstanceConfiguration
                {
                    Name = "testdb",
                    DatabasePath = Path.Combine(_testDataDir, StorageMode == "SingleFile" ? "testdb.scdb" : "testdb.db"),
                    StorageMode = StorageMode,
                    ConnectionPoolSize = 10,
                    ConcurrencyMode = this.ConcurrencyMode,
                },
                new DatabaseInstanceConfiguration
                {
                    Name = "master",
                    DatabasePath = Path.Combine(_testDataDir, "master.db"),
                    StorageMode = "Directory",
                    ConnectionPoolSize = 5,
                    IsSystemDatabase = true,
                },
            ],
            SystemDatabases = new SystemDatabasesConfiguration { Enabled = false },
            Notifications = new ChangeNotificationConfiguration
            {
                Enabled = EnableNotifications,
                QueueCapacity = 4,
                RetentionSize = 8,
                HeartbeatSeconds = 1,
                NodeId = NotificationsNodeId ?? Environment.MachineName,
            },
            Security = new SecurityConfiguration
            {
                TlsEnabled = true,
                TlsCertificatePath = _testTlsCertificatePath,
                TlsCertificatePassword = TestTlsPassword,
                MinimumTlsVersion = "Tls12",
                JwtSecretKey = "integration-test-secret-key-32chars!!",
                AllowCleartextPasswordFallback = AllowCleartextPasswordFallback,
                Users =
                [
                    new UserConfiguration
                    {
                        Username = "admin",
                        PasswordHash = "240be518fabd2724ddb6f04eeb1da5967448d7e831c08c8fa822809f74c720a9",
                        ScramVerifier = ScramSha256.CreateVerifier("admin123"),
                        Role = "admin",
                    },
                    new UserConfiguration
                    {
                        Username = "writer",
                        PasswordHash = ConfiguredUserPasswordHasher.Hash("writer123"),
                        Role = "writer",
                    },
                    new UserConfiguration
                    {
                        Username = "reader",
                        PasswordHash = "128a1cb71e153e042708de7ea043d9a030fc1a83fa258788e7ef7aa23309eb72",
                        ScramVerifier = ScramSha256.CreateVerifier("reader123"),
                        Role = "reader",
                    },
                    new UserConfiguration
                    {
                        Username = "test-user",
                        PasswordHash = "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08",
                        Role = "admin",
                    },
                ],
            },
        };

        services.AddSingleton(Options.Create(testConfig));
        _binaryProtocolCertificate = ServerTlsCertificateLoader.Load(testConfig.Security);
        _binaryProtocolTlsOptions = new BinaryProtocolTlsOptions(
            _binaryProtocolCertificate,
            ServerTlsCertificateLoader.ResolveEnabledProtocols(testConfig.Security.MinimumTlsVersion));
        services.AddSingleton<DatabaseRegistry>();
        services.AddSingleton<TenantQuotaEnforcementService>();
        services.AddSingleton<TenantBackupRestoreService>();
        services.AddSingleton<TenantMigrationPlanningService>();
        services.AddSingleton<PgCatalogService>();
        services.AddSingleton(sp => new DatabaseGrantsRepository(
            sp.GetRequiredService<DatabaseRegistry>().GetDatabase("master")!,
            sp.GetRequiredService<TenantSecurityAuditService>(),
            sp.GetRequiredService<ILogger<DatabaseGrantsRepository>>()));
        services.AddSingleton<DatabaseAuthorizationService>();
        services.AddSingleton<SessionManager>();
        services.AddSingleton<RbacService>();
        services.AddSingleton<UserAuthenticationService>();
        services.AddSingleton<CertificateAuthenticationService>();
        services.AddSingleton<TenantAccessAuditStore>();
        services.AddSingleton<TenantSecurityAuditStore>();
        services.AddSingleton<TenantSecurityAuditService>();
        services.AddSingleton<ITenantEncryptionKeyProvider, ConfigurationTenantEncryptionKeyProvider>();
        services.AddSingleton<TenantEncryptionKeyRotationService>();
        services.AddSingleton<TenantAuthorizationPolicyService>();
        services.AddSingleton(new MetricsCollector("test-server"));
        services.AddSingleton<HealthCheckService>();
        services.AddSingleton(new JwtTokenService(
            testConfig.Security.JwtSecretKey, 1));

        _serviceProvider = services.BuildServiceProvider();

        DatabaseRegistry = _serviceProvider.GetRequiredService<DatabaseRegistry>();
        TokenService = _serviceProvider.GetRequiredService<JwtTokenService>();
        TenantSecurityAuditStore = _serviceProvider.GetRequiredService<TenantSecurityAuditStore>();

        // Initialize databases
        await DatabaseRegistry.InitializeAsync(CancellationToken.None);

        // Database grants are wired the way the server host wires them; the empty table preserves role-governed users.
        GrantsRepository = _serviceProvider.GetRequiredService<DatabaseGrantsRepository>();
        await GrantsRepository.InitializeGrantsSchemaAsync(CancellationToken.None);
        AuthorizationService = _serviceProvider.GetRequiredService<DatabaseAuthorizationService>();
        SessionManager = _serviceProvider.GetRequiredService<SessionManager>();

        // Issue #916: the row-level policy engine and its catalog repository (the master database), wired the way the
        // server host wires them, so CREATE POLICY / DROP POLICY / ALTER TABLE … ENABLE ROW LEVEL SECURITY work over
        // the binary protocol the same way.
        PolicyEngine = new RowLevelPolicyEngine(_serviceProvider.GetRequiredService<ILogger<RowLevelPolicyEngine>>());
        PolicyRepository = new RowLevelPolicyRepository(
            DatabaseRegistry.GetDatabase("master")!,
            PolicyEngine,
            _serviceProvider.GetRequiredService<ILogger<RowLevelPolicyRepository>>());
        await PolicyRepository.InitializePolicySchemaAsync(CancellationToken.None);

        // Create a test session for convenience
        var session = await SessionManager.CreateSessionAsync(
            "testdb",
            "test-user",
            "127.0.0.1:0",
            DatabaseRole.Admin,
            cancellationToken: CancellationToken.None);
        TestSessionId = session.SessionId;
    }

    /// <summary>
    /// Gets the DatabaseService instance for direct testing (bypasses gRPC transport).
    /// </summary>
    public CoreDatabaseService CreateDatabaseService()
    {
        return new CoreDatabaseService(
            DatabaseRegistry!,
            SessionManager!,
            _serviceProvider!.GetRequiredService<UserAuthenticationService>(),
            _serviceProvider!.GetRequiredService<TenantQuotaEnforcementService>(),
            _serviceProvider!.GetRequiredService<TenantSecurityAuditService>(),
            _serviceProvider!.GetRequiredService<ILogger<Core.DatabaseService>>(),
            _serviceProvider!.GetRequiredService<MetricsCollector>());
    }

    /// <summary>
    /// Gets the PgCatalogService instance for direct testing.
    /// </summary>
    public PgCatalogService GetPgCatalogService()
        => _serviceProvider!.GetRequiredService<PgCatalogService>();

    /// <summary>
    /// Creates a <see cref="BinaryProtocolHandler"/> wired to the test DI container.
    /// </summary>
    public BinaryProtocolHandler CreateBinaryProtocolHandler()
    {
        return new BinaryProtocolHandler(
            DatabaseRegistry!,
            SessionManager!,
            _serviceProvider!.GetRequiredService<UserAuthenticationService>(),
            _serviceProvider!.GetRequiredService<TenantAuthorizationPolicyService>(),
            _serviceProvider!.GetRequiredService<PgCatalogService>(),
            _serviceProvider!.GetRequiredService<MetricsCollector>(),
            _serviceProvider!.GetRequiredService<ILogger<BinaryProtocolHandler>>(),
            _binaryProtocolTlsOptions!,
            databaseAuthorizationService: AuthorizationService,
            rowLevelPolicyEngine: PolicyEngine,
            rowLevelPolicyRepository: PolicyRepository);
    }

    /// <summary>
    /// Creates a <see cref="BinaryProtocolHandler"/> that reports into <paramref name="logger"/> instead of
    /// the DI logger, so tests can assert on what the handler logs for a given connection outcome.
    /// </summary>
    public BinaryProtocolHandler CreateBinaryProtocolHandler(ILogger<BinaryProtocolHandler> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);

        return new BinaryProtocolHandler(
            DatabaseRegistry!,
            SessionManager!,
            _serviceProvider!.GetRequiredService<UserAuthenticationService>(),
            _serviceProvider!.GetRequiredService<TenantAuthorizationPolicyService>(),
            _serviceProvider!.GetRequiredService<PgCatalogService>(),
            _serviceProvider!.GetRequiredService<MetricsCollector>(),
            logger,
            _binaryProtocolTlsOptions!,
            databaseAuthorizationService: AuthorizationService);
    }

    /// <summary>
    /// Creates a new test session for the specified database.
    /// </summary>
    public async Task<string> CreateSessionAsync(string databaseName = "testdb")
    {
        var session = await SessionManager!.CreateSessionAsync(
            databaseName,
            "test-user",
            "127.0.0.1:0",
            DatabaseRole.Admin,
            cancellationToken: CancellationToken.None);
        return session.SessionId;
    }

    /// <summary>
    /// Executes SQL directly on the test database (setup helper).
    /// </summary>
    public async Task ExecuteSetupSqlAsync(string sql)
    {
        var db = DatabaseRegistry!.GetDatabase("testdb")
            ?? throw new InvalidOperationException("testdb not found");
        await using var conn = await db.GetConnectionAsync(CancellationToken.None);
        conn.Database.ExecuteSQL(sql);
    }

    /// <summary>Executes a setup query directly on the test database (assertion helper).</summary>
    public async Task<List<Dictionary<string, object>>> QuerySetupSqlAsync(string sql)
    {
        var db = DatabaseRegistry!.GetDatabase("testdb")
            ?? throw new InvalidOperationException("testdb not found");
        await using var conn = await db.GetConnectionAsync(CancellationToken.None);
        return conn.Database.ExecuteQuery(sql, []);
    }

    /// <summary>
    /// Cleans up all test resources.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (DatabaseRegistry is not null)
        {
            await DatabaseRegistry.ShutdownAsync(CancellationToken.None);
        }

        if (_serviceProvider is not null)
        {
            await _serviceProvider.DisposeAsync();
        }

        _binaryProtocolCertificate?.Dispose();
        _binaryProtocolCertificate = null;

        try
        {
            if (Directory.Exists(_testDataDir))
            {
                Directory.Delete(_testDataDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup
        }
    }

    private static void CreateServerCertificate(string path, string password)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var subjectAlternativeNames = new SubjectAlternativeNameBuilder();
        subjectAlternativeNames.AddDnsName("localhost");
        subjectAlternativeNames.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(subjectAlternativeNames.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
            critical: false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") },
            critical: false));

        using var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-5),
            DateTimeOffset.UtcNow.AddDays(1));
        File.WriteAllBytes(path, certificate.Export(X509ContentType.Pfx, password));
    }
}
