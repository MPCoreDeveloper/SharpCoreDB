// <copyright file="OrderedStringAggregationTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore.Tests.Query;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SharpCoreDB.EntityFrameworkCore;

/// <summary>
/// Issue #949 (spec 014 FR-5): <c>string.Join</c> and <c>string.Concat</c> over a grouping — ordered and unordered —
/// translate to the engine's <c>group_concat(… ORDER BY …)</c> instead of falling back to client evaluation, and the
/// rows match. Every row is pinned on the directory and the single-file storage layout, with the generated SQL
/// asserted through <see cref="EntityFrameworkQueryableExtensions.ToQueryString{TSource}(IQueryable{TSource})"/>.
/// </summary>
public sealed class OrderedStringAggregationTests : IDisposable
{
    private readonly string _root;

    /// <summary>
    /// Initializes a new instance of the <see cref="OrderedStringAggregationTests"/> class.
    /// </summary>
    public OrderedStringAggregationTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"scdb-ef949-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_root);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, true);
            }
        }
        catch (IOException)
        {
            // Cleanup is best-effort.
        }
    }

    private string NewPath(string mode) =>
        Path.Combine(_root, mode == "single-file" ? $"agg_{Guid.NewGuid():N}.scdb" : $"agg_{Guid.NewGuid():N}");

    private static AggregationContext CreateContext(string path) => new(
        new DbContextOptionsBuilder<AggregationContext>()
            .UseSharpCoreDB($"Data Source={path};Password=Aggregation123;Cache=Shared")
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);

    private AggregationContext Seed(string mode)
    {
        var context = CreateContext(NewPath(mode));
        context.Database.EnsureCreated();
        context.Blogs.AddRange(
            new AggBlog { Id = 1, Name = "alpha" },
            new AggBlog { Id = 2, Name = "beta" });
        context.Posts.AddRange(
            new AggPost { Id = 1, BlogId = 1, Title = "first" },
            new AggPost { Id = 2, BlogId = 1, Title = "second" },
            new AggPost { Id = 3, BlogId = 1, Title = "third" },
            new AggPost { Id = 4, BlogId = 2, Title = "only" });
        context.SaveChanges();
        return context;
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Join_OverAGrouping_OrderedDescending_TranslatesAndOrdersTheValues(string mode)
    {
        using var context = Seed(mode);

        var query = context.Posts
            .GroupBy(p => p.BlogId)
            .Select(g => new
            {
                g.Key,
                Joined = string.Join(", ", g.OrderByDescending(p => p.Id).Select(p => p.Title)),
            })
            .OrderBy(x => x.Key);

        var rows = query.ToList();
        string sql = query.ToQueryString();

        // The ordering sits inside the aggregate, so the join is not evaluated on the client.
        Assert.Contains("group_concat(", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ORDER BY", SqlAfterAggregate(sql), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DESC", sql, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(2, rows.Count);
        Assert.Equal(1, rows[0].Key);
        Assert.Equal("third, second, first", rows[0].Joined);
        Assert.Equal(2, rows[1].Key);
        Assert.Equal("only", rows[1].Joined);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Join_OverAGrouping_OrderedAscending_TranslatesAndOrdersTheValues(string mode)
    {
        using var context = Seed(mode);

        var query = context.Posts
            .GroupBy(p => p.BlogId)
            .Select(g => new
            {
                g.Key,
                Joined = string.Join("|", g.OrderBy(p => p.Id).Select(p => p.Title)),
            })
            .OrderBy(x => x.Key);

        var rows = query.ToList();
        string sql = query.ToQueryString();

        Assert.Contains("group_concat(", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ORDER BY", SqlAfterAggregate(sql), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("first|second|third", rows[0].Joined);
        Assert.Equal("only", rows[1].Joined);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Join_OverAGrouping_Unordered_TranslatesWithoutAnAggregateOrdering(string mode)
    {
        using var context = Seed(mode);

        var query = context.Posts
            .GroupBy(p => p.BlogId)
            .Select(g => new
            {
                g.Key,
                Joined = string.Join(", ", g.Select(p => p.Title)),
            })
            .OrderBy(x => x.Key);

        var rows = query.ToList();
        string sql = query.ToQueryString();

        Assert.Contains("group_concat(", sql, StringComparison.OrdinalIgnoreCase);

        // The unordered form emits no ordering inside the aggregate; the group's titles all come back, in some order.
        string aggregate = SqlAfterAggregate(sql);
        Assert.DoesNotContain("ORDER BY", aggregate[..Math.Min(aggregate.Length, 40)], StringComparison.OrdinalIgnoreCase);
        Assert.Equal(
            ["first", "second", "third"],
            rows[0].Joined.Split(", ").OrderBy(static t => t, StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Join_OverAGrouping_TwoOrderKeys_TranslatesBothKeys(string mode)
    {
        using var context = Seed(mode);

        var query = context.Posts
            .GroupBy(p => p.BlogId)
            .Select(g => new
            {
                g.Key,
                Joined = string.Join(", ", g.OrderBy(p => p.BlogId).ThenByDescending(p => p.Id).Select(p => p.Title)),
            })
            .OrderBy(x => x.Key);

        var rows = query.ToList();
        string sql = query.ToQueryString();

        Assert.Contains("group_concat(", sql, StringComparison.OrdinalIgnoreCase);

        // Both keys are printed inside the aggregate, separated by a comma: ORDER BY "p"."BlogId", "p"."Id" DESC.
        string aggregate = SqlAfterAggregate(sql);
        int orderBy = aggregate.IndexOf("ORDER BY", StringComparison.OrdinalIgnoreCase);
        Assert.True(orderBy >= 0, $"No in-aggregate ORDER BY in: {sql}");
        string keys = aggregate[orderBy..Math.Min(aggregate.Length, orderBy + 80)];
        Assert.Contains(",", keys, StringComparison.Ordinal);
        Assert.Equal("third, second, first", rows[0].Joined);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Concat_OverAGrouping_JoinsWithTheEmptySeparator(string mode)
    {
        using var context = Seed(mode);

        var query = context.Posts
            .GroupBy(p => p.BlogId)
            .Select(g => new
            {
                g.Key,
                Joined = string.Concat(g.OrderBy(p => p.Id).Select(p => p.Title)),
            })
            .OrderBy(x => x.Key);

        var rows = query.ToList();
        string sql = query.ToQueryString();

        Assert.Contains("group_concat(", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ORDER BY", SqlAfterAggregate(sql), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("firstsecondthird", rows[0].Joined);
        Assert.Equal("only", rows[1].Joined);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Join_OverAGrouping_NullValues_AreEmptyStringsAsStringJoinAnswers(string mode)
    {
        using var context = Seed(mode);
        context.Posts.Add(new AggPost { Id = 5, BlogId = 1, Title = null });
        context.SaveChanges();

        // string.Join treats a NULL element as the empty string, so in-memory LINQ answers ", , third".
        var query = context.Posts
            .GroupBy(p => p.BlogId)
            .Select(g => new
            {
                g.Key,
                Joined = string.Join(", ", g.OrderByDescending(p => p.Id).Select(p => p.Title)),
            })
            .OrderBy(x => x.Key);

        var rows = query.ToList();

        // The NULL title sorts first (id 5, DESC) and joins as the empty string, as string.Join does in memory.
        Assert.Equal(", third, second, first", rows[0].Joined);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Join_OverAGrouping_WithDistinct_ReadsEachValueOnce(string mode)
    {
        using var context = Seed(mode);
        context.Posts.Add(new AggPost { Id = 5, BlogId = 1, Title = "first" });
        context.SaveChanges();

        // A DISTINCT grouping reads each title once. EF Core 11's SQLite provider refuses this shape (SQLite's
        // group_concat takes one argument with DISTINCT) and falls back to APPLY, which SQLite rejects; the
        // SharpCoreDB engine answers group_concat(DISTINCT value, separator), so it is translated.
        var query = context.Posts
            .GroupBy(p => p.BlogId)
            .Select(g => new
            {
                g.Key,
                Joined = string.Join(", ", g.OrderBy(p => p.Id).Select(p => p.Title).Distinct()),
            })
            .OrderBy(x => x.Key);

        var rows = query.ToList();
        string sql = query.ToQueryString();

        Assert.Contains("group_concat(DISTINCT", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("first, second, third", rows[0].Joined);
        Assert.Equal("only", rows[1].Joined);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Join_OverAGrouping_WithPredicate_FiltersInsideTheAggregate(string mode)
    {
        using var context = Seed(mode);

        // A `.Where(…)` inside the aggregate is a CASE WHEN over the value, as EF Core 11's SQLite provider emits.
        var query = context.Posts
            .GroupBy(p => p.BlogId)
            .Select(g => new
            {
                g.Key,
                Joined = string.Join(
                    ", ",
                    g.Where(p => p.Title != "second").OrderByDescending(p => p.Id).Select(p => p.Title)),
            })
            .OrderBy(x => x.Key);

        var rows = query.ToList();
        string sql = query.ToQueryString();

        Assert.Contains("CASE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ORDER BY", SqlAfterAggregate(sql), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("third, first", rows[0].Joined);
        Assert.Equal("only", rows[1].Joined);
    }

    /// <summary>
    /// The SQL from the first <c>group_concat(</c> on, where the aggregate's own arguments and ordering are printed.
    /// </summary>
    /// <param name="sql">The generated SQL.</param>
    /// <returns>The tail of the statement, or the whole statement when the aggregate is missing.</returns>
    private static string SqlAfterAggregate(string sql)
    {
        int start = sql.IndexOf("group_concat(", StringComparison.OrdinalIgnoreCase);
        return start < 0 ? sql : sql[start..];
    }
}

/// <summary>A blog of the ordered string aggregation tests (issue #949).</summary>
internal sealed class AggBlog
{
    /// <summary>Gets or sets the primary key.</summary>
    public int Id { get; set; }

    /// <summary>Gets or sets the blog's name.</summary>
    public string? Name { get; set; }

    /// <summary>Gets the blog's posts.</summary>
    public List<AggPost> Posts { get; } = [];
}

/// <summary>A post of the ordered string aggregation tests (issue #949).</summary>
internal sealed class AggPost
{
    /// <summary>Gets or sets the primary key: the key the ordered aggregates sort by.</summary>
    public int Id { get; set; }

    /// <summary>Gets or sets the owning blog's key: the grouping key.</summary>
    public int BlogId { get; set; }

    /// <summary>Gets or sets the title the string aggregate concatenates.</summary>
    public string? Title { get; set; }

    /// <summary>Gets or sets the owning blog.</summary>
    public AggBlog? Blog { get; set; }
}

/// <summary>The context of the ordered string aggregation tests (issue #949).</summary>
/// <param name="options">The context options.</param>
internal sealed class AggregationContext(DbContextOptions<AggregationContext> options) : DbContext(options)
{
    /// <summary>Gets the blogs.</summary>
    public DbSet<AggBlog> Blogs => Set<AggBlog>();

    /// <summary>Gets the posts.</summary>
    public DbSet<AggPost> Posts => Set<AggPost>();

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AggBlog>(builder =>
        {
            builder.ToTable("Blogs");
            builder.HasKey(b => b.Id);
            builder.Property(b => b.Id).ValueGeneratedNever();
            builder.Property(b => b.Name);
        });

        modelBuilder.Entity<AggPost>(builder =>
        {
            builder.ToTable("Posts");
            builder.HasKey(p => p.Id);
            builder.Property(p => p.Id).ValueGeneratedNever();
            builder.Property(p => p.Title);
            builder.HasOne(p => p.Blog).WithMany(b => b.Posts).HasForeignKey(p => p.BlogId);
        });
    }
}
