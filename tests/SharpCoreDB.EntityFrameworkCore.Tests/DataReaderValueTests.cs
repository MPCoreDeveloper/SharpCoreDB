// <copyright file="DataReaderValueTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore.Tests;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SharpCoreDB.EntityFrameworkCore;

/// <summary>
/// Issue #1024: <c>SharpCoreDBDataReader.ResolveColumnValue</c> answered a string value as NULL when it read like its
/// column's name (case-insensitively) — the "the value is really the item text" rule from before the engine stopped
/// answering an unevaluated item as its own text. A column <c>First</c> holding <c>"first"</c> came back NULL, which
/// is exactly the shape EF Core 11 emits for <c>FirstOrDefault()</c> per row (a correlated scalar subquery in the select
/// list) — and any projection whose value matched its alias.
/// </summary>
public sealed class DataReaderValueTests : IDisposable
{
    private readonly string _root;

    public DataReaderValueTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"scdb-1024-{Guid.NewGuid():N}");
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

    private SubqueryContext Seed(string mode)
    {
        string path = Path.Combine(_root, mode == "single-file" ? $"sub_{Guid.NewGuid():N}.scdb" : $"sub_{Guid.NewGuid():N}");
        var context = new SubqueryContext(
            new DbContextOptionsBuilder<SubqueryContext>()
                .UseSharpCoreDB($"Data Source={path};Password=Subquery123;Cache=Shared")
                .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
                .Options);
        context.Database.EnsureCreated();
        context.Authors.AddRange(
            new SubqueryAuthor { Id = 1, Name = "ann" },
            new SubqueryAuthor { Id = 2, Name = "bob" });
        context.Posts.AddRange(
            new SubqueryPost { Id = 1, AuthorId = 1, Title = "first" },
            new SubqueryPost { Id = 2, AuthorId = 3, Title = "Title" });
        context.SaveChanges();
        return context;
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void FirstOrDefaultPerRow_AnswersTheNewestPostOrNull(string mode)
    {
        using var context = Seed(mode);

        var rows = context.Authors
            .OrderBy(a => a.Id)
            .Select(a => new
            {
                a.Name,
                First = context.Posts
                    .Where(p => p.AuthorId == a.Id)
                    .OrderBy(p => p.Id)
                    .Select(p => p.Title)
                    .FirstOrDefault(),
            })
            .ToList();

        Assert.Equal(2, rows.Count);
        Assert.Equal("ann", rows[0].Name);
        Assert.Equal("first", rows[0].First);
        Assert.Equal("bob", rows[1].Name);
        Assert.Null(rows[1].First);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void AStringValueThatReadsLikeItsColumnName_IsStillTheValue(string mode)
    {
        using var context = Seed(mode);

        var title = context.Posts.Where(p => p.Id == 2).Select(p => p.Title).Single();

        // The row's Title is the text "Title" — the column's own name. It used to be answered as NULL.
        Assert.Equal("Title", title);
    }
}

internal sealed class SubqueryAuthor
{
    public int Id { get; set; }

    public string? Name { get; set; }
}

internal sealed class SubqueryPost
{
    public int Id { get; set; }

    public int AuthorId { get; set; }

    public string? Title { get; set; }
}

internal sealed class SubqueryContext(DbContextOptions<SubqueryContext> options) : DbContext(options)
{
    public DbSet<SubqueryAuthor> Authors => Set<SubqueryAuthor>();

    public DbSet<SubqueryPost> Posts => Set<SubqueryPost>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<SubqueryAuthor>(builder =>
        {
            builder.ToTable("Authors");
            builder.HasKey(a => a.Id);
            builder.Property(a => a.Id).ValueGeneratedNever();
        });
        modelBuilder.Entity<SubqueryPost>(builder =>
        {
            builder.ToTable("Posts");
            builder.HasKey(p => p.Id);
            builder.Property(p => p.Id).ValueGeneratedNever();
        });
    }
}
