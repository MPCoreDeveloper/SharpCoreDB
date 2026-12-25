// <copyright file="MultiContextWriteTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore.Tests;

using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SharpCoreDB.EntityFrameworkCore;

/// <summary>
/// Issue #918: the EF Core provider opened one engine per connection (<c>DatabaseFactory.Create</c> in
/// <c>SharpCoreDBConnection.Open</c>), so two live <see cref="DbContext"/> instances on one database were two
/// engines writing one file — the report saw 6 of 10 rows on the single-file layout, lost rows on the directory
/// layout, and <c>ScdbCorruptionException</c> under parallel saves. One <c>DbContext</c> per request is the usual
/// ASP.NET Core setup, so this is the normal case. These cases pin the per-process engine: one engine per file, so
/// concurrent contexts share it and see each other's committed rows.
/// </summary>
public sealed class MultiContextWriteTests : IDisposable
{
    private readonly string _root;

    public MultiContextWriteTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"scdb-ef918-{Guid.NewGuid():N}");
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
        catch (IOException)
        {
            // cleanup best-effort
        }
    }

    private string NewPath(string layout)
    {
        var path = Path.Combine(_root, layout == "single-file" ? $"items_{Guid.NewGuid():N}.scdb" : $"items_{Guid.NewGuid():N}");
        if (layout != "single-file")
        {
            Directory.CreateDirectory(path);
        }

        return path;
    }

    private static WriteItemContext CreateContext(string path, bool cacheShared = false)
    {
        var connectionString = cacheShared
            ? $"Data Source={path};Password=TwoContexts123;Cache=Shared"
            : $"Data Source={path};Password=TwoContexts123";
        return new WriteItemContext(new DbContextOptionsBuilder<WriteItemContext>()
            .UseSharpCoreDB(connectionString)
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
    }

    private static void CreateSchema(string path)
    {
        using var setup = CreateContext(path);
        setup.Database.EnsureCreated();
    }

    [Theory]
    [InlineData("single-file")]
    [InlineData("directory")]
    public void TwoLiveContexts_SaveChangesInTurn_AllTenRowsSurviveReopen(string layout)
    {
        var path = NewPath(layout);
        CreateSchema(path);

        var saved = 0;
        var failed = new List<Exception>();
        using (var first = CreateContext(path))
        using (var second = CreateContext(path))
        {
            for (var id = 1; id <= 10; id++)
            {
                var context = id % 2 == 0 ? second : first;
                try
                {
                    context.Items.Add(new WriteItem { Id = id, Name = "item " + id });
                    context.SaveChanges();
                    saved++;
                }
                catch (Exception ex)
                {
                    failed.Add(ex);
                    context.ChangeTracker.Clear();
                }
            }
        }

        Assert.Empty(failed);
        Assert.Equal(10, saved);

        using var reader = CreateContext(path);
        var rows = reader.Items.AsNoTracking().OrderBy(i => i.Id).ToList();
        Assert.Equal(Enumerable.Range(1, 10), rows.Select(r => r.Id));
        Assert.Equal("item 5", rows.Single(r => r.Id == 5).Name);
    }

    [Theory]
    [InlineData("single-file")]
    [InlineData("directory")]
    public void TwoLiveContexts_OneSeesTheOthersCommittedRow(string layout)
    {
        var path = NewPath(layout);
        CreateSchema(path);

        using var first = CreateContext(path);
        using var second = CreateContext(path);
        first.Items.Add(new WriteItem { Id = 1, Name = "first" });
        first.SaveChanges();
        second.Items.Add(new WriteItem { Id = 2, Name = "second" });
        second.SaveChanges();

        // One engine per file: neither open context has a private copy of the table.
        Assert.Equal(2, second.Items.AsNoTracking().Count());
        Assert.Equal(2, first.Items.AsNoTracking().Count());
        Assert.Equal("first", second.Items.AsNoTracking().Single(i => i.Id == 1).Name);
    }

    [Theory]
    [InlineData("single-file")]
    [InlineData("directory")]
    public async Task TwentyParallelContexts_EachOwnContext_AllTwentyRowsSurvive(string layout)
    {
        var path = NewPath(layout);
        CreateSchema(path);

        var saved = 0;
        var failures = new ConcurrentBag<Exception>();
        await Task.WhenAll(Enumerable.Range(1, 20).Select(id => Task.Run(() =>
        {
            try
            {
                using var context = CreateContext(path);
                context.Items.Add(new WriteItem { Id = id, Name = "item " + id });
                context.SaveChanges();
                Interlocked.Increment(ref saved);
            }
            catch (Exception ex)
            {
                failures.Add(ex);
            }
        })));

        Assert.Empty(failures);
        Assert.Equal(20, saved);

        using var reader = CreateContext(path);
        var rows = reader.Items.AsNoTracking().OrderBy(i => i.Id).ToList();
        Assert.Equal(Enumerable.Range(1, 20), rows.Select(r => r.Id));
        Assert.Equal("item 7", rows.Single(r => r.Id == 7).Name);
    }

    [Theory]
    [InlineData("single-file")]
    [InlineData("directory")]
    public void TwoLiveContexts_WithCacheShared_AllTenRowsSurviveReopen(string layout)
    {
        // The reporter also tried Cache=Shared: the pool was created per connection, so it shared nothing.
        var path = NewPath(layout);
        CreateSchema(path);

        var saved = 0;
        using (var first = CreateContext(path, cacheShared: true))
        using (var second = CreateContext(path, cacheShared: true))
        {
            for (var id = 1; id <= 10; id++)
            {
                var context = id % 2 == 0 ? second : first;
                context.Items.Add(new WriteItem { Id = id, Name = "item " + id });
                context.SaveChanges();
                saved++;
            }
        }

        Assert.Equal(10, saved);
        using var reader = CreateContext(path, cacheShared: true);
        Assert.Equal(10, reader.Items.AsNoTracking().Count());
    }
}

public sealed class WriteItem
{
    public int Id { get; set; }

    public string Name { get; set; } = "";
}

internal sealed class WriteItemContext(DbContextOptions<WriteItemContext> options) : DbContext(options)
{
    public DbSet<WriteItem> Items => Set<WriteItem>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<WriteItem>(builder =>
        {
            builder.ToTable("Items");
            builder.HasKey(i => i.Id);
            builder.Property(i => i.Id).ValueGeneratedNever();
            builder.Property(i => i.Name);
        });
    }
}
