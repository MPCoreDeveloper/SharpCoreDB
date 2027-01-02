# Calling external APIs without holding a transaction

**Scope:** SharpCoreDB 2.3.24, embedded (in-process) and server mode.

## 1. The problem

Calling an external API (a payment provider, a mailer, a third-party workflow) inside a database
transaction has two failures:

- **Long transactions.** A slow vendor keeps the transaction open. Embedded, that means the single
  writer is held; in server mode, `SingleWriter` blocks every other writer on that database, and any
  writer mode holds resources longer than needed.
- **Partial failure.** Moving the call outside the transaction creates a window: the API succeeds,
  the local write fails 20 ms later. The side effect is real and the database has no record of it.

A two-step state machine (write `PENDING`, call the API, update to `SUCCESS` or `FAILED`) removes the long transaction,
but leaves two questions: what happens when the process dies after the API call, and who cleans up
records stuck in `PENDING`.

The **outbox** is the durable form of that state machine. The business row and the intent to call the
API commit in **one local transaction**. A dispatcher reads the intent, calls the API, and records the
outcome. The API is never called while the writing transaction is open.

## 2. Decision guide

| Option | When it fits | What it costs |
|---|---|---|
| Call the API inside the transaction | The call is fast, local, bounded and a vendor hiccup is acceptable as a transaction failure | Holds the transaction (and, on a `SingleWriter` database, the database gate) for the duration of the network call |
| Call the API outside, no outbox | Losing the side effect is acceptable | Manual reconciliation when the local write fails after the API succeeded |
| Outbox | Almost always for side effects that must not be lost and must not run inside a transaction | At-least-once delivery, so the API call must be idempotent; a dispatcher process has to run |

The rest of this document describes the outbox in both operating modes.

## 3. Case 1: Embedded SharpCoreDB (in-process)

### 3.1 Write the business row and the outbox row in one transaction

`SharpCoreDB.CQRS` ships a persistent outbox backed by a SharpCoreDB table. The outbox insert uses
`ExecuteBatchSQL`, which only starts its own storage transaction when one is not already open. Inside
`BeginBatchUpdate` it joins the caller's transaction, so both rows commit or roll back together.

```csharp
using SharpCoreDB;
using SharpCoreDB.CQRS;

db.BeginBatchUpdate();
try
{
    db.ExecuteSQL(
        "INSERT INTO orders (id, amount, status) VALUES (@id, @amount, 'PENDING')",
        new Dictionary<string, object?> { ["@id"] = orderId, ["@amount"] = amount });

    await outboxStore.AddAsync(new OutboxMessage(
        MessageId: chargeId,              // also the API idempotency key
        AggregateId: orderId,
        MessageType: "Payment.Charge",
        Payload: payload,
        CreatedAtUtc: DateTimeOffset.UtcNow,
        IsPublished: false));

    db.EndBatchUpdate();                  // commits both rows
}
catch
{
    db.CancelBatchUpdate();               // rolls both rows back
    throw;
}
```

`IDatabase` exposes the transaction boundary as `BeginBatchUpdate()`, `EndBatchUpdate()` and
`CancelBatchUpdate()` (see `src/SharpCoreDB/DatabaseExtensions.cs`).

### 3.2 Register the persistent outbox and its worker

```csharp
using SharpCoreDB.CQRS;

services.AddSharpCoreDB();
services.AddSharpCoreDBCqrs();
services.AddPersistentOutbox("scdb_outbox");       // SharpCoreDbOutboxStore
services.AddOutboxRetryPolicy(options =>
{
    options.BaseDelay = TimeSpan.FromSeconds(2);
    options.MaxDelay = TimeSpan.FromMinutes(5);
    options.MaxAttempts = 8;
    options.DeadLetterTableName = "scdb_outbox_deadletter";
});

services.AddSingleton<IOutboxPublisher, PaymentOutboxPublisher>();
services.AddOutboxWorker(options =>
{
    options.BatchSize = 50;
    options.PollInterval = TimeSpan.FromSeconds(5);
});
```

