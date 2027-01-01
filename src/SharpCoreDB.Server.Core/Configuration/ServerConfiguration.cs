// <copyright file="ServerConfiguration.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using SharpCoreDB.Services;

namespace SharpCoreDB.Server.Core;

/// <summary>
/// Configuration options for SharpCoreDB network server.
/// Supports multi-database hosting and secure TLS-only endpoints.
/// </summary>
public sealed class ServerConfiguration
{
    /// <summary>Server name (displayed in monitoring).</summary>
    public required string ServerName { get; init; }

    /// <summary>Bind address (0.0.0.0 for all interfaces).</summary>
    public required string BindAddress { get; init; } = "0.0.0.0";

    /// <summary>gRPC HTTPS port (default: 5001).</summary>
    public required int GrpcPort { get; init; } = 5001;

    /// <summary>Enable gRPC protocol (HTTPS only).</summary>
    public bool EnableGrpc { get; init; } = true;

    /// <summary>Enable HTTP/3 (QUIC) for gRPC endpoint in addition to HTTP/2.</summary>
    public bool EnableGrpcHttp3 { get; init; } = true;

    /// <summary>
    /// Enable the PostgreSQL-compatible binary protocol listener. Disabled by default because it exposes
    /// an additional network endpoint; enable it only when PostgreSQL-wire clients need it.
    /// </summary>
    public bool EnableBinaryProtocol { get; init; }

    /// <summary>Binary protocol TCP port (PostgreSQL compatible default: 5433).</summary>
    public int BinaryProtocolPort { get; init; } = 5433;

    /// <summary>Enable HTTPS API endpoint for diagnostics and management.</summary>
    public bool EnableHttpsApi { get; init; } = true;

    /// <summary>HTTPS API port (default: 8443).</summary>
    public int HttpsApiPort { get; init; } = 8443;

    /// <summary>Enable WebSocket streaming endpoint on the HTTPS API port.</summary>
    public bool EnableWebSocket { get; init; } = true;

    /// <summary>WebSocket endpoint path (default: /ws).</summary>
    public string WebSocketPath { get; init; } = "/ws";

    /// <summary>Maximum WebSocket message size in bytes (default: 4 MB).</summary>
    public int WebSocketMaxMessageSize { get; init; } = 4 * 1024 * 1024;

    /// <summary>WebSocket keep-alive interval (seconds).</summary>
    public int WebSocketKeepAliveSeconds { get; init; } = 30;

    /// <summary>Maximum concurrent connections.</summary>
    public int MaxConnections { get; init; } = 10000;

    /// <summary>Connection timeout (seconds).</summary>
    public int ConnectionTimeoutSeconds { get; init; } = 300;

    /// <summary>Default database name for clients that do not specify one.</summary>
    public required string DefaultDatabase { get; init; }

    /// <summary>Configured databases hosted by this server.</summary>
    public required List<DatabaseInstanceConfiguration> Databases { get; init; } = [];

    /// <summary>System database settings (master/model/msdb/tempdb style).</summary>
    public SystemDatabasesConfiguration SystemDatabases { get; init; } = new();

    /// <summary>Security configuration.</summary>
    public required SecurityConfiguration Security { get; init; }

    /// <summary>Logging configuration.</summary>
    public LoggingConfiguration Logging { get; init; } = new();

    /// <summary>Performance tuning.</summary>
    public PerformanceConfiguration Performance { get; init; } = new();

    /// <summary>Connection pool configuration.</summary>
    public ConnectionPoolConfiguration ConnectionPool { get; init; } = new();

    /// <summary>Tenant quota policy configuration.</summary>
    public TenantQuotaConfiguration TenantQuotas { get; init; } = new();

    /// <summary>Scheduled-backup and retention configuration (issue #612).</summary>
    public BackupConfiguration Backups { get; init; } = new();

    /// <summary>Optional projection runtime configuration for server-hosted projection execution.</summary>
    public ProjectionRuntimeConfiguration Projections { get; init; } = new();

    /// <summary>Optional change notification service configuration (epic #1230). Off by default.</summary>
    public ChangeNotificationConfiguration Notifications { get; init; } = new();
}

/// <summary>Backpressure policy for a bounded change subscriber queue.</summary>
public enum ChangeBackpressurePolicy
{
    /// <summary>Drop the event, mark the subscriber resync-required and continue delivering future events.</summary>
    DropAndResync,

