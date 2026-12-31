# 13. Advanced Features, Integration & Troubleshooting

> Stored procedures, views, triggers, integration patterns, troubleshooting, and best practices.
> This chapter consolidates the legacy `docs/USER_MANUAL.md` into the current manual (v2.3.23).

---

## 13.1 Stored procedures

A procedure is a named SQL body stored in the database's catalogue. The DDL the engine implements is:

```sql
CREATE PROCEDURE proc_name @p1 INTEGER, @p2 TEXT [OUT|INOUT]
BEGIN
    UPDATE accounts SET balance = balance - @p1 WHERE id = @p2
END
```

`EXEC proc_name @p1=100, @p2=1` runs the body. The parameters are substituted into the body **textually**, before the
statements are executed, and the body is split on `;` into individual statements. That is the whole execution model:
`DECLARE`, `IF/ELSE`, `SET` and `… INTO …` are **not** parsed, and an `OUT`/`INOUT` parameter is a declared direction
that the metadata reports — the engine substitutes it like an input and returns no output value.

Procedures belong to one database (they are **not** process-wide), they are persisted with the catalogue on both
storage layouts and re-seeded when the parser is created, so they survive a reopen and an `EXEC` from a later handle
still works. `DROP PROCEDURE [IF EXISTS] name` removes one. To read them back:

```csharp
var procedures = ((IMetadataProvider)db).GetProcedures();   // name, declared parameters, body
// or over SQL:
// SELECT routine_name, routine_type FROM information_schema.routines
// SELECT parameter_name, parameter_mode FROM information_schema.parameters
```

