#!/usr/bin/env python3
"""
SharpCoreDB Compatibility Smoke Tests
======================================
Validates protocol handshake, simple query, and metadata discovery patterns
against a running SharpCoreDB Server instance.

Usage:
    python smoke_tests.py [--host HOST] [--https-port PORT] [--pg-port PORT]
                          [--username USER] [--password PASS] [--database DB]
                          [--no-verify-tls]

Default target: https://127.0.0.1:8443  |  pg://127.0.0.1:5433
"""
from __future__ import annotations

import argparse
import base64
import hashlib
import hmac
import json
import os
import socket
import ssl
import struct
import sys
import time
from dataclasses import dataclass, field
from datetime import datetime, UTC
from typing import Any

try:
    import requests
    import urllib3
    urllib3.disable_warnings(urllib3.exceptions.InsecureRequestWarning)
    HAS_REQUESTS = True
except ImportError:
    HAS_REQUESTS = False

RESET = "\033[0m"
GREEN = "\033[32m"
RED   = "\033[31m"
CYAN  = "\033[36m"
BOLD  = "\033[1m"


@dataclass
class TestResult:
    name: str
    passed: bool
    detail: str = ""
    elapsed_ms: float = 0.0


@dataclass
class SmokeReport:
    host: str
    https_port: int
    pg_port: int
    started_at: str = field(default_factory=lambda: datetime.now(UTC).isoformat())
    results: list[TestResult] = field(default_factory=list)

    @property
    def passed(self) -> int:
        return sum(1 for r in self.results if r.passed)

    @property
    def failed(self) -> int:
        return sum(1 for r in self.results if not r.passed)

    @property
    def all_passed(self) -> bool:
        return self.failed == 0

    def add(self, result: TestResult) -> None:
        icon = f"{GREEN}✓{RESET}" if result.passed else f"{RED}✗{RESET}"
        ms = f"  {result.elapsed_ms:.0f}ms" if result.elapsed_ms else ""
        print(f"  {icon}  {result.name}{ms}")
        if not result.passed:
            print(f"       → {result.detail}")
        self.results.append(result)

    def to_json(self) -> dict[str, Any]:
        return {
            "host": self.host,
            "https_port": self.https_port,
            "pg_port": self.pg_port,
            "started_at": self.started_at,
            "passed": self.passed,
            "failed": self.failed,
            "results": [
                {
                    "name": r.name,
                    "passed": r.passed,
                    "detail": r.detail,
                    "elapsed_ms": r.elapsed_ms,
                }
                for r in self.results
            ],
        }


# ---------------------------------------------------------------------------
# HTTP REST tests
# ---------------------------------------------------------------------------

def _make_session(verify: bool | str) -> "requests.Session":
    s = requests.Session()
    s.verify = verify
    return s


def test_http_health(session: "requests.Session", base_url: str, report: SmokeReport) -> None:
    """GET /api/v1/health → 200 with status=healthy."""
    t0 = time.perf_counter()
    try:
        r = session.get(f"{base_url}/api/v1/health", timeout=10)
        elapsed = (time.perf_counter() - t0) * 1000
        if r.status_code == 200:
            body = r.json()
            status = body.get("status", "")
            ok = status.lower() in ("healthy", "ok", "running")
            report.add(TestResult(
                "HTTP health check",
                ok,
                f"status={status!r}" if not ok else f"status={status!r}",
                elapsed,
            ))
        else:
            report.add(TestResult("HTTP health check", False, f"HTTP {r.status_code}", elapsed))
    except Exception as e:
        report.add(TestResult("HTTP health check", False, str(e)))


def test_http_auth(
    session: "requests.Session",
    base_url: str,
    username: str,
    password: str,
    report: SmokeReport,
) -> str | None:
    """POST /api/v1/auth/login → JWT token."""
    t0 = time.perf_counter()
    try:
        r = session.post(
            f"{base_url}/api/v1/auth/login",
            json={"username": username, "password": password},
            timeout=10,
        )
        elapsed = (time.perf_counter() - t0) * 1000
        if r.status_code == 200:
            body = r.json()
            token = body.get("token") or body.get("accessToken") or body.get("access_token")
            ok = bool(token)
            report.add(TestResult("JWT authentication", ok, "token obtained" if ok else f"no token in response: {body}", elapsed))
            return token
        else:
            body = r.text[:200]
            report.add(TestResult("JWT authentication", False, f"HTTP {r.status_code}: {body}", elapsed))
            return None
    except Exception as e:
        report.add(TestResult("JWT authentication", False, str(e)))
        return None


