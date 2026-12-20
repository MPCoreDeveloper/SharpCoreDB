namespace SharpCoreDB.EntityFrameworkCore.Tests.Temporal;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SharpCoreDB.EntityFrameworkCore;
using System.Data.Common;

/// <summary>
/// Issue #802: EF Core temporal period mappings on the SharpCoreDB provider — <c>HasPeriodStart()</c> /
/// <c>HasPeriodEnd()</c> map regular CLR properties to database-generated, read-only period columns; INSERT stamps the
/// open period, UPDATE/DELETE close the previous version into the <c>&lt;table&gt;_History</c> table, and
/// <c>TemporalAll()</c> / <c>TemporalAsOf(…)</c> read the history.
/// </summary>
public sealed class TemporalPeriodMappingTests : IDisposable
{
    private readonly string _dbPath =
        Path.Combine(Path.GetTempPath(), $"scdb-temporal-{Guid.NewGuid():N}.scdb");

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

    private TemporalDbContext CreateContext() => new(CreateOptions());

    private InvalidTemporalDbContext CreateInvalidContext() => new(CreateInvalidOptions());

    private DbContextOptions<TemporalDbContext> CreateOptions() =>
        new DbContextOptionsBuilder<TemporalDbContext>()
            .UseSharpCoreDB($"Data Source={_dbPath};Password=TemporalPassword123;Cache=Shared")
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;

    private DbContextOptions<InvalidTemporalDbContext> CreateInvalidOptions() =>
        new DbContextOptionsBuilder<InvalidTemporalDbContext>()
            .UseSharpCoreDB($"Data Source={_dbPath};Password=TemporalPassword123;Cache=Shared")
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options;

    [Fact]
    public async Task Insert_StampsDatabaseGeneratedPeriod()
    {
        using var context = CreateContext();
        await context.Database.EnsureCreatedAsync();

        var product = new Product { Id = 1, Name = "Laptop", Price = 10m };
        context.Products.Add(product);
        await context.SaveChangesAsync();

        // A fresh context reads the database-generated period columns back into the regular CLR properties.
        using (var verify = CreateContext())
        {
            var reloaded = await verify.Products.SingleAsync(p => p.Id == 1);
            Assert.True(reloaded.PeriodStart.Year >= 2020, $"PeriodStart was not populated: {reloaded.PeriodStart:O}");
            Assert.Equal(9999, reloaded.PeriodEnd.Year);
        }

        using var reader = OpenHistoryReader(context, "SELECT PeriodStart, PeriodEnd FROM Products WHERE Id = 1");
        Assert.True(await reader.ReadAsync());
        var storedStart = DateTime.Parse(reader.GetString(0), null, System.Globalization.DateTimeStyles.RoundtripKind);
        var storedEnd = DateTime.Parse(reader.GetString(1), null, System.Globalization.DateTimeStyles.RoundtripKind);
        Assert.True(storedStart.Year >= 2020);
        Assert.Equal(9999, storedEnd.Year);
    }

    [Fact]
    public async Task Update_ClosesOldVersionIntoHistoryTable()
    {
        using var context = CreateContext();
        await context.Database.EnsureCreatedAsync();

        context.Products.Add(new Product { Id = 1, Name = "Laptop", Price = 10m });
        await context.SaveChangesAsync();

        var product = await context.Products.SingleAsync(p => p.Id == 1);
        product.Price = 20m;
        await context.SaveChangesAsync();

        using (var main = OpenHistoryReader(context, "SELECT Price FROM Products WHERE Id = 1"))
        {
            Assert.True(await main.ReadAsync());
            Assert.Equal("20", main.GetValue(0)?.ToString());
        }

        using (var history = OpenHistoryReader(context, "SELECT Price FROM Products_History WHERE Id = 1"))
        {
            Assert.True(await history.ReadAsync());
            Assert.Equal("10", history.GetValue(0)?.ToString());
            Assert.False(await history.ReadAsync());
        }
    }

