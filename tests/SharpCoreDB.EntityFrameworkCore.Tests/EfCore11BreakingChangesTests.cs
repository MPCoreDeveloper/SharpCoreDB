// <copyright file="EfCore11BreakingChangesTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore.Tests;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;
using SharpCoreDB.EntityFrameworkCore;

/// <summary>
/// Issue #1079 (spec 014 T008 and T007): the seven EF Core 11 breaking changes the matrix
/// (<c>specs/014-efcore-11-features/contracts/efcore-11-matrix.md</c>) listed as <c>audit</c>, each pinned or recorded
/// with the reason it cannot be pinned yet — plus the <c>EF1004</c> analyzer note of T007.
/// </summary>
public sealed class EfCore11BreakingChangesTests : IDisposable
{
    private readonly string _root;

    public EfCore11BreakingChangesTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"scdb-ef11bc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
        catch
        {
            // cleanup best-effort
        }
    }

    private string NewPath(string name) => Path.Combine(_root, $"{name}_{Guid.NewGuid():N}");

    private static DbContextOptions<TContext> Options<TContext>(
        string path,
        Action<DbContextOptionsBuilder>? configure = null)
        where TContext : DbContext
    {
        var builder = new DbContextOptionsBuilder<TContext>()
            .UseSharpCoreDB($"Data Source={path};Password=Breaking123;Cache=Shared")
            // A suite this size creates more than twenty internal service providers; the warning is EF's.
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
        configure?.Invoke(builder);
        return builder.Options;
    }

    /// <summary>
    /// Breaking change 1 of 7: "EF Core now throws by default when no migrations are found"
    /// (https://github.com/dotnet/efcore/issues/35218). EF Core 11.0.1 defines the event at <c>LogLevel.Error</c>, and
    /// <c>EventDefinitionBase</c> only turns a definition into a throw when its level is <c>Warning</c>, so on this
    /// provider <c>Migrate()</c> over a migration-less assembly logs the EF 11 error and returns; the throw the docs
    /// describe needs <c>ConfigureWarnings(w =&gt; w.Throw(RelationalEventId.MigrationsNotFound))</c>, which this pin
    /// holds too. Before issue #1079 neither branch was reachable: the provider registered no
    /// <c>IHistoryRepository</c>/<c>IRelationalDatabaseCreator</c>, so <c>Migrate()</c> failed while the migrator was
    /// being activated.
    /// </summary>
    [Fact]
    public void Migrate_WithNoMigrations_LogsTheEF11NoMigrationsError_AndThrowsWhenTheConsumerConfiguresIt()
    {
        var messages = new List<string>();
        using (var context = new NoMigrationsContext(
            Options<NoMigrationsContext>(NewPath("nomig"), b => b.LogTo(messages.Add, LogLevel.Warning))))
        {
            context.Database.Migrate();
        }

        Assert.Contains(
            messages,
            m => m.Contains("No migrations were found in assembly", StringComparison.Ordinal));

        using var throwing = new NoMigrationsContext(
            Options<NoMigrationsContext>(
                NewPath("nomig-throw"),
                b => b.ConfigureWarnings(w => w.Throw(RelationalEventId.MigrationsNotFound))));
        var error = Assert.Throws<InvalidOperationException>(() => throwing.Database.Migrate());
        Assert.Contains(
            "An error was generated for warning 'Microsoft.EntityFrameworkCore.Migrations.MigrationsNotFound'",
            error.Message,
            StringComparison.Ordinal);
        Assert.Contains("No migrations were found in assembly", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Breaking change 3 of 7: "<c>Property</c> no longer configures primitive collections". EF Core 11 decides
    /// whether a property is a primitive collection when it is configured: <c>Property(t =&gt; t.Tags)</c> on a
    /// <c>List&lt;int&gt;</c> is a scalar property, while the convention-discovered <c>Tags</c> beside it is a
    /// primitive collection. Both still round-trip on this provider (it maps the member to a <c>TEXT</c> column); what
    /// the pin holds is the EF 11 facet, because a model that relied on the old promotion now maps differently.
    /// </summary>
    [Fact]
    public void Property_OnAPrimitiveCollection_ConfiguresAScalar_WhileTheConventionConfiguresTheCollection()
    {
        using var context = new PrimitiveCollectionContext(Options<PrimitiveCollectionContext>(NewPath("prim")));
        var configured = context.Model.FindEntityType(typeof(ConfiguredTags))!;
        var discovered = context.Model.FindEntityType(typeof(DiscoveredTags))!;

        Assert.False(configured.FindProperty("Tags")!.IsPrimitiveCollection);
        Assert.True(discovered.FindProperty("Tags")!.IsPrimitiveCollection);
        Assert.Equal("TEXT", configured.FindProperty("Tags")!.GetColumnType());
        Assert.Equal("TEXT", discovered.FindProperty("Tags")!.GetColumnType());

        context.Database.EnsureCreated();
        context.Configured.Add(new ConfiguredTags { Id = 1, Tags = [1, 2, 3] });
        context.Discovered.Add(new DiscoveredTags { Id = 1, Tags = [4, 5] });
        context.SaveChanges();

        Assert.Equal([1, 2, 3], context.Configured.Single().Tags);
        Assert.Equal([4, 5], context.Discovered.Single().Tags);
    }

    /// <summary>
    /// Breaking change 4 of 7: "Split queries now throw when concurrent modifications are detected"
    /// (https://github.com/dotnet/efcore/issues/33826). EF Core 11's coordinator throws
    /// <see cref="DbQueryConcurrencyException"/> when a split collection reader is parked on a child row that
    /// correlates to no parent (<c>SplitQueryResultCoordinator.VerifyNoOrphanedChildRows</c>). Pinned as the shape this
    /// provider shows: a child row whose parent is not in the parent query's results (the engine enforces no foreign
    /// key, so a dangling child row is the deterministic stand-in for the concurrent insert the EF test uses) is
    /// answered without the throw, so EF's orphan check does not fire on the provider's reader. When a later reader
    /// change makes EF's check fire, this test fails and the matrix row is re-read.
    /// </summary>
    [Fact]
    public void SplitQuery_WithAChildRowCorrelatingToNoParent_PinsTheObservedShape()
    {
        using var context = new SplitQueryContext(Options<SplitQueryContext>(NewPath("split")));
        context.Database.EnsureCreated();
        context.Parents.Add(new SplitParent { Id = 1, Name = "p1" });
        context.Children.Add(new SplitChild { Id = 10, ParentId = 1, Name = "c1" });
        context.SaveChanges();

        var connection =
            (SharpCoreDB.EntityFrameworkCore.Storage.SharpCoreDBConnection)context.Database.GetDbConnection();
        connection.Open();
        connection.DbInstance!.ExecuteSQL(
            "INSERT INTO \"SplitChildren\" (\"Id\", \"ParentId\", \"Name\") VALUES (99, 999, 'orphan')");

        var parents = context.Parents.Include(p => p.Children).AsSplitQuery().ToList();

        Assert.Single(parents);
        Assert.Equal("c1", parents[0].Children.Single().Name);
    }

    /// <summary>
    /// Breaking change 5 of 7: "Assigning the same owned instance to more than one navigation now throws"
    /// (dotnet/efcore#38446). The check runs when the owner starts being tracked, so this pin needs no database — which
    /// matters, because <c>EnsureCreated</c> cannot create an owned type's table yet: the creator writes one CREATE
    /// TABLE per entity type, so the owned type asks for the owner's table a second time (recorded in the matrix under
    /// issue #1079). Before #1079 the model did not even build: the provider's model customizer called
    /// <c>modelBuilder.Entity(clrType)</c> for every primary key, and an owned type answers "cannot be configured as
    /// non-owned because it has already been configured as owned".
    /// </summary>
    [Fact]
    public void OwnedInstance_SharedByTwoOwnedNavigations_ThrowsWhenTheOwnerIsTracked()
    {
        using var context = new OwnedNavigationContext(Options<OwnedNavigationContext>(NewPath("owned")));
        var shared = new OwnedAddress { Street = "Main 1" };

        var error = Assert.Throws<InvalidOperationException>(
            () => context.People.Add(new OwnedPerson { Id = 1, Home = shared, Work = shared }));

        Assert.Contains(
            "Owned entity types cannot have multiple owners pointing to the same instance.",
            error.Message,
            StringComparison.Ordinal);
        Assert.Contains("is being referenced from the navigation 'Home'", error.Message, StringComparison.Ordinal);
        Assert.Contains("and from the navigation 'Work'", error.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// Breaking change 6 of 7: "Owned JSON collections without an explicit key are obsolete". EF Core 11 raises
    /// <see cref="RelationalEventId.OwnedEntityMappedToJsonCollectionWarning"/> while the model is validated; the
    /// provider's model now builds (issue #1079 took the owned-type refusal out of the model customizer) and the
    /// database step is where the provider still stops: <c>EnsureCreated</c> writes the owner's table twice for an
    /// owned type. Pinned as the observed shape — the day the owned-table gap closes this test fails and the row (and
    /// the JSON mapping the *Complex types* rows track) is re-read.
    /// </summary>
    [Fact]
    public void OwnedJsonCollection_WithoutAKey_RaisesTheEF11Warning_AndStopsAtTheOwnedTableGap()
    {
        var messages = new List<string>();
        using var context = new OwnedJsonCollectionContext(
            Options<OwnedJsonCollectionContext>(NewPath("json"), b => b.LogTo(messages.Add, LogLevel.Warning)));

        Assert.NotNull(context.Model.FindEntityType(typeof(OwnedJsonOwner)));
        Assert.Contains(
            messages,
            m => m.Contains("OwnedEntityMappedToJsonCollectionWarning", StringComparison.Ordinal));

        var error = Assert.Throws<InvalidOperationException>(() => context.Database.EnsureCreated());
        Assert.Contains("already exists", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// T007: the <c>EF1004</c> analyzer — "warns when <c>ToAsyncEnumerable</c> is used on EF queries; it executes the
    /// query synchronously and wraps the results, whereas <c>AsAsyncEnumerable</c> executes it asynchronously"
    /// (dotnet/efcore#37670). It is not provider code: the analyzer ships inside the
    /// <c>Microsoft.EntityFrameworkCore.Analyzers</c> package that EF Core itself brings in, so a consumer of this
    /// provider gets the warning with no SharpCoreDB reference and the provider has nothing to pin but its presence.
    /// The pin reads the analyzer assembly of the EF Core version this suite builds against and holds the diagnostic id
    /// plus the code-fix type the package carries for it.
    /// </summary>
    [Fact]
    public void EF1004_ToAsyncEnumerableAnalyzer_ShipsWithTheEFCoreAnalyzers_OfTheVersionThisSuiteBuildsAgainst()
    {
        var version = typeof(DbContext).Assembly.GetName().Version!;
        string packageVersion = $"{version.Major}.{version.Minor}.{version.Build}";
        var packages = Environment.GetEnvironmentVariable("NUGET_PACKAGES")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        var analyzer = Path.Combine(
            packages,
            "microsoft.entityframeworkcore.analyzers",
            packageVersion,
            "analyzers",
            "dotnet",
            "cs",
            "Microsoft.EntityFrameworkCore.Analyzers.dll");

        Assert.True(File.Exists(analyzer), $"The EF Core {packageVersion} analyzers assembly is missing: {analyzer}");

        // The diagnostic ids are string literals in the metadata heap; they are read at both UTF-16 alignments because
        // the heap is not padded per string.
        byte[] bytes = File.ReadAllBytes(analyzer);
        var atEven = System.Text.Encoding.Unicode.GetString(bytes, 0, bytes.Length);
        var atOdd = System.Text.Encoding.Unicode.GetString(bytes, 1, bytes.Length - 1);
        string ids = atEven + atOdd;

        Assert.Contains("EF1004", ids, StringComparison.Ordinal);
        Assert.Contains("EF1001", ids, StringComparison.Ordinal);
        Assert.Contains("EF1003", ids, StringComparison.Ordinal);
        Assert.Contains("ToAsyncEnumerableOnQueryableCodeFixProvider", atEven, StringComparison.Ordinal);
    }
}

internal sealed class NoMigrationsContext(DbContextOptions<NoMigrationsContext> options) : DbContext(options)
{
    public DbSet<PlainRow> Rows => Set<PlainRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
        => modelBuilder.Entity<PlainRow>(b =>
        {
            b.ToTable("PlainRows");
            b.HasKey(x => x.Id);
        });
}

internal sealed class PlainRow
{
    public int Id { get; set; }
}

internal sealed class ConfiguredTags
{
    public int Id { get; set; }

    public List<int> Tags { get; set; } = [];
}

internal sealed class DiscoveredTags
{
    public int Id { get; set; }

    public List<int> Tags { get; set; } = [];
}

internal sealed class PrimitiveCollectionContext(DbContextOptions<PrimitiveCollectionContext> options) : DbContext(options)
{
    public DbSet<ConfiguredTags> Configured => Set<ConfiguredTags>();

    public DbSet<DiscoveredTags> Discovered => Set<DiscoveredTags>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ConfiguredTags>(b =>
        {
            b.ToTable("ConfiguredTags");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.Tags);
        });
        modelBuilder.Entity<DiscoveredTags>(b =>
        {
            b.ToTable("DiscoveredTags");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
        });
    }
}

internal sealed class SplitParent
{
    public int Id { get; set; }

    public string? Name { get; set; }

    public List<SplitChild> Children { get; set; } = [];
}

internal sealed class SplitChild
{
    public int Id { get; set; }

    public int ParentId { get; set; }

    public string? Name { get; set; }

    public SplitParent? Parent { get; set; }
}

internal sealed class SplitQueryContext(DbContextOptions<SplitQueryContext> options) : DbContext(options)
{
    public DbSet<SplitParent> Parents => Set<SplitParent>();

    public DbSet<SplitChild> Children => Set<SplitChild>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SplitParent>(b =>
        {
            b.ToTable("SplitParents");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
        });
        modelBuilder.Entity<SplitChild>(b =>
        {
            b.ToTable("SplitChildren");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.HasOne(x => x.Parent).WithMany(p => p.Children).HasForeignKey(x => x.ParentId);
        });
    }
}

internal sealed class OwnedAddress
{
    public string Street { get; set; } = string.Empty;
}

internal sealed class OwnedPerson
{
    public int Id { get; set; }

    public OwnedAddress Home { get; set; } = new();

    public OwnedAddress Work { get; set; } = new();
}

internal sealed class OwnedNavigationContext(DbContextOptions<OwnedNavigationContext> options) : DbContext(options)
{
    public DbSet<OwnedPerson> People => Set<OwnedPerson>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
        => modelBuilder.Entity<OwnedPerson>(b =>
        {
            b.ToTable("OwnedPeople");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.OwnsOne(x => x.Home);
            b.OwnsOne(x => x.Work);
        });
}

internal sealed class OwnedJsonEntry
{
    public string Label { get; set; } = string.Empty;
}

internal sealed class OwnedJsonOwner
{
    public int Id { get; set; }

    public List<OwnedJsonEntry> Entries { get; set; } = [];
}

internal sealed class OwnedJsonCollectionContext(DbContextOptions<OwnedJsonCollectionContext> options) : DbContext(options)
{
    public DbSet<OwnedJsonOwner> Owners => Set<OwnedJsonOwner>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
        => modelBuilder.Entity<OwnedJsonOwner>(b =>
        {
            b.ToTable("OwnedJsonOwners");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.OwnsMany(x => x.Entries, entry => entry.ToJson());
        });
}