The worker (`OutboxDispatchBackgroundService`) polls on a `PeriodicTimer` and calls
`OutboxDispatchService.DispatchUnpublishedAsync`:

1. Read unpublished rows from `IOutboxStore.GetUnpublishedAsync(limit)`.
2. Call `IOutboxPublisher.PublishAsync(message)`.
3. On success, `MarkPublishedAsync(messageId)` removes the row.
4. On failure, `RecordFailureAsync(messageId, error)` increments `attempt_count`, stores `last_error`
   and sets `next_attempt_utc` with exponential backoff
   (`BaseDelay * 2^(attempt - 1)`, capped at `MaxDelay`).
5. When `attempt_count` reaches `MaxAttempts`, the message moves to the dead-letter table.

A failure on one message does not abort the batch; the dispatcher records it and continues with the
next message. `OutboxHostedServiceOptions.MaxIterations` bounds the worker for deterministic runs.

The publisher owns the external contract. Carry the message id as the vendor idempotency key:

```csharp
public sealed class PaymentOutboxPublisher(HttpClient http) : IOutboxPublisher
{
    public async Task PublishAsync(OutboxMessage message, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://payments.example.com/charges");
        request.Headers.Add("Idempotency-Key", message.MessageId);
        request.Content = new ByteArrayContent(message.Payload.ToArray());

        using var response = await http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
    }
}
```

### 3.3 Table schema

`SharpCoreDbOutboxStore` creates the live outbox table on first use:

```sql
CREATE TABLE scdb_outbox (
    message_id TEXT PRIMARY KEY,
    aggregate_id TEXT,
    message_type TEXT,
    payload_hex TEXT,
    created_at_utc TEXT,
    attempt_count INTEGER,
    last_error TEXT,
    next_attempt_utc TEXT
);
```

Dead-letter rows are created in `scdb_outbox_deadletter` with `failed_at_utc` instead of
`next_attempt_utc`:

```sql
CREATE TABLE scdb_outbox_deadletter (
    message_id TEXT PRIMARY KEY,
    aggregate_id TEXT,
    message_type TEXT,
    payload_hex TEXT,
    created_at_utc TEXT,
    attempt_count INTEGER,
    last_error TEXT,
    failed_at_utc TEXT
);
```

`AddAsync` is idempotent on `message_id`: it returns `false` when the id already exists in the outbox
or the dead-letter table. `GetUnpublishedAsync` skips rows whose `next_attempt_utc` is still in the
future and returns rows ordered by `created_at_utc`.

### 3.4 Reconciliation

Dead-lettered messages are read and requeued through the store:

```csharp
var deadLetters = await outboxStore.GetDeadLettersAsync(100);
foreach (var deadLetter in deadLetters)
{
    // inspect message_type, last_error, attempt_count, then decide
}

await outboxStore.RequeueDeadLetterAsync("message-id-to-requeue");
```

Requeueing moves the row back to `scdb_outbox` with `attempt_count = 0` and `next_attempt_utc` set to
now. Rows that have been failing in the live table can be inspected with ordinary SQL, for example
`SELECT message_id, aggregate_id, attempt_count, last_error, next_attempt_utc FROM scdb_outbox WHERE next_attempt_utc <= @now`.

### 3.5 Concurrency note

The outbox store serializes its own work with an in-process `Lock`. The default engine concurrency
mode is `SingleWriter`: one write transaction at a time. For concurrent writers on one database, open
it with `ConcurrencyMode.MultiWriter` (MVCC on the `MvccStore`): a second writer of the same row is
refused with `MvccWriteConflictException` (first-committer-wins), readers never block, and writers of
different rows do not wait on each other. The outbox still works the same way; the transaction
boundary and the dispatcher loop do not change.

## 4. Case 2: Server mode

### 4.1 What changes in server mode

