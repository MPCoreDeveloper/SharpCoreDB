// <copyright file="Program.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.IO.Compression;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.Certificate;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Serilog;
using SharpCoreDB.Server.Core;
using SharpCoreDB.Server.Core.Catalog;
using SharpCoreDB.Server.Core.Grpc;
using SharpCoreDB.Server.Core.Observability;
using SharpCoreDB.Server.Core.Security;
using SharpCoreDB.Server.Core.Tenancy;
using SharpCoreDB.Server.Core.WebSockets;
using SafeWebCore.Builder;
using SafeWebCore.Extensions;
using SafeWebCore.Options;

// Create and configure the host
var builder = WebApplication.CreateBuilder(args);

var customAppSettingsPath = TryResolveCustomAppSettingsPath(args);
if (!string.IsNullOrWhiteSpace(customAppSettingsPath))
{
    builder.Configuration.AddJsonFile(customAppSettingsPath, optional: false, reloadOnChange: false);
}

var serverConfig = builder.Configuration.GetSection("Server").Get<ServerConfiguration>()
    ?? throw new InvalidOperationException("Server configuration is missing");

if (string.IsNullOrWhiteSpace(serverConfig.Security.JwtSecretKey) || serverConfig.Security.JwtSecretKey.Length < 32)
{
    throw new InvalidOperationException("JWT secret key must be at least 32 characters.");
}

// Configure Serilog
Log.Logger = new LoggerConfiguration()
    .ReadFrom.Configuration(builder.Configuration)
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .WriteTo.File(
        "logs/sharpcoredb-server-.log",
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 30)
    .CreateLogger();

builder.Host.UseSerilog();

// Configure Kestrel for gRPC and HTTPS
builder.WebHost.ConfigureKestrel((context, options) =>
{
    var config = context.Configuration.GetSection("Server").Get<ServerConfiguration>();
    if (config is null)
    {
        throw new InvalidOperationException("Server configuration is missing");
    }

    if (!config.Security.TlsEnabled)
    {
        throw new InvalidOperationException("TLS must be enabled. Plain HTTP is not supported.");
    }

    if (string.IsNullOrWhiteSpace(config.Security.TlsCertificatePath))
    {
        throw new InvalidOperationException("TLS certificate path is required.");
    }

    var certificatePath = config.Security.TlsCertificatePath;
    var isPfxCertificate = string.Equals(Path.GetExtension(certificatePath), ".pfx", StringComparison.OrdinalIgnoreCase);
    if (!isPfxCertificate && string.IsNullOrWhiteSpace(config.Security.TlsPrivateKeyPath))
    {
        throw new InvalidOperationException("TLS private key path is required when TLS certificate is not a PFX file.");
    }

    var tlsVersion = config.Security.MinimumTlsVersion;
    var minimumTls = tlsVersion switch
    {
        "Tls12" => SslProtocols.Tls12 | SslProtocols.Tls13,
        "Tls13" => SslProtocols.Tls13,
        _ => throw new InvalidOperationException($"Unsupported TLS version: {tlsVersion}"),
    };

    options.ConfigureHttpsDefaults(httpsOptions =>
    {
        httpsOptions.SslProtocols = minimumTls;

        // Mutual TLS: request client certificates when enabled
        if (config.Security.EnableMutualTls)
        {
            httpsOptions.ClientCertificateMode = Microsoft.AspNetCore.Server.Kestrel.Https.ClientCertificateMode.AllowCertificate;
        }
    });

    // gRPC endpoint
    if (config.EnableGrpc)
    {
        ListenOn(options, config.BindAddress, config.GrpcPort, listenOptions =>
        {
            listenOptions.Protocols = config.EnableGrpcHttp3
                ? HttpProtocols.Http2 | HttpProtocols.Http3
                : HttpProtocols.Http2;
            ConfigureHttpsEndpoint(listenOptions, config.Security);
        });
    }

    // HTTPS API endpoint
    if (config.EnableHttpsApi)
    {
        ListenOn(options, config.BindAddress, config.HttpsApiPort, listenOptions =>
        {
            listenOptions.Protocols = HttpProtocols.Http1AndHttp2;
            ConfigureHttpsEndpoint(listenOptions, config.Security);
        });
    }
});