Sequences (`CREATE SEQUENCE [IF NOT EXISTS] name [AS type] [START WITH n] [INCREMENT BY n]`, `DROP SEQUENCE`,
`NEXT VALUE FOR name`, `nextval('name')`) are persisted the same way, current value included, and read back the same
way (issue #874):

```csharp
var sequences = ((IMetadataProvider)db).GetSequences();   // Name, Schema, LocalName, StartWith, IncrementBy, CurrentValue
var script = sequences[0].GetCreateScript();              // CREATE SEQUENCE order_seq START WITH 10 INCREMENT BY 5
// or over SQL:
// SELECT sequence_schema, sequence_name, start_value, increment, current_value FROM information_schema.sequences
```

- `CurrentValue` is the value last handed out, or `null` before the first `NEXT VALUE FOR` (the next one returns
  `StartWith`). Every value is a 64-bit integer; there are no `MINVALUE`/`MAXVALUE`/`CYCLE` options, so
  `information_schema.sequences` reports `data_type = bigint`, the `bigint` range and `cycle_option = NO`.
- A sequence may be schema-qualified: `CREATE SEQUENCE sales.seq` registers the flat name `sales.seq`, which
  `NEXT VALUE FOR sales.seq`, `NEXT VALUE FOR "sales"."seq"`, `nextval('sales.seq')` and `DROP SEQUENCE` all resolve.
  `SequenceInfo.Name` is that flat name (as `TableInfo.Name` is for tables), `Schema` is `sales` and `LocalName` is
  `seq`; an unqualified sequence reports `Schema = public`. The schema is not checked against `CREATE SCHEMA`.
- `SELECT NEXT VALUE FOR order_seq` without an alias names its column by the expression text,
  `NEXT VALUE FOR order_seq` — the rule SQLite uses for every unaliased expression, and the one `nextval('order_seq')`
  already followed.

## 13.2 Views & materialized views

Views act as virtual tables; `CREATE MATERIALIZED VIEW` is accepted, stored and reported (its `MATERIALIZED` flag is part
of the view's metadata) but it does **not** precompute anything — the definition is re-executed for every query and there
is no `REFRESH` statement. Materialize into a table if you need a snapshot:

```sql
CREATE VIEW active_users AS
SELECT id, name, email, age FROM users WHERE age >= 18;

CREATE MATERIALIZED VIEW user_stats AS
SELECT city, COUNT(*) AS user_count, AVG(age) AS avg_age
FROM users
GROUP BY city;
```

```csharp
var rows = db.ExecuteQuery("SELECT * FROM active_users WHERE age > 25");
db.ExecuteSQL("DROP VIEW active_users");
```

A view is part of the database's catalog, so it survives a reopen on both storage layouts (and so does a stored
procedure, see §13.1). `IMetadataProvider.GetViews()` reports the definition, the `MATERIALIZED` flag and the derived
columns; `SELECT … FROM <view>` expands the definition as a derived table.

## 13.3 Triggers

Triggers run automatically on data changes:

```sql
-- AFTER UPDATE — audit trail
CREATE TRIGGER audit_user_changes
AFTER UPDATE ON users
BEGIN
    INSERT INTO audit_log (table_name, action, timestamp, old_data, new_data)
    VALUES ('users', 'UPDATE', CURRENT_TIMESTAMP, OLD.*, NEW.*)
END;

-- BEFORE INSERT — validation
CREATE TRIGGER validate_age
BEFORE INSERT ON users
BEGIN
    IF NEW.age < 0 OR NEW.age > 150 THEN
        RAISE ERROR 'Invalid age'
    END IF
END;

DROP TRIGGER audit_user_changes;
```

## 13.4 Integration patterns

### ASP.NET Core

```csharp
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSharpCoreDB();
builder.Services.AddScoped<IUserRepository, UserRepository>();
var app = builder.Build();

// One database instance per request (factory-managed)
app.MapGet("/users", (DatabaseFactory factory) =>
{
    using var db = factory.Create("./app.db", "password");
    return Results.Ok(db.ExecuteQuery("SELECT * FROM users"));
});
app.Run();
```

### Repository pattern

```csharp
public class UserRepository
{
    private readonly DatabaseFactory _factory;
    public UserRepository(DatabaseFactory factory) => _factory = factory;

    public User? GetById(int id)
    {
        using var db = _factory.Create("./app.db", "password");
        var row = db.FindByPrimaryKey("users", key: id);  // ⚡ Direct API fast path
        return row != null ? MapToUser(row) : null;
    }

    public void Add(User user)
    {
        using var db = _factory.Create("./app.db", "password");
        db.Insert("users", new Dictionary<string, object>
        {
            ["name"] = user.Name, ["email"] = user.Email, ["age"] = user.Age
        });
        db.Flush();
    }
}
```

> ⚡ For hot paths, prefer `FindByPrimaryKey`/`ExecuteQueryStruct` and reuse the `IDatabase`
> instance instead of opening one per call — see the [Performance Guide](performance.md).

### Unit testing

```csharp
[TestClass]
public class UserRepositoryTests
{
    [TestMethod]
    public void GetById_WithValidId_ReturnsUser()
    {
        var factory = new DatabaseFactory(services: new ServiceCollection().BuildServiceProvider());
        var dbPath = Path.Combine(Path.GetTempPath(), $"scdb-test-{Guid.NewGuid()}");
        using var db = factory.Create(dbPath, masterPassword: "test");
        db.ExecuteSQL("CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT, email TEXT, age INTEGER)");
        db.ExecuteSQL("INSERT INTO users VALUES (1, 'Alice', 'alice@example.com', 30)");
        db.Flush();

        var user = new UserRepository(factory).GetById(1);

        Assert.IsNotNull(user);
        Assert.AreEqual("Alice", user.Name);
    }
}
```

## 13.5 Troubleshooting

| Symptom | Cause | Fix |
|---------|-------|-----|
| "Database is locked" | Multiple instances open the same file | One `IDatabase` instance per application path |
| Data lost after restart | Missing `Flush()`/`Commit` | Call `db.Flush()` after write batches |
| Out of memory on large reads | Whole-result materialization | Use `LIMIT @n OFFSET @m` pagination or streaming |
| Slow queries | Full scans on non-indexed predicates | `CREATE INDEX` on filtered columns; hash for `=`, B-tree for ranges |
| File corruption | Unexpected shutdown | WAL auto-recovers; see `docs/scdb/PRODUCTION_GUIDE.md` for `.scdb` repair |

## 13.6 Best practices

1. **Always `using`/dispose** `IDatabase` instances.
2. **Parameterize all SQL** (`@name`) — prevents injection and hits the plan cache.
3. **Batch writes** (`InsertBatch`, `UpdateBatch`/`DeleteBatch`, `ExecuteBatchSQL`) instead of per-row loops.
4. **Index hot lookup columns** — hash index for point lookups, B-tree for ranges.
5. **Flush after write batches** — one durability point per batch.
6. **Use transactions** for multi-statement operations (`BeginTransaction`/`Commit`).
7. **Monitor database size** and plan retention (`db.GetTables()`, `db.VacuumAsync()`).
8. **Back up regularly** — `.scdb` repair:
   `docs/scdb/PRODUCTION_GUIDE.md`.
9. **Benchmark on the target machine** — see [Performance Guide](performance.md).
