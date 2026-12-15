using System;
using System.Globalization;
using LinqToDB;
using LinqToDB.Data;
using LinqToDB.Mapping;
using LinqToDB.SqlQuery;

namespace SharpCoreDB.Functional.Linq2DB;

using SharpCoreDB;
using DataType = LinqToDB.DataType;

/// <summary>
/// Custom mapping schema for SharpCoreDB type mappings.
/// Handles ULID, GUID, and other specialized types.
/// </summary>
public sealed class SharpCoreDBMappingSchema : MappingSchema
{
    /// <summary>
    /// The configuration name of this schema; it identifies the schema inside a combined one, so the adapter adds
    /// it to a caller's options exactly once.
    /// </summary>
    internal const string ConfigurationName = "SharpCoreDB";

    /// <summary>
    /// Gets the singleton instance of the SharpCoreDB mapping schema.
    /// </summary>
    public static readonly SharpCoreDBMappingSchema Instance = new();

    private SharpCoreDBMappingSchema() : base(ConfigurationName)
    {
        // === ULID Value Converter (critical for SQLite/linq2db parameter binding) ===
        // Simple SetConverter<string, Ulid> is insufficient for INSERT/parameter binding.
        // We register CLR → DataParameter (specifies DataType = NVarChar so SQLite provider knows how to bind as TEXT).
        // DB → CLR uses the direct converter.
        // This is the standard pattern from linq2db docs/discussions for custom scalar types like ULID.

        // Ulid → DB parameter (string stored as TEXT/NVarChar)
        // Use DataType.NVarChar (standard for string parameters in linq2db; SQLite maps it to TEXT affinity)
        SetConverter<Ulid, DataParameter>(ulid =>
            new DataParameter(null, ulid.ToString(), DataType.NVarChar));

        // string → Ulid (for SELECT/materialization)
        SetConverter<string, Ulid>(str => Ulid.Parse(str));

        // Nullable ULID support (fixed: use `ulid != null` instead of method group `.HasValue`)
        SetConverter<Ulid?, DataParameter>(ulid =>
            ulid != null
                ? new DataParameter(null, ulid.Value.ToString(), DataType.NVarChar)
                : new DataParameter(null, DBNull.Value, DataType.NVarChar));
        SetConverter<string?, Ulid?>(str => string.IsNullOrWhiteSpace(str) ? null : Ulid.Parse(str));

        // GUIDs as text in the hyphenated "D" form. A DataParameter (like the ULID one above) is what makes the SQLite
        // provider render the value as text: with only the CLR converter registered the parameter kept
        // DataType.Guid and the provider rendered it as a 16-byte blob literal (X'…'), which a TEXT column then
        // stored as the literal text and could not read back into a Guid. Guid → string must use the same form as
        // the parameter — up to 2.1.4 it used "N", so a value converted that way never matched a stored one.
        SetConverter<Guid, DataParameter>(guid =>
            new DataParameter(null, guid.ToString("D"), DataType.NVarChar));
        SetConverter<Guid, string>(guid => guid.ToString("D"));
        SetConverter<string, Guid>(str => Guid.Parse(str));

        // Dates are read and written with the invariant culture: up to 2.1.4 the current culture parsed them, so
        // under a non-Gregorian calendar (th-TH) the stored year 2026 read back as 1483. RoundtripKind keeps the
        // DateTimeKind that an "O" string carries ("Z" stays UTC) instead of converting it to local time.
        SetConverter<DateTime, string>(dt => dt.ToString("O", CultureInfo.InvariantCulture));
        SetConverter<string, DateTime>(str =>
            DateTime.Parse(str, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));

        // DateTimeOffset
        SetConverter<DateTimeOffset, string>(dto => dto.ToString("O", CultureInfo.InvariantCulture));
        SetConverter<string, DateTimeOffset>(str => DateTimeOffset.Parse(str, CultureInfo.InvariantCulture));

        // Boolean <-> integer for SQLite compatibility
        SetConverter<bool, int>(b => b ? 1 : 0);
        SetConverter<int, bool>(i => i != 0);

        // A long column is declared BIGINT. The SQLite dialect declares it INTEGER, which is 64-bit in SQLite but 32-bit
        // in SharpCoreDB unless DatabaseConfig.UseSqliteIntegerAffinity is set, so a table made by CreateTable<T>()
        // refused every long beyond the int range. Only the declared type changes: a column that already exists keeps
        // its type, and the engine-wide setting is left as it is, so no INTEGER column of an existing database is read
        // differently.
        SetDataType(typeof(long), new SqlDataType(DataType.Int64, typeof(long), "BIGINT"));
        SetDataType(typeof(long?), new SqlDataType(DataType.Int64, typeof(long?), "BIGINT"));

        // Binary remains as byte[] (BLOB) — handled natively by SQLite provider

        // Register as scalar type for additional provider hints
        // (AddScalarType helps the provider recognize the type; NVarChar maps to TEXT in SQLite provider)
        AddScalarType(typeof(Ulid), DataType.NVarChar);
    }

    /// <summary>
    /// Configures a custom type mapping.
    /// </summary>
    /// <typeparam name="TSource">Source type</typeparam>
    /// <typeparam name="TTarget">Target type</typeparam>
    /// <param name="toTarget">Conversion function to target</param>
    /// <param name="toSource">Conversion function to source</param>
    [Obsolete("Changes the process-wide Instance shared by every connection. Register the converters on your own " +
              "MappingSchema and add it with DataOptions.UseAdditionalMappingSchema; it takes priority over these defaults.")]
    public void ConfigureCustomMapping<TSource, TTarget>(
        Func<TSource, TTarget> toTarget,
        Func<TTarget, TSource> toSource)
    {
        SetConverter(toTarget);
        SetConverter(toSource);
    }
}