// Configure JWT authentication
var jwtKey = Encoding.ASCII.GetBytes(serverConfig.Security.JwtSecretKey);
var tokenValidationParameters = new TokenValidationParameters
{
    ValidateIssuerSigningKey = true,
    IssuerSigningKey = new SymmetricSecurityKey(jwtKey),
    ValidateIssuer = false,
    ValidateAudience = false,
    ClockSkew = TimeSpan.Zero,
    ValidateLifetime = true,
};

builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
.AddJwtBearer(options =>
{
    options.TokenValidationParameters = tokenValidationParameters;
    options.Audience = "sharpcoredb-server";
    options.Authority = null; // Self-issued tokens
    options.IncludeErrorDetails = builder.Environment.IsDevelopment();
    options.MapInboundClaims = true;
})
.AddCertificate(options =>
{
    options.AllowedCertificateTypes = serverConfig.Security.EnableMutualTls
        ? CertificateTypes.All
        : CertificateTypes.Chained;
    options.RevocationMode = X509RevocationMode.NoCheck;
    options.ValidateCertificateUse = true;
    options.Events = new CertificateAuthenticationEvents
    {
        OnCertificateValidated = context =>
        {
            var certService = context.HttpContext.RequestServices
                .GetRequiredService<CertificateAuthenticationService>();
            var result = certService.ValidateAndMapCertificate(context.ClientCertificate);

            if (result.IsAuthenticated)
            {
                context.Principal = result.Principal;
                context.Success();
            }
            else
            {
                context.Fail(result.ErrorMessage ?? "Certificate validation failed");
            }

            return Task.CompletedTask;
        },
        OnAuthenticationFailed = context =>
        {
            Log.Warning("Client certificate authentication failed: {Error}", context.Exception?.Message);
            context.Fail(context.Exception?.Message ?? "Certificate authentication failed");
            return Task.CompletedTask;
        },
    };
})
.AddCookie("WebAdmin", options =>
{
    options.LoginPath = "/admin/login";
    options.LogoutPath = "/admin/logout";
    options.AccessDeniedPath = "/admin/login";
    options.Cookie.Name = "SharpCoreDB.Admin";
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Strict;
    options.ExpireTimeSpan = TimeSpan.FromHours(serverConfig.Security.JwtExpirationHours);
    options.SlidingExpiration = false;
});

// Configure rate limiting for gRPC (fixed-window per IP)
builder.Services.AddRateLimiter(options =>
{
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = serverConfig.Performance.MaxConcurrentQueries,
                Window = TimeSpan.FromSeconds(10),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 100,
            }));

    options.OnRejected = (context, _) =>
    {
        context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        return ValueTask.CompletedTask;
    };
});

// Add services
builder.Services.AddGrpc(options =>
{
    options.EnableDetailedErrors = builder.Environment.IsDevelopment();
    options.MaxReceiveMessageSize = 100 * 1024 * 1024; // 100MB
    options.MaxSendMessageSize = 100 * 1024 * 1024;
    options.ResponseCompressionAlgorithm = "gzip";
    options.ResponseCompressionLevel = CompressionLevel.Fastest;
    options.Interceptors.Add<GrpcRequestMetricsInterceptor>();
    options.Interceptors.Add<GrpcAuthorizationInterceptor>();
});

builder.Services.AddGrpcReflection();

// Add MVC for REST API
builder.Services.AddControllers();
builder.Services.AddHttpContextAccessor();