    [Fact]
    public async Task Delete_ClosesCurrentVersionIntoHistoryTable()
    {
        using var context = CreateContext();
        await context.Database.EnsureCreatedAsync();

        context.Products.Add(new Product { Id = 1, Name = "Laptop", Price = 10m });
        await context.SaveChangesAsync();

        var product = await context.Products.SingleAsync(p => p.Id == 1);
        context.Products.Remove(product);
        await context.SaveChangesAsync();

        using (var main = OpenHistoryReader(context, "SELECT COUNT(*) FROM Products"))
        {
            Assert.True(await main.ReadAsync());
            Assert.Equal("0", main.GetValue(0)?.ToString());
        }

        using (var history = OpenHistoryReader(context, "SELECT COUNT(*) FROM Products_History WHERE Id = 1"))
        {
            Assert.True(await history.ReadAsync());
            Assert.Equal("1", history.GetValue(0)?.ToString());
        }
    }

    [Fact]
    public async Task TemporalAll_ReturnsCurrentAndHistoricalRows()
    {
        using var context = CreateContext();
        await context.Database.EnsureCreatedAsync();

        var product = new Product { Id = 1, Name = "Laptop", Price = 10m };
        context.Products.Add(product);
        await context.SaveChangesAsync();

        product.Price = 20m;
        await context.SaveChangesAsync();

        using var reader = CreateContext();
        var all = await reader.Products.TemporalAll().AsNoTracking().ToListAsync();
        Assert.Equal(2, all.Count);
        Assert.Contains(all, p => p.Price == 10m && p.PeriodEnd < DateTime.MaxValue);
        Assert.Single(all, p => p.Price == 20m);
        Assert.All(all, p => Assert.True(p.PeriodStart <= p.PeriodEnd));
    }

    [Fact]
    public async Task TemporalAsOf_ReturnsTheVersionValidAtThePointInTime()
    {
        using var context = CreateContext();
        await context.Database.EnsureCreatedAsync();

        var product = new Product { Id = 1, Name = "Laptop", Price = 10m };
        context.Products.Add(product);
        await context.SaveChangesAsync();

        var pointInTime = DateTime.UtcNow;
        await Task.Delay(25);
        product.Price = 20m;
        await context.SaveChangesAsync();

        using var reader = CreateContext();
        var atPoint = await reader.Products.TemporalAsOf(pointInTime).AsNoTracking().SingleAsync();
        Assert.Equal(10m, atPoint.Price);
        Assert.True(atPoint.PeriodStart <= pointInTime);
        Assert.True(atPoint.PeriodEnd > pointInTime);

        using var currentReader = CreateContext();
        var current = await currentReader.Products.TemporalAsOf(DateTime.UtcNow).AsNoTracking().SingleAsync();
        Assert.Equal(20m, current.Price);
    }

    [Fact]
    public void PeriodMapping_WithoutEndPeriod_IsRejected()
    {
        using var context = CreateInvalidContext();
        var error = Assert.Throws<InvalidOperationException>(() => context.Model);
        Assert.Contains("HasPeriodEnd", error.Message, StringComparison.Ordinal);
    }

    private static DbDataReader OpenHistoryReader(DbContext context, string sql)
    {
        context.Database.OpenConnection();
        var command = context.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        return command.ExecuteReader(System.Data.CommandBehavior.CloseConnection);
    }
}

public sealed class Product
{
    public int Id { get; set; }

    public string Name { get; set; } = string.Empty;

    public decimal Price { get; set; }

    public DateTime PeriodStart { get; set; }

    public DateTime PeriodEnd { get; set; }
}

internal sealed class TemporalDbContext(DbContextOptions<TemporalDbContext> options) : DbContext(options)
{
    public DbSet<Product> Products => Set<Product>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Product>(builder =>
        {
            builder.HasKey(p => p.Id);
            builder.Property(p => p.Id).ValueGeneratedNever();
            builder.Property(p => p.PeriodStart).HasPeriodStart();
            builder.Property(p => p.PeriodEnd).HasPeriodEnd();
        });
    }
}

internal sealed class InvalidTemporalDbContext(DbContextOptions<InvalidTemporalDbContext> options) : DbContext(options)
{
    public DbSet<HalfPeriodEntity> HalfPeriodEntities => Set<HalfPeriodEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<HalfPeriodEntity>(builder =>
        {
            builder.HasKey(p => p.Id);
            builder.Property(p => p.Id).ValueGeneratedNever();
            builder.Property(p => p.PeriodStart).HasPeriodStart();
        });
    }
}

public sealed class HalfPeriodEntity
{
    public int Id { get; set; }

    public DateTime PeriodStart { get; set; }
}
