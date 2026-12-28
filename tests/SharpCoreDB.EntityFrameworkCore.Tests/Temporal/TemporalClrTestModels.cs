namespace SharpCoreDB.EntityFrameworkCore.Tests.Temporal;

using Microsoft.EntityFrameworkCore;

/// <summary>
/// The temporal entity of issue #947: the period columns are regular CLR properties configured through the EF Core 11
/// temporal builder (<c>ToTable("Employees", b =&gt; b.IsTemporal(…))</c>), hidden by default.
/// </summary>
public sealed class TemporalEmployee
{
    /// <summary>Gets or sets the primary key.</summary>
    public int Id { get; set; }

    /// <summary>Gets or sets the name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the salary.</summary>
    public decimal Salary { get; set; }

    /// <summary>Gets or sets the period start (database-generated, read-only).</summary>
    public DateTime PeriodStart { get; set; }

    /// <summary>Gets or sets the period end (database-generated, read-only).</summary>
    public DateTime PeriodEnd { get; set; }
}

/// <summary>
/// The issue #947 entity whose period columns are made visible with <c>IsHidden(false)</c>.
/// </summary>
public sealed class VisibleTemporalEmployee
{
    /// <summary>Gets or sets the primary key.</summary>
    public int Id { get; set; }

    /// <summary>Gets or sets the name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the period start.</summary>
    public DateTime PeriodStart { get; set; }

    /// <summary>Gets or sets the period end.</summary>
    public DateTime PeriodEnd { get; set; }
}

/// <summary>
/// The issue #802-shape temporal entity: its period columns are mapped with the <c>PropertyBuilder</c> chain.
/// </summary>
public sealed class TemporalProduct
{
    /// <summary>Gets or sets the primary key.</summary>
    public int Id { get; set; }

    /// <summary>Gets or sets the name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the period start.</summary>
    public DateTime PeriodStart { get; set; }

    /// <summary>Gets or sets the period end.</summary>
    public DateTime PeriodEnd { get; set; }
}

/// <summary>
/// A temporal entity that maps only the period start — the guard of issue #947 keeps the clear error.
/// </summary>
public sealed class HalfTemporalClrEntity
{
    /// <summary>Gets or sets the primary key.</summary>
    public int Id { get; set; }

    /// <summary>Gets or sets the period start.</summary>
    public DateTime PeriodStart { get; set; }
}

/// <summary>
/// The EF Core 11-shaped temporal context of issue #947: <c>ToTable(name, b =&gt; b.IsTemporal(t =&gt; …))</c> with
/// the lambda <c>HasPeriodStart</c>/<c>HasPeriodEnd</c>, hidden by default for <see cref="TemporalEmployee"/> and
/// <c>IsHidden(false)</c> for <see cref="VisibleTemporalEmployee"/>.
/// </summary>
internal sealed class TemporalClrDbContext(DbContextOptions<TemporalClrDbContext> options) : DbContext(options)
{
    /// <summary>Gets the hidden-period employees.</summary>
    public DbSet<TemporalEmployee> Employees => Set<TemporalEmployee>();

    /// <summary>Gets the visible-period employees.</summary>
    public DbSet<VisibleTemporalEmployee> VisibleEmployees => Set<VisibleTemporalEmployee>();

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var hidden = modelBuilder.Entity<TemporalEmployee>();
        hidden.HasKey(e => e.Id);
        hidden.Property(e => e.Id).ValueGeneratedNever();
        hidden.ToTable("Employees", table => table.IsTemporal(temporal =>
        {
            temporal.HasPeriodStart(e => e.PeriodStart);
            temporal.HasPeriodEnd(e => e.PeriodEnd);
        }));

        var visible = modelBuilder.Entity<VisibleTemporalEmployee>();
        visible.HasKey(e => e.Id);
        visible.Property(e => e.Id).ValueGeneratedNever();
        visible.ToTable("VisibleEmployees", table => table.IsTemporal(temporal =>
        {
            temporal.HasPeriodStart(e => e.PeriodStart).IsHidden(false);
            temporal.HasPeriodEnd(e => e.PeriodEnd).IsHidden(false);
        }));
    }
}

/// <summary>
/// The issue #802-shaped context: the period columns are mapped with the chained
/// <c>Property(e =&gt; …).HasPeriodStart()</c> form and stay visible.
/// </summary>
internal sealed class TemporalChainDbContext(DbContextOptions<TemporalChainDbContext> options) : DbContext(options)
{
    /// <summary>Gets the temporal products.</summary>
    public DbSet<TemporalProduct> Products => Set<TemporalProduct>();

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TemporalProduct>(builder =>
        {
            builder.HasKey(p => p.Id);
            builder.Property(p => p.Id).ValueGeneratedNever();
            builder.Property(p => p.PeriodStart).HasPeriodStart();
            builder.Property(p => p.PeriodEnd).HasPeriodEnd();
        });
    }
}

/// <summary>
/// A temporal entity that maps only its period start through the EF Core 11 temporal builder.
/// </summary>
internal sealed class TemporalHalfClrDbContext(DbContextOptions<TemporalHalfClrDbContext> options) : DbContext(options)
{
    /// <summary>Gets the half-mapped temporal entities.</summary>
    public DbSet<HalfTemporalClrEntity> Halves => Set<HalfTemporalClrEntity>();

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var half = modelBuilder.Entity<HalfTemporalClrEntity>();
        half.HasKey(e => e.Id);
        half.Property(e => e.Id).ValueGeneratedNever();
        half.ToTable("Halves", table => table.IsTemporal(temporal =>
        {
            temporal.HasPeriodStart(e => e.PeriodStart);
        }));
    }
}