// Security response headers via SafeWebCore.
// Global baseline covers all protocols (gRPC, REST, WebSocket).
// The /admin path policy adds full browser-specific headers and a nonce-based CSP
// for the Razor Pages web admin. CSP is intentionally off at the global level
// because gRPC/JSON responses have no HTML surface to protect.
builder.Services.AddNetSecureHeaders(opts =>
{
    // ── Global baseline (all routes) ─────────────────────────────────────
    opts.EnableHsts = true;
    opts.HstsValue = "max-age=63072000; includeSubDomains; preload";
    opts.EnableXContentTypeOptions = true;
    opts.EnableReferrerPolicy = true;
    opts.ReferrerPolicyValue = "no-referrer";
    opts.RemoveServerHeader = true;

    // Framing, CSP and cross-origin isolation are HTML/browser-only concerns:
    // disabled globally so that gRPC and JSON API responses are unaffected.
    opts.EnableCsp = false;
    opts.EnableXFrameOptions = false;
    opts.EnablePermissionsPolicy = false;
    opts.EnableCoep = false;
    opts.EnableCoop = false;
    opts.EnableCorp = false;
    opts.EnableXDnsPrefetchControl = false;
    opts.EnableXPermittedCrossDomainPolicies = false;

    // ── /admin path policy (Razor Pages web admin) ───────────────────────
    // Full browser security headers + nonce-based CSP.
    // Longest-prefix matching in SafeWebCore means /admin wins over the global default.
    opts.PathPolicies.Add(new PathPolicyOptions
    {
        PathPrefix = "/admin",
        Options = new NetSecureHeadersOptions
        {
            EnableHsts = true,
            HstsValue = "max-age=63072000; includeSubDomains; preload",
            EnableXFrameOptions = true,
            XFrameOptionsValue = "DENY",
            EnableXContentTypeOptions = true,
            EnableReferrerPolicy = true,
            ReferrerPolicyValue = "no-referrer",
            EnablePermissionsPolicy = true,
            PermissionsPolicyValue = "camera=(), microphone=(), geolocation=()",
            EnableCoep = true,
            CoepValue = "require-corp",
            EnableCoop = true,
            CoopValue = "same-origin",
            EnableCorp = true,
            CorpValue = "same-origin",
            EnableXDnsPrefetchControl = true,
            EnableXPermittedCrossDomainPolicies = true,
            RemoveServerHeader = true,
            EnableCsp = true,
            // Nonce-based CSP: SafeWebCore TagHelper auto-injects nonce on <style> elements.
            // No script-src needed — the web admin has no JavaScript.
            Csp = new CspBuilder()
                .DefaultSrc("'none'")
                .StyleSrc("'nonce-{nonce}'")
                .ImgSrc("'self' data:")
                .FormAction("'self'")
                .FrameAncestors("'none'")
                .BaseUri("'none'")
                .UpgradeInsecureRequests()
                .Build(),
        },
    });
});

// Add optional web admin Razor Pages
if (serverConfig.EnableWebAdmin)
{
    builder.Services.AddRazorPages(options =>
    {
        options.Conventions.AuthorizeFolder("/Admin", "WebAdmin");
        options.Conventions.AllowAnonymousToPage("/Admin/Login");
    }).WithRazorPagesRoot("/WebAdmin/Pages");

    builder.Services.AddRouting(options => options.LowercaseUrls = true);

    builder.Services.AddAuthorization(options =>
    {
        options.AddPolicy("WebAdmin", policy =>
        {
            policy.AuthenticationSchemes = ["WebAdmin"];
            policy.RequireAuthenticatedUser();
            policy.RequireRole("admin");
        });
    });

    builder.Services.AddAntiforgery(options =>
    {
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.HttpOnly = true;
    });
}

// Add server configuration
builder.Services.Configure<ServerConfiguration>(
    builder.Configuration.GetSection("Server"));

// One resolver for both master-database repositories: the tenant catalog and the database grants must
// serve the same database, and a misconfiguration has to fail once with the locator's diagnostic instead
// of differing per copy.
static DatabaseInstance ResolveMasterDatabase(IServiceProvider serviceProvider)
{
    var config = serviceProvider.GetRequiredService<IOptions<ServerConfiguration>>().Value;
    var registry = serviceProvider.GetRequiredService<DatabaseRegistry>();

    return MasterDatabaseLocator.TryResolve(
            registry,
            config.SystemDatabases.MasterDatabaseName,
            config.DefaultDatabase)
        ?? throw new InvalidOperationException(MasterDatabaseLocator.DescribeUnresolved(
            registry,
            config.SystemDatabases.MasterDatabaseName,
            config.DefaultDatabase));
}

// Add core services
builder.Services.AddSingleton<NetworkServer>();
builder.Services.AddSingleton<DatabaseRegistry>();
builder.Services.AddSingleton(sp => new TenantCatalogRepository(
    ResolveMasterDatabase(sp),
    sp.GetRequiredService<ILogger<TenantCatalogRepository>>()));
