namespace SharpCoreDB.EntityFrameworkCore.Tests.Infrastructure;

using System.Globalization;
using SharpCoreDB.EntityFrameworkCore.Infrastructure;

/// <summary>
/// Pins the SQL literal both SaveChanges implementations write, for <see cref="SharpCoreDBDatabaseProvider"/> and
/// for the <see cref="SharpCoreDBRelationalDatabase"/> copy beside it. The formatter used the current culture's
/// <c>ToString()</c>, so on an nl-NL machine a <c>decimal</c> 2.5 was sent as <c>2,5</c> and the engine split the
/// VALUES tuple at the comma ("produced 4 values but 3 can be consumed" in <c>GeneratedColumnSaveChangesTests</c>).
/// Both copies must write the invariant literal whatever culture the process runs in.
/// </summary>
public sealed class SqlValueFormattingTests
{
    /// <summary>
    /// Every case runs against both formatters. The relational-database class is never instantiated by the provider
    /// (its <c>SaveChanges</c> is unreachable from a context), so without these two copies of every row the second
    /// formatter would stay at 0% and a culture regression there would go unseen.
    /// </summary>
    public static IEnumerable<object[]> Cases()
    {
        foreach (var formatter in new[] { typeof(SharpCoreDBDatabaseProvider), typeof(SharpCoreDBRelationalDatabase) })
        {
            foreach (var (value, literal) in Values)
            {
                yield return [formatter, value, literal];
            }
        }
    }

    /// <summary>
    /// One value per arm of the switch, with the literal it must produce under a comma-decimal culture:
    /// <c>2.5m</c>, <c>-1.25m</c> and <c>0.5d</c> are <see cref="IFormattable"/> (the culture-sensitive arm),
    /// <c>'x'</c> is not and takes the <c>ToString()</c> fallback, the rest pin the quoted/null/boolean arms.
    /// </summary>
    private static readonly (object? Value, string Literal)[] Values =
    [
        (2.5m, "2.5"),
        (-1.25m, "-1.25"),
        (0.5d, "0.5"),
        ('x', "x"),
        (null, "NULL"),
        (true, "1"),
        (false, "0"),
        ("O'Brien", "'O''Brien'"),
        (Guid.Parse("00000000-0000-0000-0000-000000000001"), "'00000000-0000-0000-0000-000000000001'"),
        (new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), "'2026-01-02T03:04:05.0000000Z'"),
        // Issue #924: the temporal types beside DateTime. Before they had an arm here, the IFormattable fallback
        // wrote an unquoted culture-formatted value: a DateOnly 06/01/2026 was parsed as a division (0) and a
        // DateTimeOffset lost its milliseconds and its offset.
        (new DateTimeOffset(2026, 6, 1, 12, 0, 0, 250, TimeSpan.FromHours(3)), "'2026-06-01T09:00:00.2500000Z'"),
        (new DateOnly(2026, 6, 1), "'2026-06-01'"),
        (new TimeOnly(12, 30, 15, 250), "'12:30:15.2500000'"),
        (new TimeSpan(1, 2, 3, 4, 500), "'1.02:03:04.5000000'"),
        // Issue #948: Half has no IFormattable form, so the culture-sensitive fallback wrote "0,5" on a comma-decimal
        // machine; it is a REAL and its literal is the invariant real it equals. A UInt128 is the zero-padded 39-digit
        // TEXT its mapping stores, quoted.
        ((Half)0.5, "0.5"),
        ((Half)(-2.25), "-2.25"),
        (UInt128.Parse("42", CultureInfo.InvariantCulture), "'000000000000000000000000000000000000042'"),
        (UInt128.MaxValue, "'340282366920938463463374607431768211455'"),
    ];

    [Theory]
    [MemberData(nameof(Cases))]
    public void FormatSqlValue_WritesTheInvariantLiteral(Type formatter, object? value, string expected)
    {
        var previous = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CommaDecimalCulture();
        try
        {
            Assert.Equal(expected, Format(formatter, value));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    // Built from the invariant culture rather than new CultureInfo("nl-NL") so the case needs no ICU data: only
    // the decimal separator has to differ for the old ToString() to write "2,5".
    private static CultureInfo CommaDecimalCulture()
    {
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.NumberFormat.NumberDecimalSeparator = ",";
        culture.NumberFormat.NumberGroupSeparator = ".";
        return culture;
    }

    private static string Format(Type formatter, object? value) => formatter == typeof(SharpCoreDBDatabaseProvider)
        ? SharpCoreDBDatabaseProvider.FormatSqlValue(value)
        : SharpCoreDBRelationalDatabase.FormatSqlValue(value);
}
