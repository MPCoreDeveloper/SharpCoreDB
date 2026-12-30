// <copyright file="Program.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using SharpCoreDB.Functional;
using SharpCoreDB.Interfaces;
using static SharpCoreDB.Functional.Prelude;

Console.WriteLine("SharpCoreDB.Functional order workflow demo");
Console.WriteLine();

var services = new ServiceCollection();
services.AddSharpCoreDB();
var provider = services.BuildServiceProvider();
var factory = provider.GetRequiredService<DatabaseFactory>();
var dbPath = Path.Combine(Path.GetTempPath(), $"SharpCoreDB_FunctionalDemo_{Guid.NewGuid():N}");
var db = factory.Create(dbPath, "demo-password");

try
{
    db.ExecuteSQL("""
        CREATE TABLE Orders (
            Id INTEGER PRIMARY KEY,
            CustomerName TEXT,
            Email TEXT,
            Total REAL,
            Status TEXT
        )
        """);

    var fdb = db.Functional();

    Console.WriteLine("1. Insert orders with Option/Fin results");
    foreach (var order in new[]
    {
        new OrderRow { Id = 1, CustomerName = "Ada Lovelace", Email = "ada@example.com", Total = 199.95m, Status = "Open" },
        new OrderRow { Id = 2, CustomerName = "Grace Hopper", Email = null, Total = 42.00m, Status = "Open" },
        new OrderRow { Id = 3, CustomerName = "Linus Torvalds", Email = "linus@example.com", Total = 75.50m, Status = "Confirmed" },
    })
    {
        var inserted = await fdb.InsertAsync("Orders", order);
        inserted.Match(
            Succ: _ => Console.WriteLine($"   inserted order {order.Id}"),
            Fail: error => Console.WriteLine($"   insert failed for order {order.Id}: {error.Message}"));
    }

    Console.WriteLine();
    Console.WriteLine("2. Optional lookup and Option chaining");
    var found = await fdb.GetByIdAsync<OrderRow>("Orders", 1);
    var foundName = found
        .Map(order => order.CustomerName)
        .Bind(name => string.IsNullOrWhiteSpace(name) ? Option<string>.None : Option<string>.Some(name))
        .IfNone("unknown customer");
    Console.WriteLine($"   order 1 customer: {foundName}");

    var missing = await fdb.GetByIdAsync<OrderRow>("Orders", 999);
    Console.WriteLine($"   order 999 exists: {missing.IsSome}");
    Console.WriteLine($"   order 999 label: {missing.Map(order => order.Status).IfNone("not found")}");

    Console.WriteLine();
    Console.WriteLine("3. Confirm an order through Option -> Fin -> UpdateAsync");
    var confirm = found.Map(order => order with { Status = "Confirmed" });
    var saved = await confirm.Match(
        Some: order => fdb.UpdateAsync("Orders", order.Id, order),
        None: () => Task.FromResult(Fin<Unit>.Fail(Error.New("Order 1 was not found."))));
    saved.Match(
        Succ: _ => Console.WriteLine("   order 1 confirmed"),
        Fail: error => Console.WriteLine($"   confirm failed: {error.Message}"));

    Console.WriteLine();
    Console.WriteLine("4. Seq<T> query and filtering");
    var openOrders = await fdb.QueryAsync<OrderRow>(
        "SELECT * FROM Orders WHERE Status = @status ORDER BY Id",
        new Dictionary<string, object?> { ["status"] = "Open" });
    var highValue = openOrders.Filter(order => order.Total >= 40m);
    Console.WriteLine($"   open orders: {openOrders.Count}, high value: {highValue.Count}");
    foreach (var order in highValue)
    {
        Console.WriteLine($"   #{order.Id} {order.CustomerName} total={order.Total:F2}");
    }

    Console.WriteLine();
    Console.WriteLine("5. Functional SQL: IS SOME / IS NONE / UNWRAP");
    var withEmail = await fdb.ExecuteFunctionalSqlAsync<OrderRow>(
        "SELECT Id, CustomerName, Email OPTIONALLY FROM Orders WHERE Email IS SOME ORDER BY Id");
    Console.WriteLine($"   orders with email: {withEmail.Count}");
    foreach (var maybeOrder in withEmail)
    {
        maybeOrder.IfSome(order => Console.WriteLine($"   #{order.Id} {order.Email}"));
    }

    var withoutEmail = await fdb.ExecuteFunctionalSqlUnwrappedAsync<ContactRow>(
        "SELECT Id, CustomerName AS Name, UNWRAP Email AS SafeEmail DEFAULT 'none' FROM Orders WHERE Email IS NONE ORDER BY Id");
    foreach (var contact in withoutEmail)
    {
        Console.WriteLine($"   no-email contact: #{contact.Id} {contact.Name} ({contact.SafeEmail})");
    }

    Console.WriteLine();
    Console.WriteLine("6. Count and delete");
    var confirmedCount = await fdb.CountAsync(
        "Orders",
        "Status = @status",
        new Dictionary<string, object?> { ["status"] = "Confirmed" });
    Console.WriteLine($"   confirmed orders: {confirmedCount}");

    var deleted = await fdb.DeleteAsync("Orders", 2);
    deleted.Match(
        Succ: _ => Console.WriteLine("   order 2 deleted"),
        Fail: error => Console.WriteLine($"   delete failed: {error.Message}"));
    Console.WriteLine($"   remaining orders: {await fdb.CountAsync("Orders")}");
    Console.WriteLine();
    Console.WriteLine("Functional demo complete.");
}
finally
{
    if (db is IDisposable disposable)
    {
        disposable.Dispose();
    }

    try
    {
        if (Directory.Exists(dbPath))
        {
            Directory.Delete(dbPath, recursive: true);
        }
    }
    catch
    {
        // Best-effort cleanup of the temporary demo database.
    }
}

public sealed record OrderRow
{
    public int Id { get; set; }
    public string CustomerName { get; set; } = string.Empty;
    public string? Email { get; set; }
    public decimal Total { get; set; }
    public string Status { get; set; } = "Draft";
}

public sealed record ContactRow
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string SafeEmail { get; set; } = string.Empty;
}