    /// <summary>Close the subscription when its queue overflows.</summary>
    Disconnect,

    /// <summary>Non-blocking fallback: never block a writer; behaves like DropAndResync when full.</summary>
    Block,
}

/// <summary>Configuration for the optional change notification service (<c>Notifications:*</c>).</summary>
public sealed class ChangeNotificationConfiguration
{
    /// <summary>Enable automatic change capture and subscriptions. Default false (feature is opt-in).</summary>
    public bool Enabled { get; init; }

    /// <summary>Maximum retained change events per database for resume replay. Default 1024.</summary>
    public int RetentionSize { get; init; } = 1024;

    /// <summary>Maximum queued events per subscriber before backpressure applies. Default 256.</summary>
    public int QueueCapacity { get; init; } = 256;

    /// <summary>Heartbeat interval in seconds for streaming subscriptions. Default 15.</summary>
    public int HeartbeatSeconds { get; init; } = 15;

    /// <summary>Policy applied when a subscriber queue is full. Default DropAndResync (never blocks writers).</summary>
    public ChangeBackpressurePolicy BackpressurePolicy { get; init; } = ChangeBackpressurePolicy.DropAndResync;

    /// <summary>Bridge committed table changes to PostgreSQL LISTEN/NOTIFY channels <c>scdb_changes_&lt;table&gt;</c>.</summary>
    public bool PgAutoNotify { get; init; } = true;

    /// <summary>Optional node identity for event ordering/de-duplication (used by cross-node fan-out).</summary>
    public string NodeId { get; init; } = Environment.MachineName;

    /// <summary>Optional cross-node fan-out configuration (epic #1244). Off by default.</summary>
    public CrossNodeFanOutConfiguration CrossNode { get; init; } = new();
}

/// <summary>One remote server node that pulls this node's committed change events over TLS gRPC.</summary>
public sealed class PeerNodeConfiguration
{
    /// <summary>Stable peer identity used in diagnostics.</summary>
    public required string Name { get; init; }

    /// <summary>TLS gRPC endpoint of the peer, for example <c>https://node-b:5001</c>. Plain HTTP is rejected.</summary>
    public required string Endpoint { get; init; }
}

/// <summary>
/// Configuration for optional cross-node notification fan-out (epic #1244). Every node pulls the local
/// committed events of its peers over an authenticated TLS gRPC stream and applies them to its own feed.
/// </summary>
public sealed class CrossNodeFanOutConfiguration
{
    /// <summary>Enable peer-to-peer change propagation. Default false.</summary>
    public bool Enabled { get; init; }

    /// <summary>Shared secret presented by peer nodes on the fan-out stream. Required when enabled.</summary>
    public string? PeerApiKey { get; init; }

    /// <summary>Configured peer nodes. The local node is ignored if listed.</summary>
    public List<PeerNodeConfiguration> Peers { get; init; } = [];

    /// <summary>Reconnect delay after a peer stream fails or ends. Default 2000 ms.</summary>
    public int ReconnectDelayMilliseconds { get; init; } = 2000;

    /// <summary>Maximum retained per-peer in-flight events from one remote change feed. Default 2048.</summary>
    public int PeerQueueCapacity { get; init; } = 2048;

    /// <summary>Validates the cross-node settings before the hosted service starts.</summary>
    public void Validate()
    {
        if (!Enabled)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(PeerApiKey) || PeerApiKey.Length < 16)
        {
            throw new InvalidOperationException("Notifications:CrossNode:PeerApiKey must be at least 16 characters when cross-node fan-out is enabled.");
        }

        if (ReconnectDelayMilliseconds <= 0)
        {
            throw new InvalidOperationException("Notifications:CrossNode:ReconnectDelayMilliseconds must be greater than zero.");
        }

        if (PeerQueueCapacity <= 0)
        {
            throw new InvalidOperationException("Notifications:CrossNode:PeerQueueCapacity must be greater than zero.");
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var peer in Peers)
        {
            if (string.IsNullOrWhiteSpace(peer.Name))
            {
                throw new InvalidOperationException("Every cross-node peer must have a name.");
            }

            if (!names.Add(peer.Name))
            {
                throw new InvalidOperationException($"Duplicate cross-node peer name '{peer.Name}'.");
            }

            if (!Uri.TryCreate(peer.Endpoint, UriKind.Absolute, out var uri) ||
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"Peer '{peer.Name}' must use an absolute HTTPS endpoint (TLS is required; plain HTTP is not allowed).");
            }
        }
    }
}

