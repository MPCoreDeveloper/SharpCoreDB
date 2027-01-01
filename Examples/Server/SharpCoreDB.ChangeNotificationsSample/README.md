# SharpCoreDB change notifications sample

Demonstrates `SharpCoreDB.Client` table subscriptions against a SharpCoreDB.Server with
`Server:Notifications:Enabled=true` and `Server:Notifications:RetentionSize`/`QueueCapacity`
configured as needed.

```powershell
dotnet run --project Examples/Server/SharpCoreDB.ChangeNotificationsSample -- `
  "Server=localhost;Port=5001;Database=testdb;Username=admin;Password=admin123"
```

Then write to the `orders` table in another session; each committed INSERT/UPDATE/DELETE is delivered on
the stream. Use `connection.OnChange(...)` for a callback wrapper or `SubscribeQueryAsync(...)` for a
`SELECT` predicate subscription. See `docs/server/CHANGE_NOTIFICATIONS.md` for configuration, retention,
backpressure, PostgreSQL `scdb_changes_<table>` channels and security limits.
