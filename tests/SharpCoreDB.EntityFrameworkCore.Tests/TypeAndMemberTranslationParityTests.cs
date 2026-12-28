// <copyright file="TypeAndMemberTranslationParityTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore.Tests;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SharpCoreDB.EntityFrameworkCore;
using SharpCoreDB.EntityFrameworkCore.Query;
using SharpCoreDB.EntityFrameworkCore.Storage;
using System.Globalization;

/// <summary>
/// Issue #948 (spec 014 FR-6): the EF Core 11 type and member/method translation parity. <see cref="Half"/> maps to
/// REAL and <see cref="UInt128"/> to a zero-padded 39-digit TEXT (so SQL ordering is the numeric ordering), the
/// <see cref="TimeOnly"/> components and the <see cref="DateTimeOffset"/> parts translate to the engine's
/// <c>strftime</c>, the <c>Parse</c> family translates to <c>CAST</c>, <c>EF.Functions.DateTrunc</c> to
/// <c>strftime</c> (and a named refusal for the parts it cannot express), and <c>byte[].Any()</c> to
/// <c>LENGTH(col) &gt; 0</c>. Each translation is pinned both by what <c>ToQueryString()</c> prints and by the rows it
/// answers on both database layouts.
/// </summary>
public sealed class TypeAndMemberTranslationParityTests : IDisposable
{
    private static readonly UInt128 BigValue = UInt128.Parse("100000000000000000000", CultureInfo.InvariantCulture);

    private readonly string _root;

    public TypeAndMemberTranslationParityTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"scdb-ef948-{Guid.NewGuid():N}");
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
        var path = Path.Combine(
            _root,
            layout == "single-file" ? $"rows_{Guid.NewGuid():N}.scdb" : $"rows_{Guid.NewGuid():N}");
        if (layout != "single-file")
        {
            Directory.CreateDirectory(path);
        }

        return path;
    }

    private static ParityContext CreateContext(string path) => new(
        new DbContextOptionsBuilder<ParityContext>()
            .UseSharpCoreDB($"Data Source={path};Password=Parity1234")
            .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
            .Options);

    /// <summary>
    /// Four rows: halves, 128-bit values across the ordering (10 &lt; 42 &lt; 10^20 &lt; MaxValue), codes.
    /// </summary>
    private static ParityRow[] SeedRows() =>
    [
        new ParityRow
        {
            Id = 1,
            Half = (Half)0.5,
            Big = (UInt128)42,
            Code = "7",
            Amount = "1.25",
            Time = new TimeOnly(12, 30, 15, 250),
            At = new DateTimeOffset(2026, 6, 1, 12, 0, 0, 250, TimeSpan.FromHours(3)),
            Instant = new DateTime(2026, 6, 15, 10, 20, 30, DateTimeKind.Utc),
            Data = [1, 2, 3],
        },
        new ParityRow
        {
            Id = 2,
            Half = (Half)1.5,
            Big = (UInt128)10,
            Code = "3",
            Amount = "2.50",
            Time = new TimeOnly(1, 5, 9),
            At = new DateTimeOffset(2025, 1, 2, 3, 4, 5, TimeSpan.Zero),
            Instant = new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            Data = [],
        },
        new ParityRow
        {
            Id = 3,
            Half = (Half)(-2.25),
            Big = BigValue,
            Code = "x",
            Amount = "0.5",
            Time = new TimeOnly(23, 59, 59),
            At = new DateTimeOffset(2026, 6, 1, 9, 0, 0, TimeSpan.Zero),
            Instant = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc),
            Data = [9],
        },
        new ParityRow
        {
            Id = 4,
            Half = Half.MaxValue,
            Big = UInt128.MaxValue,
            Code = "12",
            Amount = "3",
            Time = new TimeOnly(0, 0, 0),
            At = new DateTimeOffset(2026, 7, 4, 5, 6, 7, TimeSpan.Zero),
            Instant = new DateTime(2026, 7, 4, 5, 6, 7, DateTimeKind.Utc),
            Data = null,
        },
    ];

    private ParityContext Seed(string layout)
    {
        var context = CreateContext(NewPath(layout));
        context.Database.EnsureCreated();
        context.Rows.AddRange(SeedRows());
        context.SaveChanges();
        return context;
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void Half_RoundTrips(string layout)
    {
        using var context = Seed(layout);

        var values = context.Rows.AsNoTracking().OrderBy(r => r.Id).Select(r => r.Half).ToList();

        Assert.Equal([(Half)0.5, (Half)1.5, (Half)(-2.25), Half.MaxValue], values);

        // The mapping is half -> REAL: the DDL asks for REAL and a REAL column holds a double the model narrows.
        Assert.Equal("REAL", context.Model.FindEntityType(typeof(ParityRow))!.FindProperty(nameof(ParityRow.Half))!
            .GetColumnType());

        // The filter runs in SQL over the REAL column.
        Assert.Equal(
            [2, 4],
            context.Rows.Where(r => r.Half >= (Half)1.5).OrderBy(r => r.Id).Select(r => r.Id).ToList());
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void UInt128_RoundTrips(string layout)
    {
        using var context = Seed(layout);

        var values = context.Rows.AsNoTracking().OrderBy(r => r.Id).Select(r => r.Big).ToList();

        Assert.Equal([(UInt128)42, (UInt128)10, BigValue, UInt128.MaxValue], values);
        Assert.Equal("TEXT", context.Model.FindEntityType(typeof(ParityRow))!.FindProperty(nameof(ParityRow.Big))!
            .GetColumnType());
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void UInt128_OrderInSql_IsTheNumericOrder(string layout)
    {
        using var context = Seed(layout);

        // 10 < 42 < 10^20 < 2^128-1. As plain text "100000000000000000000" would sort before "42"; zero-padded to
        // the 39 digits of UInt128.MaxValue the stored text sorts the way the numbers do.
        var ordered = context.Rows.OrderBy(r => r.Big).Select(r => r.Id).ToList();
        Assert.Equal([2, 1, 3, 4], ordered);

        var query = context.Rows.Where(r => r.Big > (UInt128)20).OrderBy(r => r.Big);
        Assert.Equal([1, 3, 4], query.Select(r => r.Id).ToList());

        // The literal the statement carries is the 39-digit padded text, which is what makes the lexicographic
        // comparison in the engine the numeric one (a captured variable travels as a parameter, so the constant here).
        string sql = context.Rows.Where(r => r.Big == (UInt128)42).ToQueryString();
        Assert.Contains("'000000000000000000000000000000000000042'", sql);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void TimeOnly_Components_TranslateToStrftimeCastToInteger(string layout)
    {
        using var context = Seed(layout);

        var query = context.Rows.OrderBy(r => r.Id)
            .Select(r => new { r.Id, r.Time.Hour, r.Time.Minute, r.Time.Second });
        string sql = query.ToQueryString();

        Assert.Contains("CAST(strftime('%H',", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CAST(strftime('%M',", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CAST(strftime('%S',", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("AS INTEGER)", sql, StringComparison.OrdinalIgnoreCase);

        var rows = query.ToList();
        Assert.Equal([12, 1, 23, 0], rows.Select(r => r.Hour));
        Assert.Equal([30, 5, 59, 0], rows.Select(r => r.Minute));
        Assert.Equal([15, 9, 59, 0], rows.Select(r => r.Second));

        // And in a predicate: the rows whose time is in the afternoon.
        Assert.Equal([1, 3], context.Rows.Where(r => r.Time.Hour >= 12).OrderBy(r => r.Id).Select(r => r.Id).ToList());
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void DateTimeOffsetParts_TranslateToStrftime(string layout)
    {
        using var context = Seed(layout);

        var query = context.Rows.OrderBy(r => r.Id)
            .Select(r => new { r.Id, r.At.UtcDateTime, r.At.DateTime, r.At.LocalDateTime });
        string sql = query.ToQueryString();

        Assert.Contains("strftime('%Y-%m-%dT%H:%M:%f0000Z',", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("'localtime'", sql, StringComparison.OrdinalIgnoreCase);

        var rows = query.ToList();
        var utc = new DateTime(2026, 6, 1, 9, 0, 0, 250, DateTimeKind.Utc);
        Assert.Equal(utc, rows[0].UtcDateTime);
        // The store keeps the UTC instant and no offset, so the clock face and the UTC instant are the same value.
        Assert.Equal(utc, rows[0].DateTime);
        Assert.Equal(TimeZoneInfo.ConvertTimeFromUtc(utc, TimeZoneInfo.Local), rows[0].LocalDateTime);
        Assert.Equal(new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Utc), rows[1].UtcDateTime);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void DateTimeOffset_ToOffset_KeepsTheInstant_AndOffsetIsTheZeroConstant(string layout)
    {
        using var context = Seed(layout);

        // ToOffset changes only the offset label, which this store does not keep: the column's instant is the answer.
        var shifted = context.Rows.Where(r => r.Id == 1)
            .Select(r => r.At.ToOffset(TimeSpan.FromHours(-5)))
            .Single();
        Assert.Equal(new DateTimeOffset(2026, 6, 1, 9, 0, 0, 250, TimeSpan.Zero), shifted);

        // dto.Offset answers the constant zero the store implies, so Offset.TotalMinutes folds to 0.0.
        var minutes = context.Rows.OrderBy(r => r.Id).Select(r => r.At.Offset.TotalMinutes).ToList();
        Assert.All(minutes, value => Assert.Equal(0.0, value));
        Assert.Equal(4, context.Rows.Count(r => r.At.Offset.TotalMinutes == 0));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void NewDateTimeOffset_TranslatesTheInstantTheArgumentsDenote(string layout)
    {
        using var context = Seed(layout);

        // new DateTimeOffset(dateTime, offset): dateTime is the clock face at that offset, so the instant is
        // dateTime - offset — 10:20:30 at +02:00 is 08:20:30 UTC, written as the provider's round-trip text. The
        // constructor is in a predicate, where EF must translate it (an outermost projection is evaluated by EF
        // client-side, which would pass without the translator).
        var shifted = context.Rows.Where(r =>
            new DateTimeOffset(r.Instant, TimeSpan.FromHours(2)) ==
            new DateTimeOffset(2026, 6, 15, 8, 20, 30, TimeSpan.Zero));
        string sql = shifted.ToQueryString();
        Assert.Contains("strftime('%Y-%m-%dT%H:%M:%f0000Z',", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("'-120 minutes'", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Equal([1], shifted.Select(r => r.Id).ToList());

        // new DateTimeOffset(dateTime): an offset-less/UTC DateTime is read as UTC, as this provider stores it.
        var plain = context.Rows.Where(r =>
            new DateTimeOffset(r.Instant) == new DateTimeOffset(2026, 6, 15, 10, 20, 30, TimeSpan.Zero));
        Assert.Equal([1], plain.Select(r => r.Id).ToList());
    }

    /// <summary>
    /// Issue #948: the reader half of the parity work. The engine answers a computed integer as a <see cref="long"/>
    /// and a date/time expression as text; EF asks the reader for the type the mapping names. The reader converts
    /// instead of throwing, and a value already of the asked type is returned untouched.
    /// </summary>
    [Fact]
    public void GetFieldValue_CoercesTheEngineValueToTheTypeEfAsksFor()
    {
        var rows = new List<Dictionary<string, object>>
        {
            new()
            {
                ["Count"] = 12L,
                ["When"] = "2026-06-01T09:00:00.2500000Z",
                ["Real"] = 1.5d,
                ["Big"] = "000000000000000000000000000000000000042",
                ["Name"] = "ann",
            },
        };
        using var reader = new SharpCoreDBDataReader(rows);

        Assert.True(reader.Read());
        Assert.Equal(12, reader.GetFieldValue<int>(0));
        Assert.Equal(12L, reader.GetFieldValue<long>(0));
        Assert.Equal(new DateTime(2026, 6, 1, 9, 0, 0, 250, DateTimeKind.Utc), reader.GetFieldValue<DateTime>(1));
        Assert.Equal((Half)1.5, reader.GetFieldValue<Half>(2));
        Assert.Equal((UInt128)42, reader.GetFieldValue<UInt128>(3));
        Assert.Equal("ann", reader.GetFieldValue<string>(4));
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void ParseFamily_TranslatesToCast(string layout)
    {
        using var context = Seed(layout);

        // int.Parse(e.Code) > 5 => CAST(e.Code AS INTEGER) > 5
        var query = context.Rows.Where(r => int.Parse(r.Code!) > 5).OrderBy(r => r.Id);
        string sql = query.ToQueryString();
        Assert.Contains("CAST(", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("AS INTEGER", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Equal([1, 4], query.Select(r => r.Id).ToList());

        // The engine's CAST follows SQLite: text that is not a number converts to 0 instead of raising, so row 3
        // ("x") is 0 and row 2 ("3") is 3 — neither matches > 5. (Pinned because SQL Server's CAST would raise here;
        // the matrix row for issue #948 records the divergence.)
        Assert.Equal(3, context.Rows.Where(r => int.Parse(r.Code!) == 0).Select(r => r.Id).Single());

        // The rest of the family keeps its own cast target: long -> INTEGER, decimal -> DECIMAL.
        var longs = context.Rows.Where(r => long.Parse(r.Code!) > 2).OrderBy(r => r.Id);
        Assert.Equal([1, 2, 4], longs.Select(r => r.Id).ToList());
        var decimalQuery = context.Rows.Where(r => decimal.Parse(r.Amount!) > 2m).OrderBy(r => r.Id);
        Assert.Contains("AS DECIMAL", decimalQuery.ToQueryString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal([2, 4], decimalQuery.Select(r => r.Id).ToList());
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void DateTrunc_TranslatesToStrftime_AndRefusesThePartsTheEngineCannotExpress(string layout)
    {
        using var context = Seed(layout);

        // EF.Functions.DateTrunc("month", r.Instant) => strftime('%Y-%m-01T00:00:00.0000000Z', r.Instant)
        var month = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        var query = context.Rows.Where(r => EF.Functions.DateTrunc("month", r.Instant) == month).OrderBy(r => r.Id);
        Assert.Contains(
            "strftime('%Y-%m-01T00:00:00.0000000Z',", query.ToQueryString(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal([1, 3], query.Select(r => r.Id).ToList());

        // And the truncated value comes back as a date/time: the day of every row.
        var days = context.Rows.OrderBy(r => r.Id).Select(r => EF.Functions.DateTrunc("day", r.Instant)).ToList();
        Assert.Equal(new DateTime(2026, 6, 15, 0, 0, 0, DateTimeKind.Utc), days[0]);
        Assert.Equal(new DateTime(2025, 1, 2, 0, 0, 0, DateTimeKind.Utc), days[1]);
        Assert.Contains(
            "strftime('%Y-%m-%dT00:00:00.0000000Z',",
            context.Rows.Select(r => EF.Functions.DateTrunc("day", r.Instant)).ToQueryString(),
            StringComparison.OrdinalIgnoreCase);

        // The parts the engine's strftime cannot truncate are refused by name, not emitted as SQL the engine would
        // answer with NULL.
        var refused = Assert.ThrowsAny<Exception>(
            () => context.Rows.Where(r => EF.Functions.DateTrunc("week", r.Instant) > month).ToList());
        Assert.Contains("not supported by SharpCoreDB", refused.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("directory")]
    [InlineData("single-file")]
    public void ByteArrayAny_TranslatesToLengthGreaterThanZero(string layout)
    {
        using var context = Seed(layout);

        var query = context.Rows.Where(r => r.Data!.Any()).OrderBy(r => r.Id);
        string sql = query.ToQueryString();

        Assert.Contains("LENGTH(", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("> 0", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Equal([1, 3], query.Select(r => r.Id).ToList());

        // An empty blob is not non-empty, and a NULL blob is not either: LENGTH(NULL) > 0 is NULL, which filters.
        Assert.Equal([2, 4], context.Rows.Where(r => !r.Data!.Any()).OrderBy(r => r.Id).Select(r => r.Id).ToList());
    }
}

/// <summary>Issue #948: one row with every type and member the parity work covers.</summary>
public sealed class ParityRow
{
    /// <summary>Gets or sets the primary key.</summary>
    public int Id { get; set; }

    /// <summary>Gets or sets the half-precision value (REAL column).</summary>
    public Half Half { get; set; }

    /// <summary>Gets or sets the 128-bit value (39-digit zero-padded TEXT column).</summary>
    public UInt128 Big { get; set; }

    /// <summary>Gets or sets the integer-as-text code the <c>Parse</c> family casts.</summary>
    public string? Code { get; set; }

    /// <summary>Gets or sets the decimal-as-text amount.</summary>
    public string? Amount { get; set; }

    /// <summary>Gets or sets the time of day whose components translate through <c>strftime</c>.</summary>
    public TimeOnly Time { get; set; }

    /// <summary>Gets or sets the instant whose parts translate through <c>strftime</c>.</summary>
    public DateTimeOffset At { get; set; }

    /// <summary>Gets or sets the UTC instant <c>EF.Functions.DateTrunc</c> truncates.</summary>
    public DateTime Instant { get; set; }

    /// <summary>Gets or sets the blob <c>Any()</c> tests for being non-empty.</summary>
    public byte[]? Data { get; set; }
}

/// <summary>Issue #948: the context of <see cref="TypeAndMemberTranslationParityTests"/>.</summary>
internal sealed class ParityContext(DbContextOptions<ParityContext> options) : DbContext(options)
{
    /// <summary>Gets the rows.</summary>
    public DbSet<ParityRow> Rows => Set<ParityRow>();

    /// <inheritdoc />
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<ParityRow>(builder =>
        {
            builder.ToTable("Rows");
            builder.HasKey(row => row.Id);
            builder.Property(row => row.Id).ValueGeneratedNever();
        });
    }
}
