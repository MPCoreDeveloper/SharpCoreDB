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
using SharpCoreDB.EntityFrameworkCore.Query;

// Issue #1078: EF.Functions.JsonContains is the provider's experimental counterpart of EF Core 11's SQL Server API
// (EF9106); the provider reports its own id (SCDB9106) and this suite is the documented opt-in.
#pragma warning disable SCDB9106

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

    /// <summary>
    /// Issue #1078: the same context on a connection that runs the T-SQL dialect profile — the only profile the engine
    /// answers <c>JSON_CONTAINS</c> under (spec 015, tier 3a).
    /// </summary>
    private static CompatibilityContext CreateTsqlContext(string path) => new(
        new DbContextOptionsBuilder<CompatibilityContext>()
            .UseSharpCoreDB($"Data Source={path};Password=Compatibility123;Cache=Shared;Dialect=TSql")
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

    /// <summary>
    /// Issue #1079 (spec 014 T006): the matrix row "More compact SQL for null handling (<c>NULLIF</c>, null-propagation
    /// simplification)". EF Core 11 compacts a conditional that answers NULL for one value into
    /// <c>NULLIF(column, value)</c>; the engine has the function (<c>SqlParser.DML.cs</c> <c>EvalNullIf</c>, with
    /// SQLite's storage-class comparison), so this pin holds the three halves together: the SQL EF 11 prints, the rows
    /// it answers, and the engine's own <c>NULLIF</c> over the provider's connection.
    /// </summary>
    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void NullIf_IsWhatEF11EmitsForAConditionalNull_AndTheEngineAnswersIt(string mode)
    {
        using var context = Seed(mode);

        var query = context.Blogs.OrderBy(b => b.Id).Select(b => b.Name == "alpha" ? null : b.Name);
        Assert.Contains("NULLIF(\"b\".\"Name\", 'alpha')", query.ToQueryString(), StringComparison.Ordinal);
        Assert.Equal(new string?[] { null, "beta", "gamma" }, query.ToList());

        var connection =
            (SharpCoreDB.EntityFrameworkCore.Storage.SharpCoreDBConnection)context.Database.GetDbConnection();
        connection.Open();

        // The engine answers NULL when both arguments are equal and the first one otherwise.
        object? equal = ScalarOf(connection.DbInstance!, "SELECT NULLIF(10, 10) AS v");
        Assert.True(equal is null or DBNull, $"NULLIF(10, 10) answered '{equal ?? "null"}' instead of NULL.");
        object? different = ScalarOf(connection.DbInstance!, "SELECT NULLIF(10, 20) AS v");
        Assert.Equal(10L, Convert.ToInt64(different, System.Globalization.CultureInfo.InvariantCulture));
    }

    private static object? ScalarOf(SharpCoreDB.Interfaces.IDatabase instance, string sql)
        => ((System.Collections.IEnumerable)instance.ExecuteQuery(sql))
            .Cast<System.Collections.Generic.IDictionary<string, object>>()
            .Single()
            .Values
            .Single();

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
    public void ByteArrays_RoundTrip_AndByteArrayAnyTranslatesToLengthGreaterThanZero(string mode)
    {
        using var context = Seed(mode);
        context.Blobs.AddRange(
            new CompatBlob { Id = 1, Data = [1, 2, 3] },
            new CompatBlob { Id = 2, Data = [] });
        context.SaveChanges();

        var stored = context.Blobs.OrderBy(b => b.Id).Select(b => b.Data).ToList();
        Assert.Equal(new byte[] { 1, 2, 3 }, stored[0]);
        Assert.Empty(stored[1]!);

        // Issue #948: EF Core 11.0.1's relational translator does not map byte[].Any() (the SQLite provider carries a
        // translator of its own), so the provider translates it: LENGTH(b.Data) > 0. Pinned by the SQL and the rows.
        var query = context.Blobs.Where(b => b.Data!.Any()).Select(b => b.Id);
        Assert.Contains("LENGTH(", query.ToQueryString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal([1], query.ToList());
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void JsonPathExists_TranslatesToAnsiJsonExists_AndFiltersTheRows(string mode)
    {
        using var context = Seed(mode);
        context.Docs.AddRange(
            new CompatDoc { Id = 1, Doc = "{\"a\":1,\"tags\":[\"x\"]}" },
            new CompatDoc { Id = 2, Doc = "{\"b\":2,\"tags\":[\"y\",\"x\"]}" },
            new CompatDoc { Id = 3, Doc = "not json" });
        context.SaveChanges();

        // Issue #1078: EF Core 11.0.1's relational base carries EF.Functions.JsonPathExists (its SQL Server provider
        // translates it to JSON_PATH_EXISTS); the provider translates it to the engine's ANSI SQL:2023 JSON_EXISTS,
        // which every dialect profile answers.
        var query = context.Docs.Where(d => EF.Functions.JsonPathExists(d.Doc, "$.a")).Select(d => d.Id);
        string sql = query.ToQueryString();
        Assert.Contains("JSON_EXISTS", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("JSON_PATH_EXISTS", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Equal([1], query.ToList());

        // The malformed document answers 0 (the standard's FALSE ON ERROR default) instead of raising the way SQL
        // Server's JSON_PATH_EXISTS does - the pinned divergence.
        var second = context.Docs.Where(d => EF.Functions.JsonPathExists(d.Doc, "$.b")).Select(d => d.Id).ToList();
        Assert.Equal([2], second);

        // In a projection the call is a boolean the reader reads from the engine's 1/0.
        var flags = context.Docs
            .Where(d => d.Id <= 2)
            .OrderBy(d => d.Id)
            .Select(d => EF.Functions.JsonPathExists(d.Doc, "$.a"))
            .ToList();
        Assert.Equal([true, false], flags);
    }

    [Fact]
    public void JsonContains_IsRefusedByName_OnTheNativeProfile()
    {
        using var context = CreateContext(NewPath("directory"));
        context.Database.EnsureCreated();
        context.Docs.Add(new CompatDoc { Id = 1, Doc = "{\"tags\":[\"x\"]}" });
        context.SaveChanges();

        // Issue #1078: JSON_CONTAINS is a T-SQL profile spelling (spec 015 tier 3a) - the Native SQL/JSON surface has
        // no containment function - so a Native connection gets a named refusal instead of SQL the engine rejects
        // with its generic "WHERE predicate is not supported" text.
        var error = Assert.Throws<NotSupportedException>(() => context.Docs
            .Where(d => EF.Functions.JsonContains(d.Doc, "x", "$.tags[*]") == 1)
            .ToList());
        Assert.Contains(
            "EF.Functions.JsonContains is not supported by SharpCoreDB", error.Message, StringComparison.Ordinal);
        Assert.Contains("Dialect=TSql", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void JsonContains_TranslatesToJsonContains_OnTheTsqlProfile(string mode)
    {
        using var context = CreateTsqlContext(NewPath(mode));
        context.Database.EnsureCreated();
        context.Docs.AddRange(
            new CompatDoc { Id = 1, Doc = "{\"tags\":[\"x\"]}" },
            new CompatDoc { Id = 2, Doc = "{\"tags\":[\"y\"]}" });
        context.SaveChanges();

        // Issue #1078: on the T-SQL profile the engine's JSON_CONTAINS (issue #1051) answers, so the translation is
        // offered there: a string search matches the JSON strings the path selects (a wildcard names the elements - a
        // selected array is not unwrapped, as on SQL Server 2025).
        var query = context.Docs
            .Where(d => EF.Functions.JsonContains(d.Doc, "x", "$.tags[*]") == 1)
            .Select(d => d.Id);
        Assert.Contains("JSON_CONTAINS", query.ToQueryString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal([1], query.ToList());
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void HasJsonIndex_CreatesTheJsonPathIndex_ReportedInInformationSchema(string mode)
    {
        using var context = CreateContext(NewPath(mode));
        context.Database.EnsureCreated();

        // Issue #1078: HasJsonIndex(d => d.Doc, "$.a") declares the engine's SQL/JSON path index (issue #957).
        var connection =
            (SharpCoreDB.EntityFrameworkCore.Storage.SharpCoreDBConnection)context.Database.GetDbConnection();
        connection.Open();
        var rows = (System.Collections.IEnumerable)connection.DbInstance!.ExecuteQuery(
            "SELECT * FROM information_schema.indexes WHERE table_name = 'Docs'");
        var found = rows.Cast<System.Collections.Generic.IDictionary<string, object>>()
            .Single(row => (string)row["index_name"] == "IX_Docs_Doc_a");
        Assert.Equal("JSON", found["index_type"]);
        Assert.Equal("Doc", found["column_name"]);
        Assert.Equal("$.a", found["index_path"]);
    }

    [Fact]
    public void MigrationsCreateJsonIndexSql_IsAcceptedByTheEngine()
    {
        // Issue #1078: the statement the migrations generator emits for a JSON path index is the one the engine reads -
        // the quoted identifiers of the migrations path included.
        using var context = CreateContext(NewPath("directory"));
        context.Database.EnsureCreated();

        var generator = context.GetService<Microsoft.EntityFrameworkCore.Migrations.IMigrationsSqlGenerator>();
        var operation = new Microsoft.EntityFrameworkCore.Migrations.Operations.CreateIndexOperation
        {
            Name = "IX_Docs_Doc_b",
            Table = "Docs",
            Columns = ["Doc"],
        };
        operation.AddAnnotation(SharpCoreDBJsonIndexExtensions.JsonIndexPathAnnotation, "$.b");
        var commands = generator.Generate([operation], context.Model);
        Assert.Single(commands);
        Assert.StartsWith("CREATE JSON INDEX ", commands[0].CommandText, StringComparison.Ordinal);
        Assert.Contains("FOR ('$.b')", commands[0].CommandText, StringComparison.Ordinal);

        var connection =
            (SharpCoreDB.EntityFrameworkCore.Storage.SharpCoreDBConnection)context.Database.GetDbConnection();
        connection.Open();
        connection.DbInstance!.ExecuteSQL(commands[0].CommandText.TrimEnd(';', '\r', '\n'));

        var rows = (System.Collections.IEnumerable)connection.DbInstance.ExecuteQuery(
            "SELECT * FROM information_schema.indexes WHERE table_name = 'Docs'");
        var found = rows.Cast<System.Collections.Generic.IDictionary<string, object>>()
            .Single(row => (string)row["index_name"] == "IX_Docs_Doc_b");
        Assert.Equal("JSON", found["index_type"]);
        Assert.Equal("$.b", found["index_path"]);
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

/// <summary>Issue #1078: a JSON document column — the SQL/JSON translations and the JSON path index read it.</summary>
internal sealed class CompatDoc
{
    public int Id { get; set; }

    public string Doc { get; set; } = string.Empty;
}

internal sealed class CompatibilityContext(DbContextOptions<CompatibilityContext> options) : DbContext(options)
{
    public DbSet<CompatBlog> Blogs => Set<CompatBlog>();

    public DbSet<CompatPost> Posts => Set<CompatPost>();

    public DbSet<CompatAuthor> Authors => Set<CompatAuthor>();

    public DbSet<CompatBlob> Blobs => Set<CompatBlob>();

    public DbSet<CompatDoc> Docs => Set<CompatDoc>();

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

        // Issue #1078: a JSON document column with the engine's SQL/JSON path index (issue #957) declared over it.
        modelBuilder.Entity<CompatDoc>(builder =>
        {
            builder.ToTable("Docs");
            builder.HasKey(d => d.Id);
            builder.Property(d => d.Id).ValueGeneratedNever();
            builder.HasJsonIndex(d => d.Doc, "$.a");
        });
    }
}