def test_http_simple_query(
    session: "requests.Session",
    base_url: str,
    token: str,
    database: str,
    report: SmokeReport,
) -> None:
    """POST /api/v1/query with SELECT 1 → row returned."""
    t0 = time.perf_counter()
    headers = {"Authorization": f"Bearer {token}"}
    try:
        r = session.post(
            f"{base_url}/api/v1/query",
            headers=headers,
            json={"sql": "SELECT 1 AS result", "database": database},
            timeout=10,
        )
        elapsed = (time.perf_counter() - t0) * 1000
        if r.status_code == 200:
            body = r.json()
            rows = body.get("rows") or body.get("data") or []
            ok = len(rows) >= 1
            report.add(TestResult("HTTP simple query (SELECT 1)", ok, f"{len(rows)} row(s)" if ok else f"empty result: {body}", elapsed))
        else:
            report.add(TestResult("HTTP simple query (SELECT 1)", False, f"HTTP {r.status_code}: {r.text[:200]}", elapsed))
    except Exception as e:
        report.add(TestResult("HTTP simple query (SELECT 1)", False, str(e)))


def test_http_metadata_discovery(
    session: "requests.Session",
    base_url: str,
    token: str,
    database: str,
    report: SmokeReport,
) -> None:
    """Query information_schema.tables → metadata accessible."""
    t0 = time.perf_counter()
    headers = {"Authorization": f"Bearer {token}"}
    sql = "SELECT table_schema, table_name FROM information_schema.tables LIMIT 5"
    try:
        r = session.post(
            f"{base_url}/api/v1/query",
            headers=headers,
            json={"sql": sql, "database": database},
            timeout=10,
        )
        elapsed = (time.perf_counter() - t0) * 1000
        if r.status_code == 200:
            body = r.json()
            rows = body.get("rows") or body.get("data") or []
            columns = [c.get("name") for c in (body.get("columns") or []) if isinstance(c, dict)]
            if len(rows) >= 1 and "table_schema" in columns and "table_name" in columns:
                report.add(TestResult("Metadata discovery (information_schema)", True, f"{len(rows)} row(s), columns {columns}", elapsed))
            else:
                # A 200 without the requested metadata columns means the schema layer answered
                # something else — that is a failure, not a pass with a note.
                report.add(TestResult("Metadata discovery (information_schema)", False, f"HTTP 200 without metadata rows/columns: {body}", elapsed))
        else:
            report.add(TestResult("Metadata discovery (information_schema)", False, f"HTTP {r.status_code}: {r.text[:200]}", elapsed))
    except Exception as e:
        report.add(TestResult("Metadata discovery (information_schema)", False, str(e)))


