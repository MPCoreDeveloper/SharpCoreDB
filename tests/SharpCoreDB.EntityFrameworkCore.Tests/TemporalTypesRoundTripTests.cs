// <copyright file="TemporalTypesRoundTripTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore.Tests;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SharpCoreDB.EntityFrameworkCore;

/// <summary>
/// Issue #924 (follow-up of #922): the temporal types next to <see cref="DateTime"/> did not round-trip through
/// EF Core. A <see cref="DateTimeOffset"/> lost its milliseconds and matched nothing in a <c>Where</c>, and
/// <see cref="DateTimeOffset"/>?, <see cref="DateOnly"/>, <see cref="TimeOnly"/> and <see cref="TimeSpan"/> threw
/// <see cref="InvalidCastException"/> (String to …) on read: only <c>DateTimeOffset</c> in its non-nullable form had a
/// value converter, and the nullable form is a different CLR type. Every temporal type, plain and nullable, has to
/// survive save, read and a <c>Where</c> comparison on both layouts.
/// </summary>
public sealed class TemporalTypesRoundTripTests : IDisposable
{
    private static readonly DateTimeOffset At = new(2026, 6, 1, 12, 0, 0, 250, TimeSpan.FromHours(3));
    private static readonly DateOnly Day = new(2026, 6, 1);
    private static readonly TimeOnly Time = new(12, 30, 15, 250);
    private static readonly TimeSpan Span = new(1, 2, 3, 4, 500);
    private static readonly DateTime Utc = new(2026, 6, 1, 12, 0, 0, 250, DateTimeKind.Utc);

    private readonly string _root;

    public TemporalTypesRoundTripTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"scdb-ef924-{Guid.NewGuid():N}");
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

    [Theory]
    [InlineData("single-file")]
    [InlineData("directory")]
    public void EveryTemporalType_SavedThroughEfCore_ComesBackWithTheSameValue(string layout)
    {
        var path = NewPath(layout);
        using (var setup = CreateContext(path))
        {
            setup.Database.EnsureCreated();
        }

        using (var writer = CreateContext(path))
        {
            writer.Rows.Add(Row(1, filled: true));
            writer.SaveChanges();
        }

        using var reader = CreateContext(path);
        var loaded = reader.Rows.AsNoTracking().Single(row => row.Id == 1);

        Assert.Equal(At, loaded.At);
        Assert.Equal(At, loaded.AtOrNull);
        Assert.Equal(Day, loaded.Day);
        Assert.Equal(Day, loaded.DayOrNull);
        Assert.Equal(Time, loaded.Time);
        Assert.Equal(Time, loaded.TimeOrNull);
        Assert.Equal(Span, loaded.Span);
        Assert.Equal(Span, loaded.SpanOrNull);
        Assert.Equal(Utc, loaded.Utc);
        Assert.Equal(Utc, loaded.UtcOrNull);
    }

    [Theory]
    [InlineData("single-file")]
    [InlineData("directory")]
    public void NullableTemporalTypes_SavedAsNull_ComeBackAsNull(string layout)
    {
        var path = NewPath(layout);
        using (var setup = CreateContext(path))
        {
            setup.Database.EnsureCreated();
            setup.Rows.Add(Row(1, filled: false));
            setup.SaveChanges();
        }

        using var reader = CreateContext(path);
        var loaded = reader.Rows.AsNoTracking().Single(row => row.Id == 1);

        Assert.Null(loaded.AtOrNull);
        Assert.Null(loaded.DayOrNull);
        Assert.Null(loaded.TimeOrNull);
        Assert.Null(loaded.SpanOrNull);
        Assert.Null(loaded.UtcOrNull);
    }

    [Theory]
    [InlineData("single-file")]
    [InlineData("directory")]
    public void EveryTemporalType_InAWhereClause_MatchesTheValueThatWasSaved(string layout)
    {
        var path = NewPath(layout);
        using (var setup = CreateContext(path))
        {
            setup.Database.EnsureCreated();
            setup.Rows.Add(Row(1, filled: true));
            setup.SaveChanges();
        }

        using var reader = CreateContext(path);
        Assert.Equal(1, reader.Rows.Count(row => row.At == At));
        Assert.Equal(1, reader.Rows.Count(row => row.At.Equals(At)));
        Assert.Equal(1, reader.Rows.Count(row => row.AtOrNull == At));
        Assert.Equal(1, reader.Rows.Count(row => row.Day == Day));
        Assert.Equal(1, reader.Rows.Count(row => row.DayOrNull == Day));
        Assert.Equal(1, reader.Rows.Count(row => row.Time == Time));
        Assert.Equal(1, reader.Rows.Count(row => row.TimeOrNull == Time));
        Assert.Equal(1, reader.Rows.Count(row => row.Span == Span));
        Assert.Equal(1, reader.Rows.Count(row => row.SpanOrNull == Span));
        Assert.Equal(1, reader.Rows.Count(row => row.Utc == Utc));
        Assert.Equal(1, reader.Rows.Count(row => row.UtcOrNull == Utc));
    }

    private static TemporalRow Row(int id, bool filled) => new()
    {
        Id = id,
        At = filled ? At : default,
        AtOrNull = filled ? At : null,
        Day = filled ? Day : default,
        DayOrNull = filled ? Day : null,
        Time = filled ? Time : default,
        TimeOrNull = filled ? Time : null,
        Span = filled ? Span : default,
        SpanOrNull = filled ? Span : null,
        Utc = filled ? Utc : default,
        UtcOrNull = filled ? Utc : null,
    };

    private string NewPath(string layout)
    {
        var path = Path.Combine(_root, layout == "single-file" ? $"rows_{Guid.NewGuid():N}.scdb" : $"rows_{Guid.NewGuid():N}");
        if (layout != "single-file")
        {
            Directory.CreateDirectory(path);
        }

        return path;
    }

    private static TemporalRowContext CreateContext(string path) =>
        new(new DbContextOptionsBuilder<TemporalRowContext>()
            .UseSharpCoreDB($"Data Source={path};Password=Temporal123")
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);
}

public sealed class TemporalRow
{
    public int Id { get; set; }

    public DateTimeOffset At { get; set; }

    public DateTimeOffset? AtOrNull { get; set; }

    public DateOnly Day { get; set; }

    public DateOnly? DayOrNull { get; set; }

    public TimeOnly Time { get; set; }

    public TimeOnly? TimeOrNull { get; set; }

    public TimeSpan Span { get; set; }

    public TimeSpan? SpanOrNull { get; set; }

    public DateTime Utc { get; set; }

    public DateTime? UtcOrNull { get; set; }
}

internal sealed class TemporalRowContext(DbContextOptions<TemporalRowContext> options) : DbContext(options)
{
    public DbSet<TemporalRow> Rows => Set<TemporalRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TemporalRow>(builder =>
        {
            builder.ToTable("Rows");
            builder.HasKey(row => row.Id);
            builder.Property(row => row.Id).ValueGeneratedNever();
        });
    }
}
