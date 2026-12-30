# SharpCoreDB Server — Security Guide

**Version:** 2.3.22  
**Policy:** HTTPS/TLS required. No plain HTTP endpoints.

---

## Table of Contents

1. [Security Architecture](#security-architecture)
2. [TLS / HTTPS](#tls--https)
3. [JWT Authentication](#jwt-authentication)
4. [Mutual TLS (Certificate Authentication)](#mutual-tls-certificate-authentication)
5. [Role-Based Access Control (RBAC)](#role-based-access-control-rbac)
6. [Failed-login lockout](#failed-login-lockout)
7. [Rate Limiting](#rate-limiting)
8. [Log hygiene](#log-hygiene)
9. [Systemd Hardening (Linux)](#systemd-hardening-linux)
10. [Docker Hardening](#docker-hardening)
11. [Production Checklist](#production-checklist)

---

## Security Architecture

```
Client Request
       │
       ▼
┌──────────────────────────────────────┐
│  TLS Termination (Kestrel)           │  ← TLS 1.2+ enforced
│  Minimum: TLS 1.2 | Preferred: 1.3  │
│  Optional: Mutual TLS (mTLS)         │
└──────────────┬───────────────────────┘
               │
┌──────────────┴───────────────────────┐
│  Authentication Layer                │
│  ├─ JWT Bearer (primary)             │  ← HMAC-SHA256 signed tokens
│  └─ Client Certificate (fallback)    │  ← mTLS thumbprint mapping
└──────────────┬───────────────────────┘
               │
┌──────────────┴───────────────────────┐
│  RBAC Authorization                  │  ← Admin / Writer / Reader roles
│  gRPC: Method-level permissions      │
│  REST: [Authorize(Roles)] attributes │
└──────────────┬───────────────────────┘
               │
┌──────────────┴───────────────────────┐
│  Rate Limiting (per-IP)              │  ← Fixed-window, configurable
│  Default: 500 req / 10s per IP       │
└──────────────┬───────────────────────┘
               │
               ▼
         Database Engine
```

---

## TLS / HTTPS

### Policy

SharpCoreDB Server **requires** TLS. There are no plain HTTP endpoints. The server will refuse to start if TLS is not configured.

### Configuration

```json
{
  "Server": {
    "Security": {
      "TlsEnabled": true,
      "TlsCertificatePath": "./certs/server.pfx",
      "TlsPrivateKeyPath": null,
      "MinimumTlsVersion": "Tls12"
    }
  }
}
```

| Setting | Values | Default | Description |
|---------|--------|---------|-------------|
| `TlsEnabled` | `true` | `true` | Must be true (server fails on `false`) |
| `TlsCertificatePath` | File path | Required | PFX or PEM certificate |
| `TlsPrivateKeyPath` | File path | `null` | Separate key file (PEM only) |
| `MinimumTlsVersion` | `Tls12`, `Tls13` | `Tls12` | Minimum TLS protocol version |

### Supported TLS Versions

| Version | Support | Notes |
|---------|---------|-------|
| TLS 1.3 | ✅ Preferred | Best security, zero round-trip handshake |
| TLS 1.2 | ✅ Supported | Minimum allowed version |
| TLS 1.1 | ❌ Rejected | Deprecated, insecure |
| TLS 1.0 | ❌ Rejected | Deprecated, insecure |
| SSL 3.0 | ❌ Rejected | Deprecated, insecure |

### Certificate Types

```bash
# PFX bundle (certificate + private key in one file)
"TlsCertificatePath": "./certs/server.pfx"

# PEM separate files
"TlsCertificatePath": "./certs/server.crt"
"TlsPrivateKeyPath": "./certs/server.key"
```

### Certificate Rotation

Replace the certificate file and restart the server:

```bash
# Linux
sudo systemctl restart sharpcoredb

# Docker
docker compose restart sharpcoredb

# Windows
Restart-Service SharpCoreDB
```

---

## JWT Authentication

### How It Works

1. Client calls `Connect` (gRPC) with `UserName`/`Password` — this call is public, it *is* the login. A REST
   or external flow can mint a token from the same `JwtTokenService` instead.
2. Server returns a signed JWT token in `ConnectResponse.access_token` (the .NET client exposes it as
   `SharpCoreDBConnection.AccessToken` and attaches it automatically)
3. Client sends `Authorization: Bearer <token>` on all subsequent requests
4. Server validates signature, expiration, and claims

### Configuration

```json
{
  "Server": {
    "Security": {
      "JwtSecretKey": "your-secret-key-minimum-32-characters!!",
      "JwtExpirationHours": 24
    }
  }
}
```

| Setting | Default | Description |
|---------|---------|-------------|
| `JwtSecretKey` | Required | HMAC-SHA256 signing key (≥32 chars) |
| `JwtExpirationHours` | `24` | Token lifetime in hours |

### Token Structure

```json
{
  "header": {
    "alg": "HS256",
    "typ": "JWT"
  },
  "payload": {
    "nameid": "admin",
    "session_id": "abc123-...",
    "role": "admin,reader",
    "nbf": 1720000000,
    "exp": 1720086400,
    "iat": 1720000000
  }
}
```

### Public Endpoints (No Auth Required)

| Endpoint | Protocol | Description |
|----------|----------|-------------|
| `/health` | HTTP | ASP.NET Core health check |
| `/api/v1/health` | HTTP | Server health |
| `/api/v1/health/detailed` | HTTP | Detailed diagnostics |
| `HealthCheck` | gRPC | Server health |
| `Connect` | gRPC | Session creation (credential check + JWT) |

gRPC methods are matched by their normalized `Service/Method` name (`GrpcMethodName`), so the proto's package
qualifier — `sharpcoredb.v1` today — is irrelevant to the public list and to the RBAC map. Every method that is
not listed above requires a bearer token or an accepted client certificate.

### Security Recommendations

- **Rotate** `JwtSecretKey` periodically (at least every 90 days)
- **Use** 256-bit (32+ character) random keys
- **Never** commit secrets to version control
- **Use** environment variables for production secrets:

```bash
export Server__Security__JwtSecretKey="$(openssl rand -base64 32)"
```

---

## Mutual TLS (Certificate Authentication)

Mutual TLS (mTLS) allows clients to authenticate using X.509 client certificates instead of (or in addition to) JWT tokens. This is ideal for service-to-service communication where certificates are managed by infrastructure.

### How It Works

1. Server presents its TLS certificate (standard HTTPS)
2. Server requests a client certificate during TLS handshake
3. Client presents its certificate signed by a trusted CA
4. Server validates the certificate chain and maps the thumbprint to a role
5. Client is authenticated without needing a JWT token

### Configuration

```json
{
  "Server": {
    "Security": {
      "EnableMutualTls": true,
      "ClientCaCertificatePath": "./certs/client-ca.crt",
      "CertificateRoleMappings": [
        {
          "Thumbprint": "A1B2C3D4E5F6...",
          "Role": "admin",
          "Description": "CI/CD pipeline certificate"
        },
        {
          "Thumbprint": "F6E5D4C3B2A1...",
          "Role": "writer",
          "Description": "Application service certificate"
        }
      ]
    }
  }
}
```

| Setting | Default | Description |
|---------|---------|-------------|
| `EnableMutualTls` | `false` | Enable client certificate authentication |
| `ClientCaCertificatePath` | `null` | CA certificate to validate client certs |
| `CertificateRoleMappings` | `[]` | Thumbprint → role mappings |

### Authentication Priority

When both JWT and mTLS are available, the server uses this priority:

1. **JWT Bearer token** (if `Authorization: Bearer <token>` header is present)
2. **Client certificate** (if presented during TLS handshake)
3. **Reject** (if neither is available, except for public endpoints)

### Generate Client Certificates

```bash
# 1. Create a CA (one time)
openssl req -x509 -newkey rsa:4096 -keyout ca.key -out ca.crt \
    -days 3650 -nodes -subj "/CN=SharpCoreDB Client CA"

# 2. Create a client key and CSR
openssl req -newkey rsa:2048 -keyout client.key -out client.csr \
    -nodes -subj "/CN=my-service"

# 3. Sign with CA
openssl x509 -req -in client.csr -CA ca.crt -CAkey ca.key \
    -CAcreateserial -out client.crt -days 365

# 4. Get thumbprint for role mapping
openssl x509 -in client.crt -fingerprint -noout | tr -d ':'

# 5. Create PFX for .NET clients
openssl pkcs12 -export -out client.pfx -inkey client.key -in client.crt
```

### Using mTLS with gRPC Clients

```csharp
var handler = new HttpClientHandler();
handler.ClientCertificates.Add(new X509Certificate2("client.pfx", "password"));

var channel = GrpcChannel.ForAddress("https://server:5001", new GrpcChannelOptions
{
    HttpHandler = handler,
});
```

---

## Role-Based Access Control (RBAC)

SharpCoreDB enforces three roles with hierarchical permissions:

| Role | Permissions |
|------|-------------|
| **Reader** | `Read`, `SchemaRead`, `VectorSearch`, `ViewMetrics` |
| **Writer** | All Reader + `Write`, `Transaction`, `Batch` |
| **Admin** | All Writer + `SchemaModify`, `CreateDatabase`, `ManageUsers` |

### gRPC Method Permissions

| Method | Required Permission |
|--------|--------------------|
| `Connect`, `HealthCheck` | Public (no auth) |
| `ExecuteQuery`, `Ping` | `Read` |
| `ExecuteNonQuery` | `Write` |
| `BeginTransaction`, `CommitTransaction`, `RollbackTransaction` | `Transaction` |
| `VectorSearch` | `VectorSearch` |

### REST Endpoint Permissions

| Endpoint | Required Role |
|----------|---------------|
| `GET /api/v1/health` | Public |
| `GET /api/v1/health/detailed` | Public (no exception text; see below) |
| `POST /api/v1/auth/login` | Public (per-principal lockout applies) |
| `POST /api/v1/query` | Reader+ |
| `POST /api/v1/execute` | Writer+ |
| `POST /api/v1/batch` | Writer+ |
| `GET /api/v1/schema` | Reader+ **and** a grant on the requested database |
| `GET /api/v1/databases` | Reader+ (filtered to the caller's accessible databases) |
| `GET /api/v1/metrics` | Reader+ |
| `GET /api/v1/management/activity`, `/tenant-access/audit`, `/tenant-security/audit` | Admin |
| `POST /api/v1/backup/start`, `GET /backup/list`, `POST /backup/restore` | Admin |

`GET /api/v1/schema` and `GET /api/v1/databases` are metadata about a database, so they are authorized exactly
as a read of that database (tenant policy **and** per-database grant). Before 2026-12-09 both answered any
authenticated principal: a reader scoped to one database could enumerate the others and read their schema and DDL.

`GET /api/v1/health/detailed` is public for monitoring and therefore never carries internal error text: a failed
startup reports `errorCode: STARTUP_FAILED` (`STARTUP_IN_PROGRESS` while starting) and a database that cannot be
opened appears as `Database 'x' could not be opened`, with the exception written to the server log only.

---

## Row-level security (tenant isolation) through SQL

The server enforces row-level tenant isolation at the endpoint with a **discriminator-column policy**: one
`RowLevelPolicy` per table names the column that holds each row's tenant and whether the policy is enforced
(`RowLevelPolicyEngine`, `RowLevelPolicyRepository`, issue #916). The policy lives in the master database's catalog
(`row_level_policies`), so it survives a restart, and it can be managed from a migration script through the
PostgreSQL endpoint:

```sql
CREATE POLICY tenant_isolation ON orders USING (tenant_id = current_tenant());
DROP POLICY [IF EXISTS] tenant_isolation ON orders;
ALTER TABLE orders ENABLE ROW LEVEL SECURITY;
ALTER TABLE orders DISABLE ROW LEVEL SECURITY;
```

### The supported predicate shape

`USING (<column> = current_tenant())` — or the setting form `USING (<column> = current_setting('app.tenant'))` — with
an optional `WITH CHECK` of the same shape (it must name the same column). `<column>` is the table's discriminator
column. A statement that is one of the three above but carries another predicate or another clause is **refused** with
SQLSTATE `0A000` and a message that names the supported shape; it is never accepted silently. The other refusals:

| Case | SQLSTATE |
|---|---|
| `CREATE POLICY` for a table that does not exist | `42P01` |
| `CREATE POLICY` naming a column the table does not have | `42703` |
| A second `CREATE POLICY` with the same name, or another policy for a table that already has one (one policy per table) | `42710` |
| `DROP POLICY` of a policy (or name) that is not there | `42704` (`IF EXISTS` answers `DROP POLICY` instead) |
| `ALTER TABLE … ENABLE ROW LEVEL SECURITY` on a table with no policy | `0A000` — run `CREATE POLICY` first (`DISABLE` is a no-op) |

### The session tenant

A policy compares each row's discriminator with the session's tenant. For a PostgreSQL connection that is
`SET app.tenant = '<tenant>'` when the connection set it (per transaction with `SET LOCAL app.tenant = …`, which a
pooled connection can use), and otherwise the tenant the session's JWT carries (`default` when there is none).

### What is enforced

- **Reads**: the rows of a table with an enforced policy are filtered to the session tenant's discriminator value
  (`SELECT` over the pg-wire endpoint; gRPC/REST use the same engine). The filter compares each row's discriminator
  column, so the column has to be in the result: `SELECT *` (or a projection that includes it) is filtered per
  tenant, while a result without it has nothing to compare and is filtered out entirely — fail-closed.
- **Writes**: an `INSERT`/`UPDATE`/`DELETE` against a policy-protected table must carry the session tenant's
  discriminator value in the statement; a write that does not is refused with `42501`.
- `ALTER TABLE … DISABLE ROW LEVEL SECURITY` switches the policy off (`Mode = Disabled`), `ENABLE` switches it back
  on; both are persisted.

### Boundary with PostgreSQL

This is the bridge onto the discriminator-column model (option A of issue #916): predicates are not arbitrary
expressions evaluated per row — that is the v2.5 column/row-level security work inside the SQL execution engine.
`CREATE POLICY` accepts only the shape above, and everything else is refused with a clear error rather than
approximated. DDL does not track dependencies: dropping a table leaves its policy row in the catalog (run
`DROP POLICY` first), and a later table of the same name inherits the policy.

## Failed-login lockout

Request rate limiting is per client IP, which does not stop a slow or distributed password guess against one
account. `FailedLoginThrottle` counts failures per principal name:

| Setting | Value |
|---|---|
| Failures before lockout | 5 |
| Counting window | 5 minutes |
| Lockout | 60 seconds |
| Tracked principals | 10 000 (an active lockout is never evicted) |

A locked principal is refused before any hashing: `POST /api/v1/auth/login` answers `429` with
`Retry-After: <seconds>` and `code: LOGIN_THROTTLED`, a correct password is refused while the lockout lasts, a
successful sign-in clears the counter, and the audit trail records a `LoginFailed` event with code
`LOGIN_THROTTLED`. Password hashes are compared in constant time
(`CryptographicOperations.FixedTimeEquals`), with hex case folded first.

---

## Rate Limiting

### Configuration

Rate limiting is enforced per client IP address using a fixed-window algorithm.

```json
{
  "Server": {
    "Performance": {
      "MaxConcurrentQueries": 500
    }
  }
}
```

| Setting | Default | Description |
|---------|---------|-------------|
| `MaxConcurrentQueries` | `500` | Max requests per IP per 10-second window |
| Queue limit | `100` | Queued requests before 429 response |

### Rate Limit Response

When exceeded, clients receive:
- **HTTP:** `429 Too Many Requests`
- **gRPC:** `RESOURCE_EXHAUSTED` status code

---

## Log hygiene

A log line is a security boundary: whatever a client can name ends up in a log an operator trusts.

- **Every request-derived value is reduced to one printable line** by `LogText.OneLine` before it reaches
  `ILogger` — tenant keys, database names, principals (login names), grant and operation ids, database paths.
  CR and LF are stripped; a value such as
  `admin\n[12:00:00 INF] Grant changed for tenant admin` therefore cannot forge a second entry
  (CWE-117, the `cs/log-forging` CodeQL class).
- **The audit trail is not flattened.** `TenantSecurityAuditStore` and the tenant catalog keep the exact submitted
  value; only the log line is reduced, so an investigation still sees what was actually sent.
- **One resolver, not one per file.** The strip lives in `SharpCoreDB.Server.Core/LogText.cs`.
  `LogForgingTests.ServerSource_ReducesLogValuesThroughOneResolver` fails the build if a second copy appears.
- **Statements are never copied into a log.** A failed statement is logged as a class (`READ`/`WRITE`/`DDL`) plus a
  length, never as text, so a literal in a failed `INSERT` cannot leak through the log.

See also: [Failed-login lockout](#failed-login-lockout) (the principal stays in the audit event, not in the log line).

---

## Systemd Hardening (Linux)

The provided `sharpcoredb.service` unit includes defense-in-depth:

```ini
# Filesystem isolation
ProtectSystem=strict          # Root filesystem read-only
ProtectHome=true              # No access to /home
PrivateTmp=true               # Isolated /tmp
ReadWritePaths=/opt/sharpcoredb/data /opt/sharpcoredb/logs

# Process isolation
NoNewPrivileges=true          # Cannot gain additional privileges
RestrictSUIDSGID=true         # No setuid/setgid binaries
ProtectKernelTunables=true    # No /proc or /sys writes
ProtectControlGroups=true     # No cgroup modifications

# Resource limits
LimitNOFILE=65536             # Max open file descriptors
LimitNPROC=4096               # Max processes
MemoryMax=4G                  # Memory ceiling
```

### Additional Hardening

Add to the `[Service]` section:

```ini
# Network namespace (if only localhost access is needed)
PrivateNetwork=true

# Restrict system calls
SystemCallFilter=@system-service
SystemCallArchitectures=native

# No kernel module loading
ProtectKernelModules=true
```

---

## Docker Hardening

### Built-in Security

The Dockerfile includes:
- **Non-root user** (`sharpcoredb:1000`)
- **Read-only certificate mount** (`./certs:/app/certs:ro`)
- **Health check** (auto-restart on failure)
- **Resource limits** via `docker-compose.yml`

### Additional Docker Hardening

```yaml
services:
  sharpcoredb:
    # Read-only root filesystem
    read_only: true
    tmpfs:
      - /tmp:size=100M

    # Drop all capabilities
    cap_drop:
      - ALL

    # No privilege escalation
    security_opt:
      - no-new-privileges:true

    # Network isolation
    networks:
      - sharpcoredb-internal
```

---

## Production Checklist

### Before Deployment

- [ ] **TLS certificate** from a trusted CA (not self-signed)
- [ ] **JWT secret** is 32+ random characters (not hardcoded)
- [ ] **Secret management** via environment variables or vault (not in config files)
- [ ] **Firewall** only allows ports 5001 (gRPC) and 8443 (HTTPS)
- [ ] **Non-root** user runs the server process
- [ ] **Log rotation** configured (Serilog: 30 files, 100MB each)
- [ ] **Rate limiting** tuned for expected load
- [ ] **mTLS** enabled for service-to-service communication (if applicable)
- [ ] **Certificate role mappings** reviewed and least-privilege

### Monitoring

- [ ] **Health check** `/api/v1/health` monitored by load balancer
- [ ] **Detailed health** `/api/v1/health/detailed` for GC/memory alerts
- [ ] **Metrics** `/api/v1/metrics` scraped by monitoring system
- [ ] **Logs** forwarded to centralized logging (ELK/Grafana/Datadog)
- [ ] **Alerts** on: unhealthy status, high memory, connection pool exhaustion

### Periodic

- [ ] Rotate JWT signing key (every 90 days)
- [ ] Renew TLS certificate (before expiration)
- [ ] Renew client certificates and update role mappings
- [ ] Review access logs for anomalies
- [ ] Update .NET runtime and NuGet packages
- [ ] Run integration tests before each deployment

---

**See Also:** [Installation Guide](INSTALLATION.md) · [Quick Start](QUICKSTART.md) · [Configuration](CONFIGURATION_SCHEMA.md)