/// <summary>
/// Per-database hosted instance configuration.
/// </summary>
public sealed class DatabaseInstanceConfiguration
{
    /// <summary>Logical database name used by clients.</summary>
    public required string Name { get; init; }

    /// <summary>Physical database file path.</summary>
    public required string DatabasePath { get; init; }

    /// <summary>
    /// Storage mode: <see cref="StorageModeNames.Directory"/> (the default) or <see cref="StorageModeNames.SingleFile"/>.
    /// </summary>
    public string StorageMode { get; init; } = StorageModeNames.Directory;

    /// <summary>Enable encryption for this database.</summary>
    public bool EncryptionEnabled { get; init; }

    /// <summary>Encryption key file path for this database.</summary>
    public string? EncryptionKeyFile { get; init; }

    /// <summary>Resolved encryption master password for this database.</summary>
    public string? EncryptionMasterPassword { get; init; }

    /// <summary>Connection pool size for this database.</summary>
    public int ConnectionPoolSize { get; init; } = 1000;

    /// <summary>Marks this as a system database.</summary>
    public bool IsSystemDatabase { get; init; }

    /// <summary>Marks database as read-only.</summary>
    public bool IsReadOnly { get; init; }

    /// <summary>
    /// SQL dialect profile for sessions on this database (spec 010). Default: <see cref="SqlDialectKind.Native"/>.
    /// <see cref="SqlDialectKind.Sqlite"/> implies 64-bit INTEGER affinity; the declared
    /// <see cref="SqlDialectKind.Postgres"/> and <see cref="SqlDialectKind.TSql"/> profiles fail closed until
    /// their semantics are implemented.
    /// </summary>
    public SqlDialectKind Dialect { get; init; } = SqlDialectKind.Native;

    /// <summary>
    /// SQLite rowid compatibility mode for keyless tables created in this database (spec 010).
    /// Default: <see cref="SqliteRowIdMode.NativeUlid"/>.
    /// </summary>
    public SqliteRowIdMode SqliteRowIdMode { get; init; } = SqliteRowIdMode.NativeUlid;

    /// <summary>
    /// WAL durability for this database (issue #913). <see cref="DurabilityMode.FullSync"/> — the default, and what
    /// every hosted database has always run with — flushes the WAL to disk before a commit is acknowledged, so a
    /// killed server loses no acknowledged commit; <see cref="DurabilityMode.Async"/> lets a crash lose the most
    /// recent commits in exchange for speed. The kill -9 suite (<c>DurabilityKill9Tests</c>) pins both contracts.
    /// </summary>
    public DurabilityMode DurabilityMode { get; init; } = DurabilityMode.FullSync;

    /// <summary>
    /// How this database admits writer transactions (requirement R-CW, <c>docs/storage/MVCC_ENGINE_DESIGN.md</c>):
    /// <see cref="SharpCoreDB.ConcurrencyMode.SingleWriter"/> — the default, the single-writer engine with the
    /// database's transaction gate — or <see cref="SharpCoreDB.ConcurrencyMode.MultiWriter"/>, where the tables live on
    /// the MVCC store: a session's transaction is an <c>IMvccTransaction</c> held on the session, so two open write
    /// transactions on different rows no longer wait for each other, a reader reads at a pinned snapshot, and a
    /// conflict is refused per row (<c>MvccWriteConflictException</c>) instead of blocking. Directory layout only;
    /// a <see cref="StorageModeNames.SingleFile"/> database refuses it at open.
    /// </summary>
    public ConcurrencyMode ConcurrencyMode { get; init; } = ConcurrencyMode.SingleWriter;
}

/// <summary>
/// Configuration for optional system databases.
/// </summary>
public sealed class SystemDatabasesConfiguration
{
    /// <summary>Enable system databases.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Name of master system database.</summary>
    public string MasterDatabaseName { get; init; } = "master";

    /// <summary>Name of model system database.</summary>
    public string ModelDatabaseName { get; init; } = "model";

    /// <summary>Name of job/agent metadata system database.</summary>
    public string MsdbDatabaseName { get; init; } = "msdb";