- **One `Database` per hosted database.** `DatabaseInstance` owns a single engine instance and a
  `ConnectionPool` of `PooledConnection` wrappers over it. Clients connect as **sessions**; gRPC is
  the flagship protocol, with the PostgreSQL-wire binary listener and the REST/WebSocket endpoints
  alongside.
- **Transactions are session-bound.** `DatabaseService` exposes `BeginTransaction`,
  `CommitTransaction` and `RollbackTransaction` taking `SessionId` and `TransactionId`. Once a
  session has an active transaction, `ExecuteQuery` and `ExecuteNonQuery` on that session run inside
  it. Requests carry only `SessionId`; there is no per-statement transaction header. All statements
  of one transaction must therefore use the **same open connection/session**.
- **A session can be reaped.** `SessionReaperService` sweeps every minute and calls
  `SessionManager.CleanupExpiredSessionsAsync` for sessions idle over 30 minutes.
  `SessionManager.RemoveSessionAsync` rolls back any transaction the session holds. The .NET client
  sends a best-effort `Disconnect` on close or dispose.
- **The outbox is not wired into the server.** Neither `SharpCoreDB.Server` nor
  `SharpCoreDB.Server.Core` references `SharpCoreDB.CQRS`, and `SharpCoreDbOutboxStore` takes an
  in-process `IDatabase`. The outbox table can still be used from clients with plain SQL, and a
  server-hosted dispatcher can be added (see section 4.5).

### 4.2 Transaction over the gRPC client

`SharpCoreDB.Client` is the gRPC client for the server. `SharpCoreDB.Data.Provider` is the
in-process ADO.NET provider for a database file, not the network client.

```csharp
using SharpCoreDB.Client;

await using var connection = new SharpCoreDBConnection(
    "Server=db.internal;Port=5001;Database=orders;SSL=true;Username=app;Password=***");
await connection.OpenAsync();

await using var transaction = await connection.BeginTransactionAsync();

var command = connection.CreateCommand();

command.CommandText = "INSERT INTO orders (id, amount, status) VALUES (@id, @amount, 'PENDING')";
command.AddParameter("@id", orderId);
command.AddParameter("@amount", amount);
await command.ExecuteNonQueryAsync();

command.ClearParameters();
command.CommandText =
    "INSERT INTO scdb_outbox (message_id, aggregate_id, message_type, payload_hex, created_at_utc, attempt_count, last_error, next_attempt_utc) " +
    "VALUES (@messageId, @aggregateId, @messageType, @payloadHex, @createdAtUtc, 0, '', @nextAttemptUtc)";
command.AddParameter("@messageId", chargeId);
command.AddParameter("@aggregateId", orderId);
command.AddParameter("@messageType", "Payment.Charge");
command.AddParameter("@payloadHex", Convert.ToHexString(payload));
command.AddParameter("@createdAtUtc", now);
command.AddParameter("@nextAttemptUtc", now);
await command.ExecuteNonQueryAsync();

await transaction.CommitAsync();   // both rows commit together on the server
```

Disposing a transaction that was never committed sends a rollback. The PostgreSQL wire protocol
(section 4.3) reaches the same server-side session transaction model with `BEGIN`, `COMMIT` and
`ROLLBACK`.

### 4.3 PostgreSQL wire alternative

The PostgreSQL wire listener is opt-in (`EnableBinaryProtocol = true`, default port 5433), enforces
TLS 1.2+ and SCRAM-SHA-256 authentication, and accepts standard PostgreSQL drivers such as Npgsql.

- `BEGIN` opens a session transaction; its first write takes ownership of the database's transaction
  as described in section 4.4; `COMMIT` or `ROLLBACK` ends it and releases the gate.
- A failed statement inside an open transaction marks that transaction failed until it ends.
- Several statements sent in one simple query, or several Executes before a Sync, run in one implicit
  transaction that commits when all succeed and rolls back when one fails.
- Waiting longer than 10 seconds for another session's transaction fails with SQLSTATE `55P03`
  (`lock_not_available`).

