// Spec 019 T022 (#1135): profiles the provider write paths (ADO.NET raw/prepared/batch, EF Core
// SaveChanges, linq2db per-row/BulkCopy) on one encrypted schema. Results are archived as JSON under
// results/ so the T022 report row is reproducible. Ratios are only meaningful within one run.

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.Mapping;
using Microsoft.EntityFrameworkCore;
using SharpCoreDB.Benchmarks.ProviderPaths;
using SharpCoreDB.Data.Provider;
using SharpCoreDB.EntityFrameworkCore;
using SharpCoreDB.Functional.Linq2DB;

int rows = 500;
int reps = 5;
string? outputPath = null;
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--rows" && i + 1 < args.Length) rows = int.Parse(args[++i], CultureInfo.InvariantCulture);
    else if (args[i] == "--reps" && i + 1 < args.Length) reps = int.Parse(args[++i], CultureInfo.InvariantCulture);
    else if (args[i] == "--out" && i + 1 < args.Length) outputPath = args[++i];
}

string baseDir = Environment.GetEnvironmentVariable("SHARPCOREDB_BENCH_TEMP") ?? Path.GetTempPath();
Directory.CreateDirectory(baseDir);
string runDir = Path.Combine(baseDir, "t022-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(runDir);

var results = new Dictionary<string, Dictionary<string, List<double>>>();
void Record(string arm, string metric, double opsPerSec)
{
    if (!results.TryGetValue(arm, out var metrics)) results[arm] = metrics = new();
    if (!metrics.TryGetValue(metric, out var values)) metrics[metric] = values = new();
    values.Add(opsPerSec);
}

string benchCredential = Environment.GetEnvironmentVariable("SHARPCOREDB_BENCH_CREDENTIAL")
    ?? Guid.NewGuid().ToString("N");
string NewConnectionString(string tag) =>
    $"Data Source={Path.Combine(runDir, tag + ".scdb")};Password={benchCredential};Cache=Shared";

static void CreateSchema(string cs)
{
    using var conn = new SharpCoreDBConnection(cs);
    conn.Open();
    using var cmd = conn.CreateCommand();
    cmd.CommandText = "CREATE TABLE prov_items (id INTEGER PRIMARY KEY, name TEXT NOT NULL, value REAL NOT NULL, group_id INTEGER NOT NULL)";
    cmd.ExecuteNonQuery();
}

static string Name(int i) => "item_" + i.ToString(CultureInfo.InvariantCulture);
static double Val(int i) => i * 1.5;

// Warm up JIT/paths once per process without recording.
if (reps > 0)
{
    RunWarmup(NewConnectionString("warmup"), 10);
}

for (int rep = 1; rep <= reps; rep++)
{
    // ADO.NET raw literal SQL per row (one MVCC transaction, one flush at commit).
    {
        string cs = NewConnectionString($"ado_lit_{rep}");
        var sw = Stopwatch.StartNew();
        RunAdoLiteral(cs, rows, seed: false);
        sw.Stop();
        Record("ado-literal", "InsertOpsPerSec", rows / sw.Elapsed.TotalSeconds);
    }

    // ADO.NET parameterised SQL per row (reused command + reused parameters).
    {
        string cs = NewConnectionString($"ado_par_{rep}");
        var sw = Stopwatch.StartNew();
        RunAdoParameterized(cs, rows, seed: false);
        sw.Stop();
        Record("ado-parameterized", "InsertOpsPerSec", rows / sw.Elapsed.TotalSeconds);
    }

    // ADO.NET raw literal UPDATE per row, then DELETE per row, then prepared batch arms.
    {
        string cs = NewConnectionString($"ado_upd_{rep}");
        RunAdoLiteral(cs, rows, seed: false);
        var sw = Stopwatch.StartNew();
        RunAdoLiteralUpdate(cs, rows);
        sw.Stop();
        Record("ado-literal", "UpdateOpsPerSec", rows / sw.Elapsed.TotalSeconds);

        sw.Restart();
        RunAdoLiteralDelete(cs, rows);
        sw.Stop();
        Record("ado-literal", "DeleteOpsPerSec", rows / sw.Elapsed.TotalSeconds);
    }
    {
        string cs = NewConnectionString($"ado_prep_{rep}");
        RunAdoLiteral(cs, rows, seed: false);
        var sets = Enumerable.Range(1, rows).Select(i => new Dictionary<string, object?>
        {
            ["@value"] = Val(i) + 1,
            ["@id"] = i,
        }).ToList();
        using var conn = new SharpCoreDBConnection(cs);
        conn.Open();
        var sw = Stopwatch.StartNew();
        conn.ExecuteBatchPrepared("UPDATE prov_items SET value = @value WHERE id = @id", sets);
        sw.Stop();
        Record("ado-batch-prepared", "UpdateOpsPerSec", rows / sw.Elapsed.TotalSeconds);

        var deletes = Enumerable.Range(1, rows).Select(i => new Dictionary<string, object?> { ["@id"] = i }).ToList();
        sw.Restart();
        conn.ExecuteBatchPrepared("DELETE FROM prov_items WHERE id = @id", deletes);
        sw.Stop();
        Record("ado-batch-prepared", "DeleteOpsPerSec", rows / sw.Elapsed.TotalSeconds);
    }

    // EF Core SaveChanges (Added/Modified/Deleted tracked entries, one SaveChanges per phase).
    {
        string cs = NewConnectionString($"ef_{rep}");
        var sw = Stopwatch.StartNew();
        EfInsert(cs, rows);
        sw.Stop();
        Record("ef-savechanges", "InsertOpsPerSec", rows / sw.Elapsed.TotalSeconds);

        sw.Restart();
        EfUpdate(cs, rows);
        sw.Stop();
        Record("ef-savechanges", "UpdateOpsPerSec", rows / sw.Elapsed.TotalSeconds);

        sw.Restart();
        EfDelete(cs, rows);
        sw.Stop();
        Record("ef-savechanges", "DeleteOpsPerSec", rows / sw.Elapsed.TotalSeconds);
    }

    // linq2db per-row Insert (one transaction) versus multiple-row BulkCopy.
    {
        string cs = NewConnectionString($"l2db_row_{rep}");
        CreateSchema(cs);
        var sw = Stopwatch.StartNew();
        using (var lc = new SharpCoreDBDataConnection(cs))
        {
            using var tx = lc.BeginTransaction();
            for (int i = 1; i <= rows; i++)
            {
                lc.Insert(new L2Item { Id = i, Name = Name(i), Value = Val(i), GroupId = i % 10 });
            }
            tx.Commit();
        }
        sw.Stop();
        Record("linq2db-per-row", "InsertOpsPerSec", rows / sw.Elapsed.TotalSeconds);
    }
    {
        string cs = NewConnectionString($"l2db_bulk_{rep}");
        CreateSchema(cs);
        var items = Enumerable.Range(1, rows)
            .Select(i => new L2Item { Id = i, Name = Name(i), Value = Val(i), GroupId = i % 10 })
            .ToList();
        var sw = Stopwatch.StartNew();
        using (var lc = new SharpCoreDBDataConnection(cs))
        {
            lc.BulkCopy(new BulkCopyOptions { BulkCopyType = BulkCopyType.MultipleRows, MaxBatchSize = rows }, items);
        }
        sw.Stop();
        Record("linq2db-bulkcopy-multirow", "InsertOpsPerSec", rows / sw.Elapsed.TotalSeconds);
    }

    Console.WriteLine($"rep {rep}/{reps} done");
}

try { Directory.Delete(runDir, true); } catch { /* best effort */ }

var summary = new Dictionary<string, object>();
foreach (var (arm, metrics) in results)
{
    var armSummary = new Dictionary<string, object>();
    foreach (var (metric, values) in metrics)
    {
        var sorted = values.OrderBy(v => v).ToList();
        armSummary[metric] = new Dictionary<string, object>
        {
            ["Median"] = sorted[sorted.Count / 2],
            ["Min"] = sorted[0],
            ["Max"] = sorted[^1],
            ["PerRep"] = values,
        };
    }
    summary[arm] = armSummary;
}

var payload = new Dictionary<string, object>
{
    ["Rows"] = rows,
    ["Reps"] = reps,
    ["Environment"] = new Dictionary<string, object>
    {
        ["Machine"] = Environment.MachineName,
        ["OS"] = Environment.OSVersion.ToString(),
        ["Processors"] = Environment.ProcessorCount,
        ["Runtime"] = Environment.Version.ToString(),
        ["Architecture"] = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
        ["TimestampUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
    },
    ["Arms"] = summary,
};

string resultsDir = Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "results");
Directory.CreateDirectory(resultsDir);
outputPath ??= Path.Combine(resultsDir, $"provider_paths_{DateTime.Now:yyyyMMdd_HHmmss}.json");
string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
File.WriteAllText(outputPath, json);

Console.WriteLine();
foreach (var (arm, metrics) in results)
{
    foreach (var (metric, values) in metrics)
    {
        var sorted = values.OrderBy(v => v).ToList();
        Console.WriteLine($"{arm,-28} {metric,-18} median {sorted[sorted.Count / 2],10:N0}  [{sorted[0]:N0} .. {sorted[^1]:N0}]");
    }
}
Console.WriteLine($"\nResults saved to: {outputPath}");

static void RunWarmup(string cs, int rows)
{
    RunAdoLiteral(cs, rows, seed: false);
    RunAdoParameterized(NewConnectionStringStatic(cs, "w_par"), rows, seed: false);
    string upd = NewConnectionStringStatic(cs, "w_upd");
    RunAdoLiteral(upd, rows, seed: false);
    RunAdoLiteralUpdate(upd, rows);
    RunAdoLiteralDelete(upd, rows);
    string prep = NewConnectionStringStatic(cs, "w_prep");
    RunAdoLiteral(prep, rows, seed: false);
    using (var conn = new SharpCoreDBConnection(prep))
    {
        conn.Open();
        var sets = Enumerable.Range(1, rows).Select(i => new Dictionary<string, object?> { ["@value"] = Val(i) + 1, ["@id"] = i }).ToList();
        conn.ExecuteBatchPrepared("UPDATE prov_items SET value = @value WHERE id = @id", sets);
        var dels = Enumerable.Range(1, rows).Select(i => new Dictionary<string, object?> { ["@id"] = i }).ToList();
        conn.ExecuteBatchPrepared("DELETE FROM prov_items WHERE id = @id", dels);
    }
    string ef = NewConnectionStringStatic(cs, "w_ef");
    EfInsert(ef, rows);
    EfUpdate(ef, rows);
    EfDelete(ef, rows);
    string lr = NewConnectionStringStatic(cs, "w_lrow");
    CreateSchema(lr);
    using (var lc = new SharpCoreDBDataConnection(lr))
    {
        using var tx = lc.BeginTransaction();
        for (int i = 1; i <= rows; i++)
            lc.Insert(new L2Item { Id = i, Name = Name(i), Value = Val(i), GroupId = i % 10 });
        tx.Commit();
    }
    string lb = NewConnectionStringStatic(cs, "w_lbulk");
    CreateSchema(lb);
    var items = Enumerable.Range(1, rows).Select(i => new L2Item { Id = i, Name = Name(i), Value = Val(i), GroupId = i % 10 }).ToList();
    using (var lc = new SharpCoreDBDataConnection(lb))
    {
        lc.BulkCopy(new BulkCopyOptions { BulkCopyType = BulkCopyType.MultipleRows, MaxBatchSize = rows }, items);
    }
}

static string NewConnectionStringStatic(string referenceCs, string tag)
{
    string[] parts = referenceCs.Split(';');
    string dataSource = parts[0]["Data Source=".Length..];
    string credential = parts.First(part => part.StartsWith("Password=", StringComparison.OrdinalIgnoreCase))["Password=".Length..];
    string dir = Path.GetDirectoryName(dataSource)!;
    return $"Data Source={Path.Combine(dir, tag + ".scdb")};Password={credential};Cache=Shared";
}

static void RunAdoLiteral(string cs, int rows, bool seed)
{
    CreateSchema(cs);
    using var conn = new SharpCoreDBConnection(cs);
    conn.Open();
    using var tx = conn.BeginTransaction();
    using var cmd = conn.CreateCommand();
    cmd.Transaction = tx;
    for (int i = 1; i <= rows; i++)
    {
        cmd.CommandText = $"INSERT INTO prov_items (id, name, value, group_id) VALUES ({i}, '{Name(i)}', {Val(i).ToString(CultureInfo.InvariantCulture)}, {i % 10})";
        cmd.ExecuteNonQuery();
    }
    tx.Commit();
}

static void RunAdoParameterized(string cs, int rows, bool seed)
{
    CreateSchema(cs);
    using var conn = new SharpCoreDBConnection(cs);
    conn.Open();
    using var tx = conn.BeginTransaction();
    using var cmd = conn.CreateCommand();
    cmd.Transaction = tx;
    cmd.CommandText = "INSERT INTO prov_items (id, name, value, group_id) VALUES (@id, @name, @value, @group_id)";
    var pId = cmd.CreateParameter(); pId.ParameterName = "@id"; cmd.Parameters.Add(pId);
    var pName = cmd.CreateParameter(); pName.ParameterName = "@name"; cmd.Parameters.Add(pName);
    var pValue = cmd.CreateParameter(); pValue.ParameterName = "@value"; cmd.Parameters.Add(pValue);
    var pGroup = cmd.CreateParameter(); pGroup.ParameterName = "@group_id"; cmd.Parameters.Add(pGroup);
    for (int i = 1; i <= rows; i++)
    {
        pId.Value = i;
        pName.Value = Name(i);
        pValue.Value = Val(i);
        pGroup.Value = i % 10;
        cmd.ExecuteNonQuery();
    }
    tx.Commit();
}

static void RunAdoLiteralUpdate(string cs, int rows)
{
    using var conn = new SharpCoreDBConnection(cs);
    conn.Open();
    using var tx = conn.BeginTransaction();
    using var cmd = conn.CreateCommand();
    cmd.Transaction = tx;
    for (int i = 1; i <= rows; i++)
    {
        cmd.CommandText = $"UPDATE prov_items SET value = {(Val(i) + 1).ToString(CultureInfo.InvariantCulture)} WHERE id = {i}";
        cmd.ExecuteNonQuery();
    }
    tx.Commit();
}

static void RunAdoLiteralDelete(string cs, int rows)
{
    using var conn = new SharpCoreDBConnection(cs);
    conn.Open();
    using var tx = conn.BeginTransaction();
    using var cmd = conn.CreateCommand();
    cmd.Transaction = tx;
    for (int i = 1; i <= rows; i++)
    {
        cmd.CommandText = $"DELETE FROM prov_items WHERE id = {i}";
        cmd.ExecuteNonQuery();
    }
    tx.Commit();
}

static BenchContext NewContext(string cs) => new(
    new DbContextOptionsBuilder<BenchContext>()
        .UseSharpCoreDB(cs)
        .Options);

static void EfInsert(string cs, int rows)
{
    CreateSchema(cs);
    using var ctx = NewContext(cs);
    for (int i = 1; i <= rows; i++)
    {
        ctx.Items.Add(new ProvItem { Id = i, Name = Name(i), Value = Val(i), GroupId = i % 10 });
    }
    ctx.SaveChanges();
}

static void EfUpdate(string cs, int rows)
{
    using var ctx = NewContext(cs);
    var items = ctx.Items.OrderBy(x => x.Id).ToList();
    if (items.Count != rows) throw new InvalidOperationException($"Expected {rows} rows, found {items.Count}");
    foreach (var item in items)
    {
        item.Value += 1;
    }
    ctx.SaveChanges();
}

static void EfDelete(string cs, int rows)
{
    using var ctx = NewContext(cs);
    var items = ctx.Items.OrderBy(x => x.Id).ToList();
    if (items.Count != rows) throw new InvalidOperationException($"Expected {rows} rows, found {items.Count}");
    ctx.Items.RemoveRange(items);
    ctx.SaveChanges();
}

namespace SharpCoreDB.Benchmarks.ProviderPaths
{
    public sealed class ProvItem
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public double Value { get; set; }
        public int GroupId { get; set; }
    }

    public sealed class BenchContext(DbContextOptions<BenchContext> options) : DbContext(options)
    {
        public DbSet<ProvItem> Items => Set<ProvItem>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var entity = modelBuilder.Entity<ProvItem>();
            entity.ToTable("prov_items");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            entity.Property(x => x.Name).HasColumnName("name");
            entity.Property(x => x.Value).HasColumnName("value");
            entity.Property(x => x.GroupId).HasColumnName("group_id");
        }
    }

    [LinqToDB.Mapping.Table("prov_items")]
    public sealed class L2Item
    {
        [LinqToDB.Mapping.Column("id"), LinqToDB.Mapping.PrimaryKey]
        public int Id { get; set; }

        [LinqToDB.Mapping.Column("name"), LinqToDB.Mapping.NotNull]
        public string Name { get; set; } = string.Empty;

        [LinqToDB.Mapping.Column("value")]
        public double Value { get; set; }

        [LinqToDB.Mapping.Column("group_id")]
        public int GroupId { get; set; }
    }
}
