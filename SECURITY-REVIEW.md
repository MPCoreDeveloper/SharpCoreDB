# Security Review Summary

**Date:** 2026-12-29

**Repository:** MPCoreDeveloper/SharpCoreDB

**Advisory:** [GHSA-7fhm-ff59-2gx2](https://github.com/MPCoreDeveloper/SharpCoreDB/security/advisories/GHSA-7fhm-ff59-2gx2)
**Review status:** Partial. The upstream issue was confirmed from the reviewed code; the proposed private patch was not available for source review.

## Finding

| # | Severity | File | Lines | Vulnerability | Confidence |
|---|----------|------|-------|---------------|------------|
| 1 | 🟠 HIGH | `BinaryProtocolHandler.AuthenticateAndCreateSessionAsync` (exact source path not captured) | Not captured | PostgreSQL-wire startup accepts a configured username without validating a password, and the listener refuses TLS negotiation before continuing in plaintext. The default listener binds to `0.0.0.0:5433`, so exposure depends on network reachability and firewall rules. | 8/10 |

The reviewed upstream path checks that the database and configured username exist, then sends `AuthenticationOk` without a password challenge. A PostgreSQL `SSLRequest` receives `N`, after which startup continues without TLS. The session is assigned the `Reader` role; this review did not establish that every write path is denied.

## Patch and Version Status

The temporary private repository was visible through repository metadata, but the security-review environment could not retrieve its source through GitHub (HTTP 404). The available branch metadata did not expose a security patch. Therefore the proposed patch, its tests, and its compatibility changes remain unreviewed; no claim that the vulnerability is fixed is supported.

The advisory states that versions `<= 2.3.12` are affected and lists no patched version, while also reporting that the issue remained on `master`. The repository package metadata identifies version `2.3.21`. Reconcile the affected-version range with the reported `master` reproduction before treating later versions as unaffected.

The supplied advisory comment says its proposed patch also addresses GHSA-fp84-x53p-3jgg, but that advisory could not be verified here. The same comment says GHSA-963j-95pp-r2q9 is not covered; its status was not independently assessed.

## Recommended Containment

- Disable `Server:EnableBinaryProtocol` where PostgreSQL-wire access is not required.
- Otherwise, bind the listener to loopback or block port `5433` at the firewall until an authenticated TLS fix is validated and released.
- Check deployed configurations and available access logs for externally reachable instances and unexpected sessions.

## Limitations

The reporter's reproduction was not rerun in this review. No private patch source was inspected, and no tests for that patch were run. The finding describes the reviewed upstream behavior, not a verified review of the private patch.