    /// <summary>Name of temporary objects system database.</summary>
    public string TempDbDatabaseName { get; init; } = "tempdb";
}

/// <summary>
/// Security configuration for authentication and encryption.
/// </summary>
public sealed class SecurityConfiguration
{
    /// <summary>Enable TLS encryption.</summary>
    public bool TlsEnabled { get; init; } = true;

    /// <summary>Minimum TLS version.</summary>
    public string MinimumTlsVersion { get; init; } = "Tls13";

    /// <summary>TLS certificate file path.</summary>
    public required string TlsCertificatePath { get; init; }

    /// <summary>
    /// TLS private key file path.
    /// Required when certificate path points to PEM/CRT; optional for PFX certificates.
    /// </summary>
    public string? TlsPrivateKeyPath { get; init; }

    /// <summary>
    /// Optional TLS certificate password.
    /// Used when certificate path points to password-protected PFX certificates.
    /// </summary>
    public string? TlsCertificatePassword { get; init; }

    /// <summary>JWT secret key for token signing.</summary>
    public required string JwtSecretKey { get; init; }

    /// <summary>JWT token expiration (hours).</summary>
    public int JwtExpirationHours { get; init; } = 24;

    /// <summary>Enable API key authentication.</summary>
    public bool EnableApiKeys { get; init; } = true;

    /// <summary>Configured server users with roles. Loaded from appsettings.json.</summary>
    public List<UserConfiguration> Users { get; init; } = [];

    /// <summary>
    /// Allows the PostgreSQL wire listener to fall back to the legacy cleartext password challenge inside TLS for
    /// users that have no SCRAM-SHA-256 verifier (legacy SHA-256 hash or unknown account). Defaults to
    /// <see langword="false"/>: SCRAM-SHA-256 is the only authentication method offered unless this compatibility
    /// switch is explicitly enabled, and SCRAM-capable users continue to authenticate with SCRAM even when it is on.
    /// </summary>
    public bool AllowCleartextPasswordFallback { get; init; }

    /// <summary>Enable mutual TLS (client certificate authentication).</summary>
    public bool EnableMutualTls { get; init; }

    /// <summary>
    /// Path to the CA certificate (PEM or PFX) used to validate client certificates.
    /// When set, only clients presenting certificates signed by this CA are accepted.
    /// </summary>
    public string? ClientCaCertificatePath { get; init; }

    /// <summary>
    /// Maps client certificate thumbprints to server roles.
    /// Provides fine-grained, per-certificate access control.
    /// </summary>
    public List<CertificateRoleMapping> CertificateRoleMappings { get; init; } = [];

    /// <summary>Tenant encryption key provider configuration.</summary>
    public TenantEncryptionConfiguration TenantEncryption { get; init; } = new();

    /// <summary>Connection pool configuration.</summary>
    public ConnectionPoolConfiguration ConnectionPool { get; init; } = new();
}

/// <summary>
/// Tenant encryption key management configuration.
/// </summary>
public sealed class TenantEncryptionConfiguration
{
    /// <summary>Enables tenant-dedicated encryption key resolution.</summary>
    public bool Enabled { get; init; }

    /// <summary>When true, tenant databases must resolve to a dedicated key reference.</summary>
    public bool RequireDedicatedTenantKey { get; init; }

    /// <summary>Logical key provider name (used for diagnostics/KMS routing).</summary>
    public string DefaultProvider { get; init; } = "configuration";

    /// <summary>Fallback default key reference when tenant-specific mapping is missing.</summary>
    public string? DefaultKeyReference { get; init; }

    /// <summary>Tenant to default encryption key reference mapping.</summary>
    public Dictionary<string, string> DefaultKeyReferenceByTenant { get; init; } = [];

    /// <summary>Key reference to key material mapping (for local/dev usage).</summary>
    public Dictionary<string, string> KeyMaterialByReference { get; init; } = [];
}

/// <summary>
/// Maps a client certificate thumbprint to a <see cref="DatabaseRole"/>.
/// </summary>
public sealed class CertificateRoleMapping
{
    /// <summary>SHA-256 thumbprint of the client certificate (hex, case-insensitive).</summary>
    public required string Thumbprint { get; init; }

