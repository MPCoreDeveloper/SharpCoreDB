using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using SharpCoreDB.EntityFrameworkCore.Query;

namespace SharpCoreDB.EntityFrameworkCore.Infrastructure;

/// <summary>
/// Customizes the EF Core model for SharpCoreDB.
/// </summary>
public sealed class SharpCoreDBModelCustomizer(ModelCustomizerDependencies dependencies)
    : RelationalModelCustomizer(dependencies)
{
    /// <inheritdoc />
    public override void Customize(ModelBuilder modelBuilder, DbContext context)
    {
        base.Customize(modelBuilder, context);

        modelBuilder
            .HasDbFunction(typeof(SharpCoreDBDbFunctionsExtensions)
                .GetMethod(nameof(SharpCoreDBDbFunctionsExtensions.GraphTraverse)))
            .HasName("GRAPH_TRAVERSE");

        // Automatically treat integer/long primary keys as server-generated.
        // This is the standard pattern used by the SQLite, MySQL, and PostgreSQL providers
        // so that "HasKey + int property" produces a generated value on insert.
        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            var pk = entityType.FindPrimaryKey();
            if (pk is null)
                continue;

            foreach (var property in pk.Properties)
            {
                if ((property.ClrType == typeof(int) || property.ClrType == typeof(long)) &&
                    property.ValueGenerated == ValueGenerated.Never)
                {
                    modelBuilder.Entity(entityType.ClrType)
                        .Property(property.Name)
                        .ValueGeneratedOnAdd();
                }
            }
        }

        // Harden DateTime support: convert DateTime <-> ISO-8601 string for storage.
        // This ensures reliable comparisons and avoids coercion/NRE issues in the provider.
        // Issue #922: the stored text is the UTC instant — a DATETIME column holds UTC, and the value read back
        // from such a column is the engine's ISO text without an offset ('2026-06-01 12:00:00.25'), which
        // RoundtripKind alone reads as Kind=Unspecified. Reading with ReadUtcDateTime keeps the instant AND the kind.
        var dateTimeConverter = new ValueConverter<DateTime, string>(
            v => v.ToUniversalTime().ToString("o"),
            v => ReadUtcDateTime(v));

        var dateTimeOffsetConverter = new ValueConverter<DateTimeOffset, string>(
            v => v.UtcDateTime.ToString("o"),
            v => ReadUtcDateTimeOffset(v));

        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entityType.GetProperties())
            {
                if (property.ClrType == typeof(DateTime) && property.GetValueConverter() is null)
                {
                    modelBuilder.Entity(entityType.ClrType)
                        .Property(property.Name)
                        .HasConversion(dateTimeConverter)
                        .HasColumnType("TEXT"); // Reliable TEXT (ISO-8601) storage like SQLite
                }
                else if (property.ClrType == typeof(DateTimeOffset) && property.GetValueConverter() is null)
                {
                    modelBuilder.Entity(entityType.ClrType)
                        .Property(property.Name)
                        .HasConversion(dateTimeOffsetConverter)
                        .HasColumnType("TEXT");
                }
            }
        }

        ApplyTemporalPeriods(modelBuilder);
    }

    /// <summary>
    /// Reads the date/time text a SharpCoreDB column returns as the UTC instant it denotes (issue #922). The engine
    /// stores a <c>DATETIME</c> value as UTC ticks and renders it as ISO text without an offset
    /// (<c>2026-06-01 12:00:00.25</c>); text that does carry an offset or a <c>Z</c> is converted to UTC. Without the
    /// <see cref="DateTimeKind.Unspecified"/> → <see cref="DateTimeKind.Utc"/> step a stored UTC value came back as
    /// an unspecified one, and <c>DateTime.UtcNow</c> read back never compared equal to what was saved.
    /// </summary>
    private static DateTime ReadUtcDateTime(string value)
    {
        var parsed = DateTime.Parse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind);
        return parsed.Kind switch
        {
            DateTimeKind.Utc => parsed,
            DateTimeKind.Local => parsed.ToUniversalTime(),
            _ => DateTime.SpecifyKind(parsed, DateTimeKind.Utc),
        };
    }

    /// <summary>The <see cref="DateTimeOffset"/> form of <see cref="ReadUtcDateTime"/>: offset-less text is UTC.</summary>
    private static DateTimeOffset ReadUtcDateTimeOffset(string value) =>
        new(ReadUtcDateTime(value), TimeSpan.Zero);

    /// <summary>
    /// Completes the period mapping declared with <c>HasPeriodStart()</c>/<c>HasPeriodEnd()</c> (issue #802): both
    /// columns are required as a pair, must be a date/time type outside the primary key, and are configured as
    /// database-generated and read-only — a value the user assigns is never sent in INSERT/UPDATE.
    /// </summary>
    private static void ApplyTemporalPeriods(ModelBuilder modelBuilder)
    {
        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            var (start, end) = FindPeriodProperties(entityType);
            if (start is null && end is null)
            {
                continue;
            }

            var (startProperty, endProperty) = RequirePeriodPair(entityType, start, end);
            entityType.SetAnnotation(SharpCoreDBTemporalPropertyExtensions.TemporalAnnotation, true);
            ConfigurePeriodProperty(modelBuilder, entityType.ClrType, startProperty.Name);
            ConfigurePeriodProperty(modelBuilder, entityType.ClrType, endProperty.Name);
        }
    }

    private static (IMutableProperty? Start, IMutableProperty? End) FindPeriodProperties(IMutableEntityType entityType)
    {
        IMutableProperty? start = null;
        IMutableProperty? end = null;
        foreach (var property in entityType.GetProperties())
        {
            var period = property.FindAnnotation(SharpCoreDBTemporalPropertyExtensions.PeriodAnnotation)?.Value as string;
            if (period == SharpCoreDBTemporalPropertyExtensions.PeriodStart)
            {
                start = property;
            }
            else if (period == SharpCoreDBTemporalPropertyExtensions.PeriodEnd)
            {
                end = property;
            }
        }

        return (start, end);
    }

    private static (IMutableProperty Start, IMutableProperty End) RequirePeriodPair(
        IMutableEntityType entityType,
        IMutableProperty? start,
        IMutableProperty? end)
    {
        if (start is null || end is null)
        {
            throw new InvalidOperationException(
                $"The temporal entity '{entityType.DisplayName()}' must map both period columns: call " +
                "HasPeriodStart() on one property and HasPeriodEnd() on another.");
        }

        ValidatePeriodProperty(entityType, start);
        ValidatePeriodProperty(entityType, end);
        if (start == end)
        {
            throw new InvalidOperationException(
                $"The temporal entity '{entityType.DisplayName()}' maps the same property as start and end period.");
        }

        return (start, end);
    }

    private static void ConfigurePeriodProperty(ModelBuilder modelBuilder, Type clrType, string propertyName)
    {
        var propertyBuilder = modelBuilder.Entity(clrType).Property(propertyName);
        propertyBuilder.ValueGeneratedOnAddOrUpdate();
        propertyBuilder.Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
        propertyBuilder.Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
    }

    private static void ValidatePeriodProperty(IReadOnlyEntityType entityType, IReadOnlyProperty property)
    {
        var clrType = Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType;
        if (clrType != typeof(DateTime) && clrType != typeof(DateTimeOffset))
        {
            throw new InvalidOperationException(
                $"The period column '{entityType.DisplayName()}.{property.Name}' must be a DateTime or " +
                $"DateTimeOffset, not {property.ClrType.Name}.");
        }

        if (property.IsPrimaryKey())
        {
            throw new InvalidOperationException(
                $"The period column '{entityType.DisplayName()}.{property.Name}' cannot be part of the primary key.");
        }
    }
}
