using System.Globalization;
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
            // Issue #1079: an owned type's key belongs to its owner (the ownership's FK, or the ordinal of a collection
            // row), so the loop leaves owned types alone. It also writes the facet on the property's metadata instead
            // of going through modelBuilder.Entity(entityType.ClrType): that call answers "cannot be configured as
            // non-owned because it has already been configured as owned" (an owned collection item) or "cannot be
            // added to the model because its CLR type has been configured as a shared type" (one CLR type owned by
            // two navigations), which took every such model out of the provider.
            if (entityType.FindOwnership() is not null)
            {
                continue;
            }

            var pk = entityType.FindPrimaryKey();
            if (pk is null)
                continue;

            foreach (var property in pk.Properties)
            {
                if ((property.ClrType == typeof(int) || property.ClrType == typeof(long)) &&
                    property.ValueGenerated == ValueGenerated.Never)
                {
                    ((IMutableProperty)property).ValueGenerated = ValueGenerated.OnAdd;
                }
            }
        }

        // Issue #945: a complex type's properties answer their bare name from GetColumnName() (two complex properties
        // with a same-named member collide: Address.PostalCode and Shipping.PostalCode both asked for "PostalCode"),
        // so the provider names the flattened way - Address_PostalCode, Shipping_PostalCode.
        // Issue #1082: a complex type mapped to JSON (ToJson()) is one column and its members are JSON properties of
        // that document - a flattened column name on them collides with the JSON property name EF refuses to share
        // ("cannot have both a column name ('Address_City') and a JSON property name ('City') configured"), so the
        // flattened naming skips them.
        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var complexProperty in entityType.GetComplexProperties())
            {
                if (complexProperty.ComplexType.IsMappedToJson())
                {
                    continue;
                }

                NameComplexTypeColumns(complexProperty.ComplexType, complexProperty.Name);
            }
        }

        // Harden DateTime support: convert the temporal CLR types <-> ISO-8601 string for storage.
        // This ensures reliable comparisons and avoids coercion/NRE issues in the provider.
        // Issue #922: the stored text is the UTC instant — a DATETIME column holds UTC, and the value read back
        // from such a column is the engine's ISO text without an offset ('2026-06-01 12:00:00.25'), which
        // RoundtripKind alone reads as Kind=Unspecified. Reading with ReadUtcDateTime keeps the instant AND the kind.
        // Issue #924: the temporal neighbours need the same treatment, each in its plain AND its nullable form. A
        // nullable value type is a different CLR type, so a converter registered for DateTimeOffset never applied to
        // DateTimeOffset? — the property kept the provider's raw mapping, the engine's text came back as a string,
        // and reading threw (InvalidCastException: String to DateTimeOffset / DateOnly / TimeOnly / TimeSpan).
        // DateOnly, TimeOnly and TimeSpan had no converter at all, which is how they hit the same cast.
        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entityType.EnumerateFlattenedProperties().Cast<IProperty>())
            {
                if (property.GetValueConverter() is not null)
                {
                    continue;
                }

                var converter = TemporalConverterFor(property.ClrType);
                if (converter is null)
                {
                    continue;
                }

                // Issue #1079: the converter is written on the property's metadata (the same facet HasConversion +
                // HasColumnType fill in), so an owned type's property no longer goes through
                // modelBuilder.Entity(entityType.ClrType) - the call that refused every owned model.
                var mutable = (IMutableProperty)property;
                mutable.SetValueConverter(converter);
                mutable.SetColumnType("TEXT"); // Reliable TEXT (ISO-8601) storage like SQLite
            }
        }

        ApplyVectorAutoLoad(modelBuilder);
        ApplyTemporalPeriods(modelBuilder);
    }

    /// <summary>
    /// Issue #1035: EF Core 11's "vector properties are not loaded by default" (<c>IsAutoLoaded = false</c>). A
    /// <c>float[]</c> property is the provider's <c>VECTOR</c> column: the default entity <c>SELECT</c> leaves the
    /// column out — a whole vector per row is the expensive part of the read — an explicit projection
    /// (<c>Select(d =&gt; new { d.Id, d.Embedding })</c>) asks for it, and the column stays usable in
    /// <c>WHERE</c>/<c>ORDER BY</c> because those reference the column without projecting it. The facet is filled in
    /// only where the consumer has not configured it, so a consumer's own <c>property.IsAutoLoaded = true</c> wins.
    /// </summary>
    /// <param name="modelBuilder">The model builder being customized.</param>
    private static void ApplyVectorAutoLoad(ModelBuilder modelBuilder)
    {
        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            foreach (var property in entityType.EnumerateFlattenedProperties().Cast<IMutableProperty>())
            {
                if (property.ClrType != typeof(float[]))
                {
                    continue;
                }

                // EF 11 stores IsAutoLoaded as a facet with a configuration source: honour an explicit configuration.
                if ((property as IConventionProperty)?.GetIsAutoLoadedConfigurationSource() is not null)
                {
                    continue;
                }

                property.IsAutoLoaded = false;
            }
        }
    }

    /// <summary>
    /// The value converter for a temporal CLR type — the plain form or its <see cref="Nullable{T}"/> (issues #922
    /// and #924), or <c>null</c> for any other type. The text written is ISO-8601: the UTC instant for
    /// <see cref="DateTime"/> and <see cref="DateTimeOffset"/>, <c>yyyy-MM-dd</c> for <see cref="DateOnly"/>,
    /// <c>HH:mm:ss.fffffff</c> for <see cref="TimeOnly"/> and the invariant round-trip form for
    /// <see cref="TimeSpan"/>. Text keeps every digit the value had, so milliseconds survive where a DATETIME column
    /// would round them.
    /// </summary>
    private static ValueConverter? TemporalConverterFor(Type clrType)
    {
        var underlying = Nullable.GetUnderlyingType(clrType);
        var nullable = underlying is not null;
        var type = underlying ?? clrType;

        if (type == typeof(DateTime))
        {
            return nullable ? NullableDateTimeConverter : DateTimeConverter;
        }

        if (type == typeof(DateTimeOffset))
        {
            return nullable ? NullableDateTimeOffsetConverter : DateTimeOffsetConverter;
        }

        if (type == typeof(DateOnly))
        {
            return nullable ? NullableDateOnlyConverter : DateOnlyConverter;
        }

        if (type == typeof(TimeOnly))
        {
            return nullable ? NullableTimeOnlyConverter : TimeOnlyConverter;
        }

        if (type == typeof(TimeSpan))
        {
            return nullable ? NullableTimeSpanConverter : TimeSpanConverter;
        }

        return null;
    }

    private static readonly ValueConverter<DateTime, string> DateTimeConverter = new(
        v => v.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture),
        v => ReadUtcDateTime(v));

    private static readonly ValueConverter<DateTime?, string?> NullableDateTimeConverter = new(
        v => v.HasValue ? v.Value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture) : null,
        v => v == null ? null : ReadUtcDateTime(v));

    private static readonly ValueConverter<DateTimeOffset, string> DateTimeOffsetConverter = new(
        v => v.UtcDateTime.ToString("o", CultureInfo.InvariantCulture),
        v => ReadUtcDateTimeOffset(v));

    private static readonly ValueConverter<DateTimeOffset?, string?> NullableDateTimeOffsetConverter = new(
        v => v.HasValue ? v.Value.UtcDateTime.ToString("o", CultureInfo.InvariantCulture) : null,
        v => v == null ? null : ReadUtcDateTimeOffset(v));

    private static readonly ValueConverter<DateOnly, string> DateOnlyConverter = new(
        v => v.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        v => DateOnly.Parse(v, CultureInfo.InvariantCulture));

    private static readonly ValueConverter<DateOnly?, string?> NullableDateOnlyConverter = new(
        v => v.HasValue ? v.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null,
        v => v == null ? null : DateOnly.Parse(v, CultureInfo.InvariantCulture));

    private static readonly ValueConverter<TimeOnly, string> TimeOnlyConverter = new(
        v => v.ToString("HH:mm:ss.fffffff", CultureInfo.InvariantCulture),
        v => TimeOnly.Parse(v, CultureInfo.InvariantCulture));

    private static readonly ValueConverter<TimeOnly?, string?> NullableTimeOnlyConverter = new(
        v => v.HasValue ? v.Value.ToString("HH:mm:ss.fffffff", CultureInfo.InvariantCulture) : null,
        v => v == null ? null : TimeOnly.Parse(v, CultureInfo.InvariantCulture));

    private static readonly ValueConverter<TimeSpan, string> TimeSpanConverter = new(
        v => v.ToString("c", CultureInfo.InvariantCulture),
        v => TimeSpan.Parse(v, CultureInfo.InvariantCulture));

    private static readonly ValueConverter<TimeSpan?, string?> NullableTimeSpanConverter = new(
        v => v.HasValue ? v.Value.ToString("c", CultureInfo.InvariantCulture) : null,
        v => v == null ? null : TimeSpan.Parse(v, CultureInfo.InvariantCulture));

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
        foreach (var property in entityType.EnumerateFlattenedProperties().Cast<IMutableProperty>())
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

    /// <summary>
    /// Issue #945: names a complex type's columns the flattened way (<c>Address_PostalCode</c>, and nested levels
    /// joined with <c>_</c>), because <c>GetColumnName()</c> answers the bare property name for them and two complex
    /// properties with a same-named member would share one column. A nested complex type that is mapped to JSON
    /// (<c>ToJson()</c>, issue #1082) is skipped: it is one column whose members are JSON properties.
    /// </summary>
    /// <param name="complexType">The complex type whose properties get the prefix.</param>
    /// <param name="prefix">The complex property's name (the flattened prefix).</param>
    private static void NameComplexTypeColumns(IMutableTypeBase complexType, string prefix)
    {
        foreach (var property in complexType.GetProperties())
        {
            property.SetColumnName($"{prefix}_{property.Name}");
        }

        foreach (var nested in complexType.GetComplexProperties())
        {
            if (nested.ComplexType.IsMappedToJson())
            {
                continue;
            }

            NameComplexTypeColumns(nested.ComplexType, $"{prefix}_{nested.Name}");
        }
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