    /// <summary>Assigned role: admin, writer, or reader.</summary>
    public string Role { get; init; } = "reader";

    /// <summary>Optional display name for this certificate.</summary>
    public string? Description { get; init; }
}

/// <summary>
/// A configured server user with credentials and role assignment.
/// <see cref="PasswordHash"/> holds a versioned PBKDF2-SHA256 hash for REST/gRPC login paths (legacy unsalted
/// SHA-256 hex hashes remain accepted during migration). <see cref="ScramVerifier"/> holds the PostgreSQL-wire
/// SCRAM-SHA-256 verifier; when omitted, a PBKDF2-SHA256 <see cref="PasswordHash"/> is converted automatically.
/// </summary>
public sealed class UserConfiguration
{
    /// <summary>Login username (case-insensitive).</summary>
    public required string Username { get; init; }

    /// <summary>
    /// Versioned <c>pbkdf2-sha256$&lt;iterations&gt;$&lt;salt-base64&gt;$&lt;hash-base64&gt;</c> password hash, or a legacy
    /// unsalted SHA-256 hex hash during migration. Legacy hashes require
    /// <see cref="SecurityConfiguration.AllowCleartextPasswordFallback"/> for PostgreSQL-wire login.
    /// </summary>
    public required string PasswordHash { get; init; }

    /// <summary>
    /// Optional PostgreSQL SCRAM-SHA-256 verifier:
    /// <c>SCRAM-SHA-256$&lt;iterations&gt;:&lt;salt-base64&gt;$&lt;stored-key-base64&gt;:&lt;server-key-base64&gt;</c>.
    /// When set it takes precedence over the PBKDF2 hash for PostgreSQL-wire authentication.
    /// </summary>
    public string? ScramVerifier { get; init; }

    /// <summary>Assigned role: admin, writer, or reader.</summary>
    public string Role { get; init; } = "reader";

    /// <summary>Tenant ID to embed in JWT scope claims (default: "default").</summary>
    public string TenantId { get; init; } = "default";

    /// <summary>
    /// Allowed databases for JWT scope claims. An empty list means wildcard access; a configured list is
    /// authoritative.
    /// </summary>
    /// <remarks>
    /// The default used to be <c>["*"]</c>, which made a configured scope silently fail open: the configuration
    /// binder *adds* JSON array items to the list a property is initialized with, so
    /// <c>"AllowedDatabases": ["master"]</c> produced <c>["*", "master"]</c> and the wildcard won. A reader
    /// scoped to one database could then read every other database's schema and enumerate them
    /// (<c>UserAuthenticationService.BuildTenantScope</c> resolves the empty case to <c>["*"]</c>).
    /// </remarks>
    public List<string> AllowedDatabases { get; init; } = [];

    /// <summary>JWT scope claim version emitted for this user (default: "1").</summary>
    public string ScopeVersion { get; init; } = "1";
}

/// <summary>
/// Logging configuration.
/// </summary>
public sealed class LoggingConfiguration
{
    /// <summary>Log level (Trace, Debug, Information, Warning, Error, Critical).</summary>
    public string Level { get; init; } = "Information";

    /// <summary>Log file path.</summary>
    public string FilePath { get; init; } = "/var/log/sharpcoredb/server.log";

    /// <summary>Maximum log file size (MB).</summary>
    public int MaxFileSizeMb { get; init; } = 100;

    /// <summary>Maximum number of log files to retain.</summary>
    public int MaxFiles { get; init; } = 30;

    /// <summary>Enable structured logging.</summary>
    public bool StructuredLogging { get; init; } = true;
}

/// <summary>
/// Performance tuning configuration.
/// </summary>
public sealed class PerformanceConfiguration
{
    /// <summary>Query plan cache size (MB).</summary>
    public int QueryCacheSizeMb { get; init; } = 256;

    /// <summary>Connection pool idle timeout (seconds).</summary>
    public int ConnectionPoolMaxIdleTimeSeconds { get; init; } = 300;

    /// <summary>Maximum concurrent queries.</summary>
    public int MaxConcurrentQueries { get; init; } = 500;

    /// <summary>Memory limit (MB).</summary>
    public long MemoryLimitMb { get; init; } = 4096;

    /// <summary>CPU limit (cores).</summary>
    public int CpuLimitCores { get; init; } = 4;
}