With Npgsql, the two inserts above run inside `await using var tx = await conn.BeginTransactionAsync();`
using the same table and column names.

### 4.4 Concurrency mode and the transaction gate

`ServerConfiguration` picks the per-database concurrency mode:

- **`SingleWriter` (default).** `BeginTransaction` is logical: no storage transaction is opened, so
  two sessions can begin at once. The first write takes the per-database `DatabaseTransactionGate`
  and opens the single storage transaction. Any other session's statement (transactional or not)
  waits up to 10 seconds for that owner and then fails with `TransactionBusy`, and the PostgreSQL wire
  reports SQLSTATE `55P03`. Single-row `INSERT`s are buffered per session with a read-through overlay
  and materialized at commit or when a read cannot be overlaid. Holding a session transaction open
  across a slow external API call therefore blocks every other writer on that database.
- **`MultiWriter`.** The tables live on the MVCC store (`MvccStore`). Each session's transaction is
  its own `IMvccTransaction` (`MvccSessionTransactions`). Reads run at a pinned snapshot and never
  block; writers of different rows do not wait on each other; a second writer of the same row is
  refused with `MvccWriteConflictException` (first-committer-wins), which the application should
  treat as a retry signal.

This is why the outbox is the recommended shape in server mode too: keep the session transaction
short (business row plus outbox row), commit it, and let a dispatcher make the external call outside
any session transaction.

### 4.5 Where the dispatcher runs

Because the server does not reference `SharpCoreDB.CQRS`, pick one of two placements:

**Option A: application-side dispatcher over gRPC.** A dedicated service opens its own session to the
server and operates on the outbox table with plain SQL, reproducing the store's lifecycle:

1. Read due rows: `SELECT message_id, aggregate_id, message_type, payload_hex, created_at_utc, attempt_count FROM scdb_outbox WHERE next_attempt_utc <= @now ORDER BY created_at_utc LIMIT @limit`.
2. For each row, decode `payload_hex` with `Convert.FromHexString`, call the external API with
   `Idempotency-Key = message_id`, and on success
   `DELETE FROM scdb_outbox WHERE message_id = @id`.
3. On failure, update `attempt_count`, `last_error` and `next_attempt_utc` with the same exponential
   backoff, or move the row to `scdb_outbox_deadletter` when attempts are exhausted.

This works against any SharpCoreDB endpoint (gRPC or PostgreSQL wire), needs no server change, and
keeps the table shape compatible with `SharpCoreDbOutboxStore` if the dispatcher later moves
in-process.

**Option B: server-hosted dispatcher.** Add a `SharpCoreDB.CQRS` reference to the server project and
register a hosted service that walks the `DatabaseRegistry` instances, obtains a
`PooledConnection` per database, and runs `OutboxDispatchService` with an in-process
`SharpCoreDbOutboxStore`. `SessionReaperService` and `DatabaseBackupSchedulerService` in
`src/SharpCoreDB.Server` show the hosted-service pattern. With multiple hosted databases or tenants,
run one outbox table and one dispatch loop per database.

### 4.6 Session failure and the outbox

If a client disappears between `BeginTransaction` and `CommitTransaction`, its session is removed
either by the disconnect path or by the reaper after the idle timeout, and its transaction is rolled
back. The outbox does not depend on that cleanup: the writing transaction is short, and the external
call happens after it commits, so a crash cannot leave a charged customer without a durable outbox
row. What a crash can leave behind is a row that was delivered but not marked published, which the
idempotency key covers.

### 4.7 Security and multi-database notes

- TLS 1.2+ is enforced for gRPC and the PostgreSQL wire listener; there is no plain-HTTP endpoint.
- Sessions authenticate (JWT bearer token or client certificate for gRPC; SCRAM-SHA-256 for the
  PostgreSQL wire) and are subject to RBAC and database grants. The dispatcher needs its own
  credentials with read/write access to the outbox tables on each database it serves.
- Outbox tables live inside each hosted database. System databases and tenant databases each have
  their own outbox and their own dispatcher.

