# Security Review Summary

**Date:** 2026-12-29

**Repository:** MPCoreDeveloper/SharpCoreDB

**Advisory:** [GHSA-7fhm-ff59-2gx2](https://github.com/MPCoreDeveloper/SharpCoreDB/security/advisories/GHSA-7fhm-ff59-2gx2)

**Review status:** Finding confirmed; remediation implemented in this branch. The advisory's proposed private patch was not available for source review.

## Finding

| # | Severity | File | Lines | Vulnerability | Confidence |
|---|----------|------|-------|---------------|------------|
| 1 | 🟠 HIGH | `src/SharpCoreDB.Server.Core/BinaryProtocolHandler.cs` | 346-680 | PostgreSQL-wire startup accepted a configured username without validating a password, and the listener answered TLS negotiation with `N` before continuing in plaintext. | 8/10 |

The reviewed upstream path checked that the database and configured username existed, then sent `AuthenticationOk` without a password challenge. A PostgreSQL `SSLRequest` received `N`, after which startup continued without TLS. The session was assigned the `Reader` role; this review did not establish that every write path was denied.

## Remediation Implemented

- The handler now answers `SSLRequest` with `S`, upgrades the connection to TLS with the configured server certificate and minimum TLS version, and refuses a plaintext startup with `FATAL 08P01` before touching credentials or database state.
- Authentication challenges for a password only inside TLS and validates it through `UserAuthenticationService`, preserving configured PBKDF2/legacy-hash verification, per-principal lockout, and Binary security audit events.
- Unknown users and wrong passwords return the same `FATAL 28P01` response; database existence is checked only after authentication. Successful sessions use the configured user's role.
- `EnableBinaryProtocol` now defaults to `false` and is documented as an opt-in endpoint in the server configuration, Docker, and installation documentation.
- Focused coverage in `BinaryProtocolHandshakeTests` pins TLS acceptance, password challenge without a password, wrong-password and unknown-user refusal, plaintext startup refusal without session creation, and the successful handshake. Existing Binary, PgWire, and Npgsql integration tests run over TLS with password authentication.

## Private Patch and Version Status

The temporary private repository was visible through repository metadata, but the security-review environment could not retrieve its source through GitHub (HTTP 404). The available branch metadata did not expose a security patch. The advisory's proposed patch, its tests, and its compatibility changes remain unreviewed.

The advisory states that versions `<= 2.3.12` are affected and lists no patched version, while also reporting that the issue remained on `master`. The repository package metadata identifies version `2.3.21`. Reconcile the affected-version range with the reported `master` reproduction before treating later versions as unaffected.

The supplied advisory comment says its proposed patch also addresses GHSA-fp84-x53p-3jgg, but that advisory could not be verified here. The same comment says GHSA-963j-95pp-r2q9 is not covered; its status was not independently assessed.

## Recommended Containment

- Leave `Server:EnableBinaryProtocol` disabled where PostgreSQL-wire access is not required.
- Otherwise, configure TLS with a valid server certificate, require passwords for configured users, and bind the listener to a trusted network or restrict port `5433` with firewall rules until this fix is validated and released.
- Check deployed configurations and available access logs for externally reachable instances and unexpected sessions.

## Limitations

The reporter's original reproduction was not rerun byte-for-byte; the new handshake tests exercise the same protocol path. No private patch source was inspected, and no tests for that private patch were run.