def test_http_backup_roundtrip(
    session: "requests.Session",
    base_url: str,
    token: str,
    database: str,
    report: SmokeReport,
) -> None:
    """Full → incremental → list → restore over REST (issues #572, #612).

    Pins the HTTP path a studio actually calls: the backup endpoints once returned 500 because
    `[ValidateAntiForgeryToken]` asked this API-only pipeline for an MVC filter type it never
    registers, and nothing in the unit suites could see it.
    """
    t0 = time.perf_counter()
    headers = {"Authorization": f"Bearer {token}"}
    name = "HTTP backup round-trip (full → incremental → restore)"
    try:
        full = session.post(f"{base_url}/api/v1/backup/start", headers=headers, params={"database": database}, timeout=30)
        if full.status_code != 200:
            report.add(TestResult(name, False, f"full backup HTTP {full.status_code}: {full.text[:200]}", (time.perf_counter() - t0) * 1000))
            return
        full_body = full.json()

        incremental = session.post(
            f"{base_url}/api/v1/backup/start",
            headers=headers,
            params={"database": database, "kind": "incremental"},
            timeout=30,
        )
        if incremental.status_code != 200:
            report.add(TestResult(name, False, f"incremental HTTP {incremental.status_code}: {incremental.text[:200]}", (time.perf_counter() - t0) * 1000))
            return
        incremental_body = incremental.json()
        if incremental_body.get("kind") != "incremental" or incremental_body.get("baseId") != full_body.get("id"):
            report.add(TestResult(name, False, f"incremental did not chain onto the full: {incremental_body}", (time.perf_counter() - t0) * 1000))
            return

        listed = session.get(f"{base_url}/api/v1/backup/list", headers=headers, params={"database": database}, timeout=30)
        ids = {entry.get("id") for entry in listed.json()} if listed.status_code == 200 else set()
        if full_body.get("id") not in ids or incremental_body.get("id") not in ids:
            report.add(TestResult(name, False, f"list HTTP {listed.status_code} without both backups: {listed.text[:200]}", (time.perf_counter() - t0) * 1000))
            return

        # Audit #10: the catalog's integrity check (SHA-256 + temporary test restore) over REST.
        verified = session.get(
            f"{base_url}/api/v1/backup/verify",
            headers=headers,
            params={"database": database, "backupId": incremental_body.get("id")},
            timeout=60,
        )
        verified_body = verified.json() if verified.status_code == 200 else {}
        if (
            verified.status_code != 200
            or not verified_body.get("checksumVerified")
            or not verified_body.get("testRestoreValidated")
            or not full_body.get("contentSha256")
        ):
            report.add(TestResult(name, False, f"verify HTTP {verified.status_code}: {verified.text[:200]}", (time.perf_counter() - t0) * 1000))
            return

        restored = session.post(
            f"{base_url}/api/v1/backup/restore",
            headers=headers,
            params={"database": database, "backupId": incremental_body.get("id")},
            timeout=60,
        )
        if restored.status_code != 200 or not restored.json().get("validated"):
            report.add(TestResult(name, False, f"restore HTTP {restored.status_code}: {restored.text[:200]}", (time.perf_counter() - t0) * 1000))
            return

        elapsed = (time.perf_counter() - t0) * 1000
        report.add(TestResult(name, True, f"full {full_body.get('id')} → incremental {incremental_body.get('id')}, validated restore", elapsed))
    except Exception as e:
        report.add(TestResult(name, False, str(e)))


# ---------------------------------------------------------------------------
# Binary protocol tests (raw TCP + TLS)
# ---------------------------------------------------------------------------

def _make_ssl_context() -> ssl.SSLContext:
    ctx = ssl.create_default_context()
    ctx.minimum_version = ssl.TLSVersion.TLSv1_2
    ctx.check_hostname = False
    ctx.verify_mode = ssl.CERT_NONE
    return ctx


def _read_exact(sock, length: int) -> bytes:
    """Read exactly ``length`` bytes from a SSL/TCP stream, which may return partial chunks."""
    data = bytearray()
    while len(data) < length:
        chunk = sock.recv(length - len(data))
        if not chunk:
            raise RuntimeError("connection closed while reading a PostgreSQL message")
        data.extend(chunk)
    return bytes(data)


def _read_backend_message(sock) -> bytes:
    """Read one complete PostgreSQL backend message (type + length + payload)."""
    header = _read_exact(sock, 5)
    message_length = struct.unpack(">I", header[1:5])[0]
    if message_length < 4:
        raise RuntimeError(f"invalid PostgreSQL message length: {message_length}")
    return header + _read_exact(sock, message_length - 4)


def _send_frontend_packet(sock, packet_type: bytes, payload: bytes) -> None:
    """Send one PostgreSQL frontend message."""
    sock.sendall(packet_type + struct.pack(">I", len(payload) + 4) + payload)


def _send_startup_message(sock, user: str, database: str) -> bytes:
    """Build and send a PostgreSQL startup message, return one complete server response message."""
    params = f"user\x00{user}\x00database\x00{database}\x00application_name\x00SharpCoreDB.Smoke\x00\x00"
    encoded = params.encode("utf-8")
    length = 4 + 4 + len(encoded)
    msg = struct.pack(">II", length, 196608) + encoded
    sock.sendall(msg)
    return _read_backend_message(sock)