## 5. Guarantees and limits (both cases)

- **Atomic local write.** The business row and the outbox row commit or roll back together.
- **At-least-once delivery.** If the dispatcher crashes after the API call succeeds but before
  marking the row published, the row is dispatched again. The external API must therefore be
  idempotent on the message id.
- **The outbox table is a work queue, not an audit log.** `MarkPublishedAsync` deletes the row. For
  history or status reporting, keep a separate status column (`PENDING`/`SUCCESS`/`FAILED`) in the
  application table or use `SharpCoreDB.EventSourcing`.
- **Stuck `PENDING` work** is visible as rows in the outbox whose `next_attempt_utc` is in the past,
  or rows in the dead-letter table. Requeue dead letters after fixing the cause.
- **Never call the external API while holding a transaction**, in either mode. In server mode with
  `SingleWriter`, that rule is enforced by the transaction gate blocking every other writer on the
  database.

## 6. Embedded versus server mode

| Concern | Embedded | Server mode |
|---|---|---|
| Transaction API | `BeginBatchUpdate` / `EndBatchUpdate` / `CancelBatchUpdate` on `IDatabase` | `BeginTransaction` / `CommitTransaction` / `RollbackTransaction` RPCs bound to the session; `SharpCoreDB.Client` or PostgreSQL wire |
| Write concurrency | Default `SingleWriter`; opt in to `ConcurrencyMode.MultiWriter` (MVCC) | Per database: `SingleWriter` gate with 10 s wait, or `MultiWriter` MVCC with per-row conflicts |
| Outbox store | `SharpCoreDbOutboxStore` from `SharpCoreDB.CQRS` | Not referenced by the server; use SQL over a client session or host the dispatcher in the server |
| Dispatcher placement | `AddOutboxWorker` hosted service in the same process | Application-side worker over gRPC, or a server-hosted hosted service walking `DatabaseRegistry` |
| Abandoned transaction | Caller rolls back (`CancelBatchUpdate`) | Session removal or `SessionReaperService` (30 min idle) rolls back |
| Transport security | Local file access | TLS 1.2+; JWT or client certificate for gRPC, SCRAM-SHA-256 for PostgreSQL wire |
| Reconciliation | `GetDeadLettersAsync` / `RequeueDeadLetterAsync` | Same queries over SQL; dead-letter and overdue rows per database |

## 7. References

- [CQRS package guide](README.md)
- [CQRS quickstart](QUICKSTART.md)
- [Per-session transaction isolation](../server/PER_SESSION_TRANSACTION_ISOLATION.md)
- [MVCC engine design](../storage/MVCC_ENGINE_DESIGN.md)
- [Server configuration schema](../server/CONFIGURATION_SCHEMA.md)
- [PostgreSQL binary protocol specification](../server/BINARY_PROTOCOL_SPEC.md)

Source files:

- `src/SharpCoreDB.CQRS/SharpCoreDbOutboxStore.cs`
- `src/SharpCoreDB.CQRS/OutboxDispatchService.cs`
- `src/SharpCoreDB.CQRS/OutboxDispatchBackgroundService.cs`
- `src/SharpCoreDB.CQRS/OutboxRetryPolicyOptions.cs`
- `src/SharpCoreDB.CQRS/CqrsServiceCollectionExtensions.cs`
- `src/SharpCoreDB/DatabaseExtensions.cs`
- `src/SharpCoreDB.Server.Core/DatabaseService.cs`
- `src/SharpCoreDB.Server.Core/DatabaseTransactionGate.cs`
- `src/SharpCoreDB.Server.Core/Transactions/MvccSessionTransactions.cs`
- `src/SharpCoreDB.Server.Core/PgWireTransaction.cs`
- `src/SharpCoreDB.Server/SessionReaperService.cs`
- `src/SharpCoreDB.Client/SharpCoreDBConnection.cs`
- `src/SharpCoreDB.Client/SharpCoreDBCommand.cs`
