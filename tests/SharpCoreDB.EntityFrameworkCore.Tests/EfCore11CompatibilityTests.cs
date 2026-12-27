// <copyright file="EfCore11CompatibilityTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore.Tests;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.EntityFrameworkCore;

/// <summary>
/// Issue #944 (spec 014 FR-1): every EF Core 11 row the matrix
/// (<c>specs/014-efcore-11-features/contracts/efcore-11-matrix.md</c>) calls <c>free</c> is pinned here, on directory
/// and single-file, asserting the rows <b>and</b> the SQL <see cref="EntityFrameworkQueryableExtensions.ToQueryString{TSource}(IQueryable{TSource})"/>
/// prints — an EF-level change that breaks SharpCoreDB fails here loudly instead of in a user's query.
/// </summary>
public sealed class EfCore11CompatibilityTests : IDisposable
{
    private readonly string _root;

    public EfCore11CompatibilityTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"scdb-ef11-{Guid.NewGuid():N}");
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

    private string NewPath(string mode) =>
        Path.Combine(_root, mode == "single-file" ? $"compat_{Guid.NewGuid():N}.scdb" : $"compat_{Guid.NewGuid():N}");

    private static CompatibilityContext CreateContext(string path) => new(
        new DbContextOptionsBuilder<CompatibilityContext>()
            .UseSharpCoreDB($"Data Source={path};Password=Compatibility123;Cache=Shared")
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);

    private CompatibilityContext Seed(string mode)
    {
        var context = CreateContext(NewPath(mode));
        context.Database.EnsureCreated();
        context.Authors.AddRange(
            new CompatAuthor { Id = 1, Name = "ann" },
            new CompatAuthor { Id = 2, Name = "bob" });
        context.Blogs.AddRange(
            new CompatBlog { Id = 1, Name = "alpha", Score = 10, AuthorId = 1 },
            new CompatBlog { Id = 2, Name = "beta", Score = 30, AuthorId = 1 },
            new CompatBlog { Id = 3, Name = "gamma", Score = 20, AuthorId = 2 });
        context.Posts.AddRange(
            new CompatPost { Id = 1, AuthorId = 1, Title = "first" },
            new CompatPost { Id = 2, AuthorId = 3, Title = "orphan" });
        context.SaveChanges();
        return context;
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void MaxBy_And_MinBy_AnswerTheExtremeRow_ThroughOrderByLimitOne(string mode)
    {
        using var context = Seed(mode);

        var max = context.Blogs.MaxBy(b => b.Score);
        var min = context.Blogs.MinBy(b => b.Score);

        Assert.NotNull(max);
        Assert.NotNull(min);
        Assert.Equal(2, max!.Id);
        Assert.Equal(1, min!.Id);

        string sql = context.Blogs.OrderByDescending(b => b.Score).Take(1).ToQueryString();
        Assert.Contains("ORDER BY", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("LIMIT", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void FullJoin_EmitsAFullJoinAndKeepsBothSides(string mode)
    {
        using var context = Seed(mode);

        var query = context.Authors.FullJoin(
            context.Posts,
            author => author.Id,
            post => post.AuthorId,
            (author, post) => new { Author = author.Name, Post = post.Title });

        var rows = query.ToList();
        string sql = query.ToQueryString();

        Assert.Contains("FULL JOIN", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(3, rows.Count);
        Assert.Contains(rows, row => row.Author == "ann" && row.Post == "first");
        Assert.Contains(rows, row => row.Author == "bob" && row.Post is null);
        Assert.Contains(rows, row => row.Author is null && row.Post == "orphan");
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void ListExists_TranslatesAndFilters(string mode)
    {
        using var context = Seed(mode);

        var ids = new List<int> { 1, 3 };
        var filter = context.Blogs.Where(b => ids.Exists(id => id == b.Id));
        var names = filter.OrderBy(b => b.Id).Select(b => b.Name).ToList();

        Assert.Equal(["alpha", "gamma"], names);
        Assert.Contains("IN", filter.ToQueryString(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The matrix row "Better SQL for to-one joins (<c>AsSplitQuery</c> join pruning, redundant <c>ORDER BY</c> key
    /// removed)" records what EF Core 11.0.1 actually emits on this provider: a to-one <c>Include</c> under
    /// <c>AsSplitQuery</c> is still joined into the parent query (<c>INNER JOIN "Authors"</c>), and the include answers
    /// its rows. Pinned as the observed shape — if a later EF prunes the join, this fails and the matrix row is
    /// re-read, instead of the change passing unnoticed (issue #944).
    /// </summary>
    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void ToOneInclude_WithSplitQuery_PinsTheSqlShapeEF1101Emits(string mode)
    {
        using var context = Seed(mode);

        var query = context.Blogs.Include(b => b.Author).AsSplitQuery();
        var rows = query.OrderBy(b => b.Id).ToList();
        string sql = query.ToQueryString();

        Assert.Equal(3, rows.Count);
        Assert.Equal("ann", rows[0].Author?.Name);
        Assert.Contains("INNER JOIN \"Authors\"", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void AnEqualityTheColumnAlreadyMatches_CarriesNoCast(string mode)
    {
        using var context = Seed(mode);

        string sql = context.Blogs.Where(b => b.Id == 1).ToQueryString();

        Assert.DoesNotContain("CAST", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void GroupBy_WithAggregateOverAReferenceNavigation_JoinsAndAggregates(string mode)
    {
        using var context = Seed(mode);
        context.Posts.Add(new CompatPost { Id = 3, AuthorId = 2, Title = "second" });
        context.SaveChanges();

        var query = context.Posts
            .GroupBy(p => p.AuthorId)
            .Select(g => new { Key = g.Key, Top = g.Max(p => p.Author!.Name) })
            .OrderBy(x => x.Key);
        var rows = query.ToList();
        string sql = query.ToQueryString();

        // The Author relationship is required (non-nullable AuthorId), so EF joins the two tables and a post with no
        // author row is not in any group — the author side of the matrix row is what is pinned here.
        Assert.Contains("INNER JOIN \"Authors\"", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, rows.Count);
        Assert.Equal(1, rows[0].Key);
        Assert.Equal("ann", rows[0].Top);
        Assert.Equal(2, rows[1].Key);
        Assert.Equal("bob", rows[1].Top);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void GroupBy_ThenFirstPerGroup_AnswersTheTopRowOfEveryGroup(string mode)
    {
        using var context = Seed(mode);

        var query = context.Posts
            .GroupBy(p => p.AuthorId)
            .Select(g => g.OrderByDescending(p => p.Id).First());
        var rows = query.OrderBy(p => p.AuthorId).ToList();

        Assert.Equal(2, rows.Count);
        Assert.Equal("first", rows[0].Title);
        Assert.Equal("orphan", rows[1].Title);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void ByteArrays_RoundTrip_AndByteArrayAnyIsStillNotTranslated(string mode)
    {
        using var context = Seed(mode);
        context.Blobs.AddRange(
            new CompatBlob { Id = 1, Data = [1, 2, 3] },
            new CompatBlob { Id = 2, Data = [] });
        context.SaveChanges();

        var stored = context.Blobs.OrderBy(b => b.Id).Select(b => b.Data).ToList();
        Assert.Equal(new byte[] { 1, 2, 3 }, stored[0]);
        Assert.Empty(stored[1]!);

        // EF Core 11.0.1's relational translator does not map byte[].Any() (the SQLite provider carries a translator of
        // its own); the matrix row hands that half to #948 and this pin keeps EF's refusal visible.
        var refused = Assert.Throws<InvalidOperationException>(
            () => context.Blobs.Where(b => b.Data!.Any()).Select(b => b.Id).ToList());
        Assert.Contains("could not be translated", refused.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RemoveDbContext_TakesTheContextAndItsOptionsOutOfTheCollection()
    {
        var services = new ServiceCollection();
        services.AddDbContext<CompatibilityContext>(options => options
            .UseSharpCoreDB($"Data Source={NewPath("directory")};Password=Compatibility123;Cache=Shared")
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));

        services.RemoveDbContext<CompatibilityContext>();

        Assert.DoesNotContain(services, d => d.ServiceType == typeof(CompatibilityContext));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(DbContextOptions<CompatibilityContext>));
    }

    [Fact]
    public void ChangeTracker_GetEntriesForState_ReportsTheTrackedEntries()
    {
        using var context = CreateContext(NewPath("directory"));
        context.Blogs.Add(new CompatBlog { Id = 7, Name = "pending", Score = 1, AuthorId = 1 });

        var added = context.ChangeTracker.GetEntriesForState(added: true).ToList();

        Assert.Single(added);
        Assert.Equal("CompatBlog", added[0].Metadata.ClrType.Name);
        Assert.Empty(context.ChangeTracker.GetEntriesForState(modified: true));
    }

    [Fact]
    public void ServiceCollection_AddPooledDbContextFactoryWithoutADelegate_ResolvesTheFactory()
    {
        string connection = $"Data Source={NewPath("directory")};Password=Compatibility123;Cache=Shared";
        var services = new ServiceCollection();
        services.AddDbContext<CompatibilityContext>(options => options
            .UseSharpCoreDB(connection)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)));
        services.AddPooledDbContextFactory<CompatibilityContext>();

        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IDbContextFactory<CompatibilityContext>>();
        using var context = factory.CreateDbContext();

        Assert.NotNull(context.Model.FindEntityType(typeof(CompatBlog)));
    }
}

internal sealed class CompatBlog
{
    public int Id { get; set; }

    public string? Name { get; set; }

    public int Score { get; set; }

    public int AuthorId { get; set; }

    public CompatAuthor? Author { get; set; }
}

internal sealed class CompatPost
{
    public int Id { get; set; }

    public int AuthorId { get; set; }

    public string? Title { get; set; }

    public CompatAuthor? Author { get; set; }
}

internal sealed class CompatAuthor
{
    public int Id { get; set; }

    public string? Name { get; set; }
}

internal sealed class CompatBlob
{
    public int Id { get; set; }

    public byte[]? Data { get; set; }
}

internal sealed class CompatibilityContext(DbContextOptions<CompatibilityContext> options) : DbContext(options)
{
    public DbSet<CompatBlog> Blogs => Set<CompatBlog>();

    public DbSet<CompatPost> Posts => Set<CompatPost>();

    public DbSet<CompatAuthor> Authors => Set<CompatAuthor>();

    public DbSet<CompatBlob> Blobs => Set<CompatBlob>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<CompatBlog>(builder =>
        {
            builder.ToTable("Blogs");
            builder.HasKey(b => b.Id);
            builder.Property(b => b.Id).ValueGeneratedNever();
            builder.HasOne(b => b.Author).WithMany().HasForeignKey(b => b.AuthorId);
        });
        modelBuilder.Entity<CompatBlob>(builder =>
        {
            builder.ToTable("Blobs");
            builder.HasKey(b => b.Id);
            builder.Property(b => b.Id).ValueGeneratedNever();
        });
        modelBuilder.Entity<CompatPost>(builder =>
        {
            builder.ToTable("Posts");
            builder.HasKey(p => p.Id);
            builder.Property(p => p.Id).ValueGeneratedNever();
            builder.HasOne(p => p.Author).WithMany().HasForeignKey(p => p.AuthorId);
        });
        modelBuilder.Entity<CompatAuthor>(builder =>
        {
            builder.ToTable("Authors");
            builder.HasKey(a => a.Id);
            builder.Property(a => a.Id).ValueGeneratedNever();
        });
    }
}