def _scram_attributes(message: str) -> dict[str, str]:
    attributes: dict[str, str] = {}
    for part in message.split(","):
        if len(part) < 2 or part[1] != "=":
            raise RuntimeError(f"malformed SCRAM attribute: {part!r}")
        attributes[part[0]] = part[2:]
    return attributes


def _escape_scram_username(username: str) -> str:
    return username.replace("=", "=3D").replace(",", "=2C")


def _complete_scram_authentication(sock, first_response: bytes, user: str, password: str) -> None:
    """Complete the SCRAM-SHA-256 exchange and verify the server signature."""
    if first_response[:1] != b"R" or len(first_response) < 9:
        raise RuntimeError(f"expected AuthenticationSASL, got {first_response[:1]!r}")
    if struct.unpack(">I", first_response[5:9])[0] != 10:
        raise RuntimeError("server did not offer SCRAM-SHA-256 (AuthenticationSASL expected)")
    mechanisms = [m for m in first_response[9:].split(b"\x00") if m]
    if b"SCRAM-SHA-256" not in mechanisms:
        raise RuntimeError(f"SCRAM-SHA-256 not offered: {mechanisms!r}")

    client_nonce = base64.b64encode(os.urandom(18)).decode("ascii")
    client_first_bare = f"n={_escape_scram_username(user)},r={client_nonce}"
    gs2_header = "n,,"
    initial_response = (gs2_header + client_first_bare).encode("utf-8")
    _send_frontend_packet(
        sock,
        b"p",
        b"SCRAM-SHA-256\x00" + struct.pack(">I", len(initial_response)) + initial_response,
    )

    server_first_response = _read_backend_message(sock)
    if server_first_response[:1] != b"R" or struct.unpack(">I", server_first_response[5:9])[0] != 11:
        raise RuntimeError("expected AuthenticationSASLContinue")
    server_first = server_first_response[9:].decode("utf-8")
    server_attrs = _scram_attributes(server_first)
    server_nonce = server_attrs["r"]
    if not server_nonce.startswith(client_nonce):
        raise RuntimeError("server SCRAM nonce does not extend the client nonce")
    salt = base64.b64decode(server_attrs["s"])
    iterations = int(server_attrs["i"])

    salted_password = hashlib.pbkdf2_hmac("sha256", password.encode("utf-8"), salt, iterations, 32)
    client_key = hmac.new(salted_password, b"Client Key", hashlib.sha256).digest()
    stored_key = hashlib.sha256(client_key).digest()
    server_key = hmac.new(salted_password, b"Server Key", hashlib.sha256).digest()
    channel_binding = base64.b64encode(gs2_header.encode("utf-8")).decode("ascii")
    client_final_without_proof = f"c={channel_binding},r={server_nonce}"
    auth_message = f"{client_first_bare},{server_first},{client_final_without_proof}".encode("utf-8")
    client_signature = hmac.new(stored_key, auth_message, hashlib.sha256).digest()
    proof = bytes(a ^ b for a, b in zip(client_key, client_signature))
    client_final = f"{client_final_without_proof},p={base64.b64encode(proof).decode('ascii')}"
    _send_frontend_packet(sock, b"p", client_final.encode("utf-8"))

    server_final_response = _read_backend_message(sock)
    if server_final_response[:1] != b"R" or struct.unpack(">I", server_final_response[5:9])[0] != 12:
        if server_final_response[:1] == b"E":
            raise RuntimeError(f"server rejected SCRAM proof: {server_final_response!r}")
        raise RuntimeError("expected AuthenticationSASLFinal")
    server_final = server_final_response[9:].decode("utf-8")
    server_attrs = _scram_attributes(server_final)
    if "v" not in server_attrs:
        raise RuntimeError(f"server-final message missing verifier: {server_final!r}")
    expected_server_signature = hmac.new(server_key, auth_message, hashlib.sha256).digest()
    actual_server_signature = base64.b64decode(server_attrs["v"])
    if not hmac.compare_digest(expected_server_signature, actual_server_signature):
        raise RuntimeError("server SCRAM signature mismatch")

    # AuthenticationOk, ParameterStatus burst, BackendKeyData, ReadyForQuery.
    authenticated = False
    while True:
        message = _read_backend_message(sock)
        if message[:1] == b"R":
            if struct.unpack(">I", message[5:9])[0] != 0:
                raise RuntimeError("unexpected authentication message after SCRAM final")
            authenticated = True
        elif message[:1] == b"E":
            raise RuntimeError(f"server rejected startup after SCRAM authentication: {message!r}")
        elif message[:1] == b"Z":
            break
    if not authenticated:
        raise RuntimeError("server did not send AuthenticationOk after SCRAM")