/// <summary>
/// Configuration for connection pool settings.
/// </summary>
public sealed class ConnectionPoolConfiguration
{
    /// <summary>Minimum pool size per database.</summary>
    public int MinPoolSize { get; init; } = 2;

    /// <summary>Maximum pool size per database.</summary>
    public int MaxPoolSize { get; init; } = 1000;

    /// <summary>Idle timeout in seconds before eviction.</summary>
    public int IdleTimeoutSeconds { get; init; } = 300;

    /// <summary>Acquire timeout in seconds.</summary>
    public int AcquireTimeoutSeconds { get; init; } = 30;

    /// <summary>Enable health checks.</summary>
    public bool EnableHealthChecks { get; init; } = true;

    /// <summary>Health check interval in seconds.</summary>
    public int HealthCheckIntervalSeconds { get; init; } = 60;
}

/// <summary>
/// Tenant quota configuration with global defaults and plan-tier overrides.
/// </summary>
public sealed class TenantQuotaConfiguration
{
    /// <summary>Enable tenant quota enforcement.</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Default maximum active sessions per tenant.</summary>
    public int DefaultMaxActiveSessions { get; init; } = 100;

    /// <summary>Default maximum requests per second per tenant.</summary>
    public int DefaultMaxRequestsPerSecond { get; init; } = 500;

    /// <summary>Default maximum storage in MB per tenant database.</summary>
    public long DefaultMaxStorageMb { get; init; } = 4096;

    /// <summary>Default maximum batch size per tenant request.</summary>
    public int DefaultMaxBatchSize { get; init; } = 1000;

    /// <summary>Optional plan-tier quota overrides keyed by plan tier.</summary>
    public Dictionary<string, TenantPlanQuotaConfiguration> PlanDefaults { get; init; } = [];
}

/// <summary>
/// Quota values for a specific plan tier.
/// </summary>
public sealed class TenantPlanQuotaConfiguration
{
    /// <summary>Maximum active sessions per tenant.</summary>
    public int MaxActiveSessions { get; init; } = 100;

    /// <summary>Maximum requests per second.</summary>
    public int MaxRequestsPerSecond { get; init; } = 500;

    /// <summary>Maximum storage in MB.</summary>
    public long MaxStorageMb { get; init; } = 4096;

    /// <summary>Maximum batch size.</summary>
    public int MaxBatchSize { get; init; } = 1000;
}

/// <summary>
/// Optional projection runtime configuration for SharpCoreDB.Server.
/// All features remain disabled by default to preserve optional package behavior.
/// </summary>
public sealed class ProjectionRuntimeConfiguration
{
    /// <summary>Enable projection runtime wiring in server startup.</summary>
    public bool Enabled { get; init; }

    /// <summary>Enable hosted background projection worker execution.</summary>
    public bool EnableHostedWorker { get; init; }

    /// <summary>Enable persistent checkpoint storage in SharpCoreDB tables.</summary>
    public bool UsePersistentCheckpoints { get; init; }

    /// <summary>Enable OpenTelemetry-backed projection metrics adapter.</summary>
    public bool UseOpenTelemetryMetrics { get; init; }

    /// <summary>Database name used by projection runtime. Defaults to server default database when empty.</summary>
    public string? DatabaseName { get; init; }

    /// <summary>Checkpoint table name used when persistent checkpoints are enabled.</summary>
    public string CheckpointTableName { get; init; } = "scdb_projection_checkpoints";

    /// <summary>Logical projection runtime database scope id.</summary>
    public string RuntimeDatabaseId { get; init; } = "main";

    /// <summary>Logical projection runtime tenant scope id.</summary>
    public string RuntimeTenantId { get; init; } = "default";

    /// <summary>Initial global sequence when no checkpoint exists.</summary>
    public long FromGlobalSequence { get; init; } = 1;

    /// <summary>Projection batch size for hosted worker execution.</summary>
    public int BatchSize { get; init; } = 1000;

    /// <summary>Projection hosted worker poll interval in milliseconds.</summary>
    public int PollIntervalMilliseconds { get; init; } = 250;

    /// <summary>Run a projection cycle immediately on hosted worker start.</summary>
    public bool RunOnStart { get; init; } = true;

    /// <summary>Maximum hosted worker iterations. Null means continuous execution until cancellation.</summary>
    public int? MaxIterations { get; init; }
}