builder.Services.AddSingleton<TenantProvisioningService>();
builder.Services.AddSingleton<TenantQuotaEnforcementService>();
builder.Services.AddSingleton<TenantBackupRestoreService>();
builder.Services.AddSingleton<TenantMigrationPlanningService>();
builder.Services.AddSingleton<PgCatalogService>();
builder.Services.AddSingleton<SessionManager>();
// Issue #563: CleanupExpiredSessionsAsync existed but nothing scheduled it, so a vanished client's storage
// transaction was never released. The reaper runs the sweep; the rollback itself is in RemoveSessionAsync.
builder.Services.AddHostedService<SharpCoreDB.Server.SessionReaperService>();
// Issue #612: scheduled full backups + retention run as a background service when Server:Backups:Enabled is true.
builder.Services.AddSingleton<SharpCoreDB.Server.Core.Tenancy.DatabaseBackupService>();
builder.Services.AddHostedService<SharpCoreDB.Server.DatabaseBackupSchedulerService>();
builder.Services.AddSingleton<RbacService>();
builder.Services.AddSingleton<FailedLoginThrottle>();
builder.Services.AddSingleton<UserAuthenticationService>();
builder.Services.AddSingleton<TenantAccessAuditStore>();
builder.Services.AddSingleton<TenantSecurityAuditStore>();
builder.Services.AddSingleton<TenantSecurityAuditService>();
builder.Services.AddSingleton<ITenantEncryptionKeyProvider, ConfigurationTenantEncryptionKeyProvider>();
builder.Services.AddSingleton<TenantEncryptionKeyRotationService>();
builder.Services.AddSingleton<TenantAuthorizationPolicyService>();
builder.Services.AddSingleton<CertificateAuthenticationService>();
builder.Services.AddSingleton<GrpcRequestMetricsInterceptor>();
builder.Services.AddSingleton<GrpcAuthorizationInterceptor>();
builder.Services.AddSingleton(sp => new JwtTokenService(
    serverConfig.Security.JwtSecretKey,
    serverConfig.Security.JwtExpirationHours));

// Add observability services
var metricsCollector = new MetricsCollector("sharpcoredb-server");
builder.Services.AddSingleton(metricsCollector);
builder.Services.AddSingleton<HealthCheckService>();
builder.Services.AddSingleton<StartupState>();

// Add health checks
builder.Services.AddHealthChecks();

// Add DatabaseService to DI
builder.Services.AddSingleton<DatabaseService>();
builder.Services.AddTransient<WebSocketHandler>();
builder.Services.AddSingleton(sp => new DatabaseGrantsRepository(
    ResolveMasterDatabase(sp),
    sp.GetRequiredService<TenantSecurityAuditService>(),
    sp.GetRequiredService<ILogger<DatabaseGrantsRepository>>()));
builder.Services.AddSingleton<DatabaseAuthorizationService>();

TryConfigureProjectionRuntime(builder.Services, serverConfig);

var app = builder.Build();

// Security response headers — must be first so all responses carry the headers,
// regardless of whether they hit an authenticated endpoint or error handler.
app.UseNetSecureHeaders();

// Use authentication and authorization middleware (BEFORE route mapping)
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

// Enable WebSocket protocol
if (serverConfig.EnableWebSocket)
{
    app.UseWebSockets(new WebSocketOptions
    {
        KeepAliveInterval = TimeSpan.FromSeconds(serverConfig.WebSocketKeepAliveSeconds),
    });

    app.Map(serverConfig.WebSocketPath, async (HttpContext context) =>
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("WebSocket upgrade required");
            return;
        }

        using var webSocket = await context.WebSockets.AcceptWebSocketAsync();
        var handler = context.RequestServices.GetRequiredService<WebSocketHandler>();
        await using (handler)
        {
            await handler.HandleAsync(webSocket, context.RequestAborted);
        }
    });
}

// Map gRPC services
app.MapGrpcService<DatabaseService>();

// Enable gRPC reflection for development
if (app.Environment.IsDevelopment())
{
    app.MapGrpcReflectionService();
}

// Map REST API controllers
app.MapControllers();

// Map health check endpoint
app.MapHealthChecks("/health");

// Map optional web admin Razor Pages UI
if (serverConfig.EnableWebAdmin)
{
    app.UseStaticFiles();
    app.MapRazorPages();
    Log.Information("🌐 Web Admin UI: Enabled (https://...:{Port}/admin)", serverConfig.HttpsApiPort);
}