def test_binary_tcp_connect(host: str, port: int, report: SmokeReport) -> None:
    """Verify the binary protocol port accepts TCP connections."""
    t0 = time.perf_counter()
    try:
        with socket.create_connection((host, port), timeout=5) as _sock:
            elapsed = (time.perf_counter() - t0) * 1000
            report.add(TestResult(f"Binary protocol TCP connect ({host}:{port})", True, "connection accepted", elapsed))
    except Exception as e:
        elapsed = (time.perf_counter() - t0) * 1000
        report.add(TestResult(f"Binary protocol TCP connect ({host}:{port})", False, str(e), elapsed))


def test_binary_ssl_request(host: str, port: int, report: SmokeReport) -> None:
    """Send SSLRequest and verify the server requires TLS by answering 'S'."""
    t0 = time.perf_counter()
    try:
        with socket.create_connection((host, port), timeout=5) as sock:
            # PostgreSQL SSLRequest message: length=8, code=80877103
            ssl_request = struct.pack(">II", 8, 80877103)
            sock.sendall(ssl_request)
            response = sock.recv(1)
            elapsed = (time.perf_counter() - t0) * 1000
            ok = response == b"S"
            if response == b"S":
                msg = "server accepted TLS"
            elif response == b"N":
                msg = "server declined TLS (plain TCP fallback is no longer supported)"
            else:
                msg = f"unexpected response: {response!r}"
            report.add(TestResult("Binary protocol SSL negotiation", ok, msg, elapsed))
    except Exception as e:
        elapsed = (time.perf_counter() - t0) * 1000
        report.add(TestResult("Binary protocol SSL negotiation", False, str(e), elapsed))


def test_binary_startup_handshake(
    host: str,
    port: int,
    user: str,
    password: str,
    database: str,
    report: SmokeReport,
) -> None:
    """Complete the TLS upgrade and SCRAM-SHA-256 authentication."""
    t0 = time.perf_counter()
    ctx = _make_ssl_context()
    try:
        with socket.create_connection((host, port), timeout=10) as sock:
            # 1. SSLRequest must be upgraded; plaintext startup is refused by the server.
            sock.sendall(struct.pack(">II", 8, 80877103))
            ssl_response = sock.recv(1)
            if ssl_response != b"S":
                raise RuntimeError(f"TLS is required; SSLRequest answered {ssl_response!r}")

            # 2. Upgrade to TLS, send startup and complete SCRAM-SHA-256.
            with ctx.wrap_socket(sock, server_hostname=None) as ssock:
                first_response = _send_startup_message(ssock, user, database)
                _complete_scram_authentication(ssock, first_response, user, password)

            elapsed = (time.perf_counter() - t0) * 1000
            report.add(TestResult(
                "Binary protocol startup handshake",
                True,
                "SCRAM-SHA-256 authentication succeeded over TLS",
                elapsed,
            ))
    except Exception as e:
        elapsed = (time.perf_counter() - t0) * 1000
        report.add(TestResult("Binary protocol startup handshake", False, str(e), elapsed))


# ---------------------------------------------------------------------------
# Main runner
# ---------------------------------------------------------------------------

def parse_args() -> argparse.Namespace:
    p = argparse.ArgumentParser(description="SharpCoreDB compatibility smoke tests")
    p.add_argument("--host", default="127.0.0.1", help="Server host")
    p.add_argument("--https-port", type=int, default=8443, help="HTTPS API port")
    p.add_argument("--pg-port", type=int, default=5433, help="Binary protocol (PostgreSQL) port")
    p.add_argument("--username", default="smokeadmin", help="Admin username")
    p.add_argument("--password", default="admin123", help="Admin password")
    p.add_argument("--database", default="smokedb", help="Test database name")
    p.add_argument("--no-verify-tls", action="store_true", help="Disable TLS certificate verification")
    p.add_argument("--output", default="smoke-results.json", help="JSON results output file")
    p.add_argument("--timeout", type=int, default=30, help="Seconds to wait for server to be ready")
    return p.parse_args()


