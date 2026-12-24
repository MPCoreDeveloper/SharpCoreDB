using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;

// Native-AOT smoke probe for the persisted contract. Everything it asserts has to survive a reopen through
// source-generated JSON and reflection-free execution, because a native-AOT publish is what the embedded engine and the
// gRPC server ship as:
//   - a CHECK constraint (column and table level), a view and a stored procedure;
//   - a declared index and a declared UNIQUE index;
//   - a column-level UNIQUE constraint;
//   - the user store (users.json / the sys:users block);
//   - the query-plan contract, serialized through the source-generated metadata.
// The reflection-based JSON resolver is not installed when JsonSerializer.IsReflectionEnabledByDefault is false, which is
// exactly the AOT case — the project sets that switch, so `dotnet run` checks the same thing a publish does.
Console.WriteLine($"[aot] JsonSerializer.IsReflectionEnabledByDefault = {JsonSerializer.IsReflectionEnabledByDefault}");

var root = Path.Combine(Path.GetTempPath(), "scdb-aot-catalog-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);

var services = new ServiceCollection();
services.AddSharpCoreDB();
var factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();

var failures = 0;

foreach (var (label, path) in new[]
{
    ("directory ", Path.Combine(root, "probe.db")),
    ("single-file", Path.Combine(root, "probe.scdb")),
})
{
    IDatabase Open() => path.EndsWith(".scdb", StringComparison.OrdinalIgnoreCase)
        ? factory.CreateWithOptions(path, "pw", DatabaseOptions.CreateSingleFileDefault())
        : factory.Create(path, "pw");

    var first = Open();
    await first.ExecuteSQLAsync("CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT UNIQUE CHECK (length(body) > 0), lo INTEGER, hi INTEGER, CHECK (lo <= hi))");
    await first.ExecuteSQLAsync("INSERT INTO notes (id, body, lo, hi) VALUES (1, 'hello', 1, 2)");
    await first.ExecuteSQLAsync("CREATE VIEW notes_view AS SELECT id, body, lo, hi FROM notes");
    await first.ExecuteSQLAsync("CREATE PROCEDURE bump @id INTEGER BEGIN UPDATE notes SET lo = lo + 1 WHERE id = @id END");
    await first.ExecuteSQLAsync("CREATE PROCEDURE bump_all BEGIN UPDATE notes SET hi = hi + 10 END");
    await first.ExecuteSQLAsync("CREATE INDEX idx_notes_body ON notes(body)");
    await first.ExecuteSQLAsync("CREATE UNIQUE INDEX ux_notes_lo ON notes(lo)");
    first.CreateUser("aot", "secret");
    first.Flush();
    (first as IDisposable)?.Dispose();

    var second = Open();
    var metadata = (IMetadataProvider)second;

    var checks = metadata.GetConstraints("notes").Count(c => c.Kind == ConstraintKind.Check);
    var views = metadata.GetViews().Count;
    var script = metadata.GetCreateTableScript("notes") ?? string.Empty;
    var indexes = second.ExecuteQuery("SELECT index_name, index_type FROM information_schema.indexes WHERE table_name = 'notes' AND index_name = 'idx_notes_body'");

    var insertRejected = false;
    try
    {
        await second.ExecuteSQLAsync("INSERT INTO notes (id, body, lo, hi) VALUES (2, '', 1, 2)");
    }
    catch (Exception)
    {
        insertRejected = true;
    }

    await second.ExecuteSQLAsync("EXEC bump @id=1");
    await second.ExecuteSQLAsync("EXEC bump_all");

    // The user store (users.json / sys:users) and the two unique constraints are new to 2.3.8 and both go through the
    // source-generated JSON and the unique-key sets, so the AOT probe has to walk them too.
    var duplicateBodyRejected = false;
    try
    {
        await second.ExecuteSQLAsync("INSERT INTO notes (id, body, lo, hi) VALUES (3, 'hello', 9, 9)");
    }
    catch (Exception)
    {
        duplicateBodyRejected = true;
    }

    var duplicateUniqueIndexRejected = false;
    try
    {
        await second.ExecuteSQLAsync("INSERT INTO notes (id, body, lo, hi) VALUES (4, 'other', 2, 9)");
    }
    catch (Exception)
    {
        duplicateUniqueIndexRejected = true;
    }

    var loginWorks = second.Login("aot", "secret");
    var rows = second.ExecuteQuery("SELECT id, body, lo, hi FROM notes_view");
    var direct = second.ExecuteQuery("SELECT id, lo, hi FROM notes");
    Console.WriteLine($"[{label}] rows via view   : {string.Join(" | ", rows.Select(row => string.Join(",", row.Values)))}");
    Console.WriteLine($"[{label}] rows direct      : {string.Join(" | ", direct.Select(row => string.Join(",", row.Values)))}");

    Check($"[{label}] 2 CHECK constraints after reopen", checks == 2);
    Check($"[{label}] view after reopen", views == 1);
    Check($"[{label}] create-table script round-trips the checks", script.Contains("CHECK (length(body) > 0)") && script.Contains("CHECK (lo <= hi)"));
    Check($"[{label}] violating insert rejected", insertRejected);
    Check($"[{label}] declared index reported after reopen", indexes.Count == 1 && Convert.ToString(indexes[0]["index_type"]) == "HASH");
    Check($"[{label}] parameterless procedure executes after reopen", Convert.ToInt64(direct.Single()["hi"]) == 12);
    Check($"[{label}] parameterised procedure executes after reopen", Convert.ToInt64(direct.Single()["lo"]) == 2);
    Check($"[{label}] column UNIQUE constraint enforced after reopen", duplicateBodyRejected);
    Check($"[{label}] declared UNIQUE index enforced after reopen", duplicateUniqueIndexRejected);
    Check($"[{label}] user store readable after reopen", loginWorks);
    (second as IDisposable)?.Dispose();
}

// The query-plan contract is serialized through the source-generated metadata too: with the reflection resolver
// unavailable, a plain JsonSerializer.Serialize(object) call raises IL2026/IL3050 at publish time and fails here at run time.
var planJson = SharpCoreDB.Services.QueryPlanExplainer.Explain("SELECT id FROM notes").ToJson();
Check("[aot] query-plan JSON comes from the source-generated metadata", planJson.Contains("\"Operator\":\"Project\"", StringComparison.Ordinal));

Console.WriteLine(failures == 0 ? "PASS: catalog, user store and query plan survive native AOT" : $"FAIL: {failures} check(s) failed");
return failures == 0 ? 0 : 1;

void Check(string what, bool ok)
{
    if (!ok)
    {
        failures++;
    }

    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {what}");
}

