// Change notification sample for SharpCoreDB.Server (feature 023).
// Start the server with Server:Notifications:Enabled=true, then run this sample:
//   dotnet run -- "Server=localhost;Port=5001;Database=testdb;Username=admin;Password=admin123"

using SharpCoreDB.Client;

var connectionString = args.FirstOrDefault()
    ?? "Server=localhost;Port=5001;Database=testdb;Username=admin;Password=admin123";

await using var connection = new SharpCoreDBConnection(connectionString);
await connection.OpenAsync();
Console.WriteLine($"Connected (session {connection.SessionId}). Subscribing to table 'orders'...");

using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
try
{
    await foreach (var change in connection.SubscribeAsync("orders", ChangeKinds.All, cancellationToken: cts.Token))
    {
        if (change.Operation == "Heartbeat")
        {
            continue;
        }

        Console.WriteLine(
            $"seq={change.CommitSeq} db={change.Database} table={change.Table} " +
            $"op={change.Operation} pk={change.PrimaryKey ?? "-"} resync={change.ResyncRequired}");

        if (change.NewValues.Count > 0)
        {
            Console.WriteLine("  new: " + string.Join(", ", change.NewValues.Select(pair => $"{pair.Key}={pair.Value}")));
        }
    }
}
catch (OperationCanceledException)
{
    Console.WriteLine("Subscription ended.");
}