def wait_for_server(base_url: str, timeout_s: int, verify: bool) -> bool:
    """Poll the health endpoint until the server is ready or timeout expires."""
    deadline = time.monotonic() + timeout_s
    while time.monotonic() < deadline:
        try:
            import urllib.request, urllib.error, ssl as ssl_mod
            ctx = ssl_mod.create_default_context()
            ctx.check_hostname = False
            ctx.verify_mode = ssl_mod.CERT_NONE
            with urllib.request.urlopen(f"{base_url}/api/v1/health", context=ctx, timeout=3) as resp:
                if resp.status == 200:
                    return True
        except Exception:
            pass
        time.sleep(1)
    return False


def _configure_output_encoding() -> None:
    """Make console output encoding-safe.

    The report prints box-drawing separators and check-mark glyphs. On a Windows
    console with a legacy code page (cp1252/cp850) printing those raises
    UnicodeEncodeError and aborts the run before the first test — Linux CI (UTF-8)
    never sees it, so it is handled here instead of assumed.
    """
    for stream in (sys.stdout, sys.stderr):
        reconfigure = getattr(stream, "reconfigure", None)
        if reconfigure is None:
            continue
        try:
            reconfigure(encoding="utf-8", errors="replace")
        except (ValueError, OSError):
            pass


def main() -> int:
    _configure_output_encoding()
    args = parse_args()
    base_url = f"https://{args.host}:{args.https_port}"
    verify = not args.no_verify_tls

    report = SmokeReport(host=args.host, https_port=args.https_port, pg_port=args.pg_port)

    print(f"\n{BOLD}{CYAN}SharpCoreDB Compatibility Smoke Tests{RESET}")
    print(f"  Target : {base_url}  |  pg://{args.host}:{args.pg_port}")
    print(f"  Started: {report.started_at}\n")

    # Wait for server
    print(f"{CYAN}Waiting for server (timeout {args.timeout}s)…{RESET}")
    if not wait_for_server(base_url, args.timeout, verify):
        print(f"{RED}Server did not become ready within {args.timeout}s — aborting.{RESET}")
        return 2

    print(f"{GREEN}Server ready.{RESET}\n")

    # HTTP tests
    print(f"{BOLD}── HTTP REST API ─────────────────────────────{RESET}")
    if not HAS_REQUESTS:
        print(f"  {RED}requests not installed — skipping HTTP tests. Run: pip install requests{RESET}")
        token = None
    else:
        session = _make_session(False if args.no_verify_tls else verify)
        test_http_health(session, base_url, report)
        token = test_http_auth(session, base_url, args.username, args.password, report)
        if token:
            test_http_simple_query(session, base_url, token, args.database, report)
            test_http_metadata_discovery(session, base_url, token, args.database, report)
    test_http_backup_roundtrip(session, base_url, token, args.database, report)

    # Binary protocol tests
    print(f"\n{BOLD}── PostgreSQL Binary Protocol ────────────────{RESET}")
    test_binary_tcp_connect(args.host, args.pg_port, report)
    test_binary_ssl_request(args.host, args.pg_port, report)
    test_binary_startup_handshake(
        args.host, args.pg_port, args.username, args.password, args.database, report)

    # Summary
    print(f"\n{BOLD}── Summary ───────────────────────────────────{RESET}")
    total = report.passed + report.failed
    color = GREEN if report.all_passed else RED
    print(f"  {color}{report.passed}/{total} tests passed{RESET}")

    # Write JSON results
    with open(args.output, "w", encoding="utf-8") as f:
        json.dump(report.to_json(), f, indent=2)
    print(f"  Results written to {args.output}\n")

    return 0 if report.all_passed else 1


if __name__ == "__main__":
    sys.exit(main())