// Map REST API endpoints (placeholder)
app.MapGet("/", () => new
{
    name = "SharpCoreDB Server",
    // Derived (ProductVersion), not a literal: the root document said "1.7.0" on the 2.3.1 build, and it is
    // the first thing a client or an operator reads after `curl -k https://host:8443/`.
    version = ProductVersion.Current,
    status = "running",
    transport = "HTTPS/TLS only",
});

// Map API health endpoint used by smoke tests and external tooling
// Health is served by DatabaseController so it can share the REST API surface
// without duplicating routes.

// Map detailed health endpoint
app.MapGet("/api/v1/health/detailed", (HealthCheckService healthService, StartupState startupState) =>
{
    if (!startupState.IsReady)
    {
        // Hardening: this endpoint is anonymous, and the startup failure is an exception message that names
        // the database and its path (a corrupt file, a missing key, a misconfigured storage mode). A probe
        // needs to know that startup failed and that it is not a transient state; it does not need the text,
        // which stays in the log where it was written with the stack trace.
        return Results.Json(new
        {
            status = startupState.ErrorMessage is null ? "starting" : "failed",
            errorCode = startupState.ErrorMessage is null ? "STARTUP_IN_PROGRESS" : "STARTUP_FAILED",
        }, statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    var health = healthService.GetDetailedHealth();
    return Results.Ok(health);
})
.WithName("DetailedHealth")
.AllowAnonymous()
.Produces<ServerHealthInfo>(StatusCodes.Status200OK)
.Produces(StatusCodes.Status503ServiceUnavailable);

// Start the server
Log.Information("Starting SharpCoreDB Server v{Version}", ProductVersion.Current);
Log.Information("🔒 Security Features:");
Log.Information("  • Security Headers (SafeWebCore): HSTS / X-Content-Type-Options / Referrer-Policy / Server removal");
Log.Information("  • Web Admin CSP: Nonce-based (active at /admin when EnableWebAdmin = true)");
Log.Information("  • TLS/HTTPS: {TlsVersion} (required, no plain HTTP)", serverConfig.Security.MinimumTlsVersion);
Log.Information("  • JWT Authentication: Enabled (via Bearer token)");
Log.Information("  • Mutual TLS (mTLS): {MtlsEnabled}", serverConfig.Security.EnableMutualTls);
Log.Information("  • RBAC: Admin / Writer / Reader roles");
Log.Information("  • Rate Limiting: {MaxConcurrentQueries} req/10s per IP", serverConfig.Performance.MaxConcurrentQueries);
Log.Information("🚀 Primary protocol (flagship): gRPC");
Log.Information("  • HTTP/3 (QUIC): {GrpcHttp3}", serverConfig.EnableGrpcHttp3);
Log.Information("  • Compression: gzip (fastest)");
Log.Information("  • Server Streaming Batching: 1000 rows/frame");
Log.Information("  • Endpoint: https://{Bind}:{Port}", serverConfig.BindAddress, serverConfig.GrpcPort);
Log.Information("📡 Secondary Protocols:");
Log.Information("  • Binary (PostgreSQL-compatible): {BinaryEnabled} (Port {BinaryPort})", serverConfig.EnableBinaryProtocol, serverConfig.BinaryProtocolPort);
Log.Information("  • HTTP REST API: {HttpEnabled} (Port {HttpPort})", serverConfig.EnableHttpsApi, serverConfig.HttpsApiPort);
Log.Information("  • WebSocket Streaming: {WsEnabled} (Path {WsPath})", serverConfig.EnableWebSocket, serverConfig.WebSocketPath);
Log.Information("📊 Hosted Databases: {Count}", serverConfig.Databases.Count);
foreach (var db in serverConfig.Databases.Take(3))
{
    Log.Information("  • {DatabaseName} ({StorageMode})", db.Name, db.StorageMode);
}
if (serverConfig.Databases.Count > 3)
{
    Log.Information("  ... and {More} more", serverConfig.Databases.Count - 3);
}

if (serverConfig.Projections.Enabled)
{
    Log.Information("🧩 Projection Runtime: Enabled");
    Log.Information("  • Hosted Worker: {Enabled}", serverConfig.Projections.EnableHostedWorker);
    Log.Information("  • Persistent Checkpoints: {Enabled}", serverConfig.Projections.UsePersistentCheckpoints);
    Log.Information("  • OpenTelemetry Projection Metrics: {Enabled}", serverConfig.Projections.UseOpenTelemetryMetrics);
}

try
{
    var startupState = app.Services.GetRequiredService<StartupState>();

    // Initialize the databases and resolve the master-database repositories BEFORE Kestrel starts
    // listening. Controller construction resolves these singletons, so with the previous order a
    // request that arrived between app.StartAsync and the registry initialization (or after a
    // misconfigured master database name) was answered with an unhandled 500 from the
    // tenant-catalog factory — the anonymous readiness endpoint /api/v1/health included, which can
    // therefore never return its documented 503 "starting". Resolving the repositories here turns
    // that into one clear startup failure instead of a 500 on every request. The binary-protocol
    // listener opens inside NetworkServer.StartAsync and is authenticated, so it may open first.
    var databaseRegistry = app.Services.GetRequiredService<DatabaseRegistry>();
    await databaseRegistry.InitializeAsync(app.Lifetime.ApplicationStopping);

    var networkServer = app.Services.GetRequiredService<NetworkServer>();
    await networkServer.StartAsync(app.Lifetime.ApplicationStopping);

    _ = app.Services.GetRequiredService<TenantCatalogRepository>();
    _ = app.Services.GetRequiredService<DatabaseGrantsRepository>();

    // Only now do the HTTPS API, gRPC and WebSocket endpoints accept connections.
    await app.StartAsync(app.Lifetime.ApplicationStopping);

    startupState.MarkReady();
    await app.WaitForShutdownAsync(app.Lifetime.ApplicationStopping);
}
catch (InvalidOperationException ex)
{
    app.Services.GetRequiredService<StartupState>().MarkFailed(ex.Message);
    Log.Fatal(ex, "SharpCoreDB Server failed startup validation");

    // A failed startup must be visible to service managers, scripts and CI, not only in the log.
    Environment.ExitCode = 1;
}
finally
{
    Log.Information("SharpCoreDB Server shutdown complete");
    await Log.CloseAndFlushAsync();
}

static void TryConfigureProjectionRuntime(IServiceCollection services, ServerConfiguration serverConfig)
{
    ArgumentNullException.ThrowIfNull(services);
    ArgumentNullException.ThrowIfNull(serverConfig);

    if (!serverConfig.Projections.Enabled)
    {
        return;
    }

    var projectionsAssembly = TryLoadOptionalAssembly("SharpCoreDB.Projections");
    var eventSourcingAssembly = TryLoadOptionalAssembly("SharpCoreDB.EventSourcing");
    if (projectionsAssembly is null || eventSourcingAssembly is null)
    {
        Log.Warning("Projection runtime is enabled but optional projection packages are not available. Skipping runtime wiring.");
        return;
    }

    var projectionExtensionsType = projectionsAssembly.GetType("SharpCoreDB.Projections.ProjectionServiceCollectionExtensions");
    var projectionEngineOptionsType = projectionsAssembly.GetType("SharpCoreDB.Projections.ProjectionEngineOptions");
    var projectionHostedServiceOptionsType = projectionsAssembly.GetType("SharpCoreDB.Projections.ProjectionHostedServiceOptions");
    var eventStoreType = eventSourcingAssembly.GetType("SharpCoreDB.EventSourcing.IEventStore");
    var sharpCoreDbEventStoreType = eventSourcingAssembly.GetType("SharpCoreDB.EventSourcing.SharpCoreDbEventStore");

    if (projectionExtensionsType is null ||
        projectionEngineOptionsType is null ||
        projectionHostedServiceOptionsType is null ||
        eventStoreType is null ||
        sharpCoreDbEventStoreType is null)
    {
        Log.Warning("Projection runtime is enabled but required projection/event sourcing types are unavailable. Skipping runtime wiring.");
        return;
    }

    var engineOptions = Activator.CreateInstance(projectionEngineOptionsType)
        ?? throw new InvalidOperationException("Failed to create projection engine options instance.");
    projectionEngineOptionsType.GetProperty("BatchSize")?.SetValue(engineOptions, serverConfig.Projections.BatchSize);
    projectionEngineOptionsType.GetProperty("PollInterval")?.SetValue(engineOptions, TimeSpan.FromMilliseconds(serverConfig.Projections.PollIntervalMilliseconds));
    projectionEngineOptionsType.GetProperty("RunOnStart")?.SetValue(engineOptions, serverConfig.Projections.RunOnStart);
    projectionEngineOptionsType.GetProperty("MaxIterations")?.SetValue(engineOptions, serverConfig.Projections.MaxIterations);
    services.AddSingleton(projectionEngineOptionsType, engineOptions);

    InvokeProjectionExtension(projectionExtensionsType, "AddSharpCoreDBProjections", services, null);

    services.AddSingleton(eventStoreType, serviceProvider =>
    {
        var registry = serviceProvider.GetRequiredService<DatabaseRegistry>();
        var configuredDatabaseName = string.IsNullOrWhiteSpace(serverConfig.Projections.DatabaseName)
            ? serverConfig.DefaultDatabase
            : serverConfig.Projections.DatabaseName;

        var databaseInstance = registry.GetDatabase(configuredDatabaseName)
            ?? throw new InvalidOperationException($"Projection runtime database '{configuredDatabaseName}' is not registered.");

        return Activator.CreateInstance(sharpCoreDbEventStoreType, databaseInstance.Database)
            ?? throw new InvalidOperationException("Failed to create projection event store.");
    });

    if (serverConfig.Projections.UsePersistentCheckpoints)
    {
        services.AddSingleton(typeof(SharpCoreDB.Interfaces.IDatabase), serviceProvider =>
        {
            var registry = serviceProvider.GetRequiredService<DatabaseRegistry>();
            var configuredDatabaseName = string.IsNullOrWhiteSpace(serverConfig.Projections.DatabaseName)
                ? serverConfig.DefaultDatabase
                : serverConfig.Projections.DatabaseName;

            var databaseInstance = registry.GetDatabase(configuredDatabaseName)
                ?? throw new InvalidOperationException($"Projection checkpoint database '{configuredDatabaseName}' is not registered.");

            return databaseInstance.Database;
        });

        InvokeProjectionExtension(projectionExtensionsType, "UseSharpCoreDBProjectionCheckpoints", services, serverConfig.Projections.CheckpointTableName);
    }

    if (serverConfig.Projections.UseOpenTelemetryMetrics)
    {
        InvokeProjectionExtension(projectionExtensionsType, "UseOpenTelemetryProjectionMetrics", services, null, null);
    }

    if (serverConfig.Projections.EnableHostedWorker)
    {
        var hostedServiceOptions = Activator.CreateInstance(projectionHostedServiceOptionsType)
            ?? throw new InvalidOperationException("Failed to create projection hosted service options instance.");

        projectionHostedServiceOptionsType.GetProperty("DatabaseId")?.SetValue(hostedServiceOptions, serverConfig.Projections.RuntimeDatabaseId);
        projectionHostedServiceOptionsType.GetProperty("TenantId")?.SetValue(hostedServiceOptions, serverConfig.Projections.RuntimeTenantId);
        projectionHostedServiceOptionsType.GetProperty("FromGlobalSequence")?.SetValue(hostedServiceOptions, serverConfig.Projections.FromGlobalSequence);
        services.AddSingleton(projectionHostedServiceOptionsType, hostedServiceOptions);

        InvokeProjectionExtension(projectionExtensionsType, "AddSharpCoreDBProjectionHostedWorker", services, null);
    }
}

static Assembly? TryLoadOptionalAssembly(string assemblyName)
{
    foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
    {
        if (string.Equals(assembly.GetName().Name, assemblyName, StringComparison.Ordinal))
        {
            return assembly;
        }
    }

    try
    {
        return Assembly.Load(assemblyName);
    }
    catch (FileNotFoundException)
    {
        return null;
    }
}

static void InvokeProjectionExtension(Type extensionType, string methodName, params object?[] args)
{
    var method = extensionType.GetMethods(BindingFlags.Public | BindingFlags.Static)
        .FirstOrDefault(candidate =>
            string.Equals(candidate.Name, methodName, StringComparison.Ordinal) &&
            candidate.GetParameters().Length == args.Length);

    if (method is null)
    {
        throw new InvalidOperationException($"Projection extension method '{methodName}' with {args.Length} arguments was not found.");
    }

    _ = method.Invoke(null, args);
}

// Listens on the configured bind address, as the PostgreSQL-wire listener does: gRPC and the HTTPS API listened on
// every interface whatever BindAddress said, so a server bound to 127.0.0.1 was still reachable from the network.
static void ListenOn(KestrelServerOptions options, string bindAddress, int port, Action<ListenOptions> configure)
{
    var address = bindAddress?.Trim() ?? string.Empty;
    if (address is "" or "*" or "0.0.0.0" or "+")
    {
        options.ListenAnyIP(port, configure);
    }
    else if (address.Equals("localhost", StringComparison.OrdinalIgnoreCase))
    {
        options.ListenLocalhost(port, configure);
    }
    else
    {
        options.Listen(System.Net.IPAddress.Parse(address), port, configure);
    }
}

static void ConfigureHttpsEndpoint(ListenOptions listenOptions, SecurityConfiguration security)
{
    ArgumentNullException.ThrowIfNull(listenOptions);
    ArgumentNullException.ThrowIfNull(security);

    if (string.IsNullOrWhiteSpace(security.TlsCertificatePath))
    {
        throw new InvalidOperationException("TLS certificate path is required.");
    }

    var certificatePath = security.TlsCertificatePath;
    var isPfxCertificate = string.Equals(Path.GetExtension(certificatePath), ".pfx", StringComparison.OrdinalIgnoreCase);

    if (isPfxCertificate)
    {
        if (string.IsNullOrWhiteSpace(security.TlsCertificatePassword))
        {
            listenOptions.UseHttps(certificatePath);
            return;
        }

        listenOptions.UseHttps(certificatePath, security.TlsCertificatePassword);
        return;
    }

    if (string.IsNullOrWhiteSpace(security.TlsPrivateKeyPath))
    {
        throw new InvalidOperationException("TLS private key path is required when TLS certificate is not a PFX file.");
    }

    listenOptions.UseHttps(certificatePath, security.TlsPrivateKeyPath);
}

static string? TryResolveCustomAppSettingsPath(string[] args)
{
    ArgumentNullException.ThrowIfNull(args);

    for (var i = 0; i < args.Length; i++)
    {
        var arg = args[i];

        if (string.Equals(arg, "--appsettings", StringComparison.OrdinalIgnoreCase))
        {
            if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
            {
                throw new InvalidOperationException("--appsettings requires a non-empty path value.");
            }

            return ResolveCustomAppSettingsPath(args[i + 1]);
        }

        const string Prefix = "--appsettings=";
        if (arg.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            var path = arg[Prefix.Length..];
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new InvalidOperationException("--appsettings requires a non-empty path value.");
            }

            return ResolveCustomAppSettingsPath(path);
        }
    }

    return null;
}

static string ResolveCustomAppSettingsPath(string path)
{
    ArgumentException.ThrowIfNullOrWhiteSpace(path);

    if (Path.IsPathRooted(path))
    {
        return Path.GetFullPath(path);
    }

    var visitedCandidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (var basePath in GetCandidateBaseDirectories())
    {
        string candidate;
        try
        {
            candidate = Path.GetFullPath(path, basePath);
        }
        catch (Exception)
        {
            continue;
        }

        if (!visitedCandidates.Add(candidate))
        {
            continue;
        }

        if (File.Exists(candidate))
        {
            return candidate;
        }
    }

    return Path.GetFullPath(path);
}

static IEnumerable<string> GetCandidateBaseDirectories()
{
    foreach (var baseDirectory in EnumerateBaseDirectories())
    {
        if (string.IsNullOrWhiteSpace(baseDirectory) || !Directory.Exists(baseDirectory))
        {
            continue;
        }

        var directory = new DirectoryInfo(baseDirectory);
        while (directory is not null)
        {
            yield return directory.FullName;
            directory = directory.Parent;
        }
    }
}

static IEnumerable<string?> EnumerateBaseDirectories()
{
    yield return Environment.GetEnvironmentVariable("GITHUB_WORKSPACE");
    yield return Environment.GetEnvironmentVariable("PWD");
    yield return Environment.CurrentDirectory;
    yield return AppContext.BaseDirectory;
}
