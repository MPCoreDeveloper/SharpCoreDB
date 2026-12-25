// <copyright file="UtcDateTimeRoundTripTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore.Tests;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SharpCoreDB.EntityFrameworkCore;

/// <summary>
/// Issue #922: a <see cref="DateTime"/> with <see cref="DateTimeKind.Utc"/> saved through EF Core came back shifted by
/// the machine's UTC offset — 12:00Z read back as 14:00 with <c>Kind = Utc</c> on a UTC+2 machine — so
/// <c>Count(e =&gt; e.At == at)</c> answered 0 and <c>Count(e =&gt; e.At &lt; at.AddHours(-1))</c> answered 1 for a
/// lease that is not expired. A machine in UTC never sees it.
/// </summary>
public sealed class UtcDateTimeRoundTripTests : IDisposable
{
    private static readonly DateTime At = new(2026, 6, 1, 12, 0, 0, 250, DateTimeKind.Utc);

    private readonly string _root;

    public UtcDateTimeRoundTripTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"scdb-ef922-{Guid.NewGuid():N}");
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

    private static StampItemContext CreateContext(string path) =>
        new(new DbContextOptionsBuilder<StampItemContext>()
            .UseSharpCoreDB($"Data Source={path};Password=UtcDateTime123")
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);

    [Theory]
    [InlineData("single-file")]
    [InlineData("directory")]
    public void UtcDateTime_SavedThroughEfCore_ComesBackAsTheSameInstant(string layout)
    {
        var path = NewPath(layout);
        using (var setup = CreateContext(path))
        {
            setup.Database.EnsureCreated();
        }

        using (var writer = CreateContext(path))
        {
            writer.Items.Add(new StampItem { Id = 1, At = At });
            writer.SaveChanges();
        }

        using var reader = CreateContext(path);
        var loaded = reader.Items.AsNoTracking().Single(i => i.Id == 1);
        Assert.Equal(At, loaded.At);
        Assert.Equal(DateTimeKind.Utc, loaded.At.Kind);
    }

    [Theory]
    [InlineData("single-file")]
    [InlineData("directory")]
    public void UtcDateTime_InAWhereClause_MatchesTheInstantThatWasSaved(string layout)
    {
        var path = NewPath(layout);
        using (var setup = CreateContext(path))
        {
            setup.Database.EnsureCreated();
            setup.Items.Add(new StampItem { Id = 1, At = At });
            setup.SaveChanges();
        }

        using var reader = CreateContext(path);
        Assert.Equal(1, reader.Items.Count(e => e.At == At));
        Assert.Equal(0, reader.Items.Count(e => e.At < At.AddHours(-1)));
    }

    [Theory]
    [InlineData("single-file")]
    [InlineData("directory")]
    public void UtcDateTime_ExecuteUpdate_StoresTheSameInstant(string layout)
    {
        var path = NewPath(layout);
        using (var setup = CreateContext(path))
        {
            setup.Database.EnsureCreated();
            setup.Items.Add(new StampItem { Id = 1, At = At });
            setup.SaveChanges();
        }

        using (var writer = CreateContext(path))
        {
            writer.Items.Where(i => i.Id == 1).ExecuteUpdate(s => s.SetProperty(i => i.At, At.AddDays(1)));
        }

        using var reader = CreateContext(path);
        var loaded = reader.Items.AsNoTracking().Single(i => i.Id == 1);
        Assert.Equal(At.AddDays(1), loaded.At);
    }
}

public sealed class StampItem
{
    public int Id { get; set; }

    public DateTime At { get; set; }
}

internal sealed class StampItemContext(DbContextOptions<StampItemContext> options) : DbContext(options)
{
    public DbSet<StampItem> Items => Set<StampItem>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<StampItem>(builder =>
        {
            builder.ToTable("Items");
            builder.HasKey(i => i.Id);
            builder.Property(i => i.Id).ValueGeneratedNever();
            builder.Property(i => i.At);
        });
    }
}
