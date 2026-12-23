namespace SharpCoreDB.EntityFrameworkCore.Tests.Computed;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SharpCoreDB.EntityFrameworkCore;
using System.Data.Common;
using System.Globalization;

/// <summary>
/// The engine refuses an INSERT that names a computed column (<c>GENERATED ALWAYS AS (expr)</c>) and an UPDATE that
/// assigns one, as SQLite does. SaveChanges must keep working on a table with one: the provider leaves the computed
/// column out of the statements it writes — whether the property is mapped as computed
/// (<c>HasComputedColumnSql</c>) or as a plain property — and the database computes the value.
/// </summary>
public sealed class GeneratedColumnSaveChangesTests : IDisposable
{
    private const string ItemsDdl =
        "CREATE TABLE GenItems (Id INTEGER PRIMARY KEY, Qty INTEGER, Price DECIMAL, " +
        "Total DECIMAL GENERATED ALWAYS AS (Qty * Price) STORED, Doubled INTEGER AS (Qty * 2) VIRTUAL)";

    private readonly string _dbPath =
        Path.Combine(Path.GetTempPath(), $"scdb-generated-{Guid.NewGuid():N}.scdb");

    public void Dispose()
    {
        try
        {
            if (File.Exists(_dbPath))
            {
                File.Delete(_dbPath);
            }
        }
        catch (IOException)
        {
            // cleanup best-effort
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SaveChanges_OnATableWithComputedColumns_LeavesThemToTheDatabase(bool mappedAsComputed)
    {
        using (var setup = CreateContext(mappedAsComputed))
        {
            using var create = OpenCommand(setup, ItemsDdl);
            create.ExecuteNonQuery();
        }

        using (var context = CreateContext(mappedAsComputed))
        {
            context.Items.Add(new GenItem { Id = 1, Qty = 3, Price = 2.5m, Total = 99m, Doubled = 99 });
            await context.SaveChangesAsync();
        }

        Assert.Equal("3|2.5|7.5|6", ReadRow(mappedAsComputed));

        using (var context = CreateContext(mappedAsComputed))
        {
            var item = await context.Items.SingleAsync(i => i.Id == 1);
            item.Qty = 10;
            item.Total = 1m;
            await context.SaveChangesAsync();
        }

        Assert.Equal("10|2.5|25|20", ReadRow(mappedAsComputed));
    }

    private GeneratedDbContext CreateContext(bool mappedAsComputed) => new(
        new DbContextOptionsBuilder<GeneratedDbContext>()
            .UseSharpCoreDB($"Data Source={_dbPath};Password=GeneratedPassword123;Cache=Shared")
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options,
        mappedAsComputed);

    private string ReadRow(bool mappedAsComputed)
    {
        using var context = CreateContext(mappedAsComputed);
        using var command = OpenCommand(context, "SELECT Qty, Price, Total, Doubled FROM GenItems WHERE Id = 1");
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        return string.Join(
            '|',
            Enumerable.Range(0, 4).Select(i => Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture)));
    }

    private static DbCommand OpenCommand(DbContext context, string sql)
    {
        context.Database.OpenConnection();
        var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        return command;
    }
}

public sealed class GenItem
{
    public int Id { get; set; }

    public int Qty { get; set; }

    public decimal Price { get; set; }

    public decimal Total { get; set; }

    public int Doubled { get; set; }
}

internal sealed class GeneratedDbContext(DbContextOptions<GeneratedDbContext> options, bool mappedAsComputed) : DbContext(options)
{
    public DbSet<GenItem> Items => Set<GenItem>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<GenItem>(builder =>
        {
            builder.ToTable("GenItems");
            builder.HasKey(i => i.Id);
            builder.Property(i => i.Id).ValueGeneratedNever();
            if (mappedAsComputed)
            {
                builder.Property(i => i.Total).HasComputedColumnSql("Qty * Price", stored: true);
                builder.Property(i => i.Doubled).HasComputedColumnSql("Qty * 2", stored: false);
            }
        });
    }
}
