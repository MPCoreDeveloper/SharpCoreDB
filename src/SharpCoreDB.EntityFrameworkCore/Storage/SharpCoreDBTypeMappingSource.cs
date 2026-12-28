using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using System.Reflection;

// Issue #1035: the provider's own plumbing of the experimental vector API (SCDB9105) - the opt-in warning is for the
// consumer, not for the code that implements the API.
#pragma warning disable SCDB9105

namespace SharpCoreDB.EntityFrameworkCore.Storage;

/// <summary>
/// Type mapping source for SharpCoreDB.
/// Maps .NET types to SharpCoreDB SQL types (INTEGER, TEXT, REAL, DATETIME, etc.).
/// </summary>
public class SharpCoreDBTypeMappingSource : RelationalTypeMappingSource
{
    // Custom Guid mapping that always stores Guids as canonical strings (D format).
    // This is critical for reliable INSERT/UPDATE of Guid PKs and FKs (CompanyId etc.)
    // in a text-oriented engine. The converter ensures .NET Guid <-> string roundtrips correctly
    // on both read and write paths.
    private static readonly ValueConverter<Guid, string> _guidConverter =
        new(v => v.ToString("D"), v => Guid.Parse(v));

    private static readonly RelationalTypeMapping _guidMapping =
        new StringTypeMapping("TEXT", System.Data.DbType.String);

    /// <summary>Issue #1082: the mapping of the JSON column of a structural type mapped with <c>ToJson()</c>.</summary>
    private static readonly SharpCoreDBJsonTypeMapping _jsonMapping = new();

    private static readonly Dictionary<Type, RelationalTypeMapping> _typeMappings = new()
    {
        [typeof(int)] = new IntTypeMapping("INTEGER"),
        [typeof(long)] = new LongTypeMapping("LONG"),
        [typeof(string)] = new StringTypeMapping("TEXT", System.Data.DbType.String),
        [typeof(bool)] = new BoolTypeMapping("BOOLEAN"),
        [typeof(double)] = new DoubleTypeMapping("REAL"),
        [typeof(float)] = new FloatTypeMapping("REAL"),
        [typeof(decimal)] = new DecimalTypeMapping("DECIMAL"),
        [typeof(DateTime)] = new DateTimeTypeMapping("DATETIME"),
        [typeof(DateTimeOffset)] = new DateTimeOffsetTypeMapping("DATETIME"),
        [typeof(TimeSpan)] = new TimeSpanTypeMapping("TEXT"),
        [typeof(DateOnly)] = new DateOnlyTypeMapping("TEXT"),
        [typeof(TimeOnly)] = new TimeOnlyTypeMapping("TEXT"),
        [typeof(byte[])] = new ByteArrayTypeMapping("BLOB"),
        [typeof(byte)] = new ByteTypeMapping("INTEGER"),
        [typeof(short)] = new ShortTypeMapping("INTEGER"),
        [typeof(sbyte)] = new SByteTypeMapping("INTEGER"),
        [typeof(ushort)] = new UShortTypeMapping("INTEGER"),
        [typeof(uint)] = new UIntTypeMapping("INTEGER"),
        [typeof(ulong)] = new ULongTypeMapping("LONG"),
        [typeof(char)] = new CharTypeMapping("TEXT"),
        // Issue #948: parity with EF Core 11's SQLite provider — Half as REAL and UInt128 as a zero-padded 39-digit
        // TEXT, so the lexical order of the stored text is the numeric order.
        [typeof(Half)] = new HalfTypeMapping(),
        [typeof(UInt128)] = new UInt128TypeMapping(),
        [typeof(float[])] = new FloatArrayVectorTypeMapping()
    };

    /// <summary>
    /// Initializes a new instance of the SharpCoreDBTypeMappingSource class.
    /// </summary>
    public SharpCoreDBTypeMappingSource(TypeMappingSourceDependencies dependencies, RelationalTypeMappingSourceDependencies relationalDependencies)
        : base(dependencies, relationalDependencies)
    {
    }

    /// <inheritdoc />
    protected override RelationalTypeMapping? FindMapping(in RelationalTypeMappingInfo mappingInfo)
    {
        var clrType = mappingInfo.ClrType;

        // Issue #1082: a structural type mapped to JSON (ComplexProperty(..., b => b.ToJson())) is one column. EF Core
        // asks for that column's mapping with JsonTypePlaceholder as the CLR type and the container's column type (when
        // one is configured) as the store type; the engine's declared json column type of issue #957 is the answer
        // unless the consumer named another store type.
        if (clrType == typeof(JsonTypePlaceholder))
        {
            return mappingInfo.StoreTypeNameBase is null
                || mappingInfo.StoreTypeNameBase.Equals(
                    SharpCoreDBJsonTypeMapping.StoreTypeName, StringComparison.OrdinalIgnoreCase)
                ? _jsonMapping
                : null;
        }

        if (clrType != null && _typeMappings.TryGetValue(clrType, out var mapping))
        {
            return mapping;
        }

        if (mappingInfo.StoreTypeName != null)
        {
            return mappingInfo.StoreTypeName.ToUpperInvariant() switch
            {
                "INTEGER" => new IntTypeMapping("INTEGER"),
                "LONG" => new LongTypeMapping("LONG"),
                "TEXT" => new StringTypeMapping("TEXT", System.Data.DbType.String),
                "BOOLEAN" => new BoolTypeMapping("BOOLEAN"),
                "REAL" => new DoubleTypeMapping("REAL"),
                "DECIMAL" => new DecimalTypeMapping("DECIMAL"),
                "DATETIME" => new DateTimeTypeMapping("DATETIME"),
                "GUID" => _guidMapping,
                "ULID" => new StringTypeMapping("ULID", System.Data.DbType.String),
                "BLOB" => new ByteArrayTypeMapping("BLOB"),
                "FLOAT" => new FloatTypeMapping("REAL"),
                "VECTOR" => new FloatArrayVectorTypeMapping(),
                _ => null
            };
        }

        return base.FindMapping(mappingInfo);
    }

    /// <inheritdoc />
    /// <summary>
    /// Finds type mapping for a property.
    /// Delegates to the base RelationalTypeMappingSource to ensure proper
    /// RelationalTypeMappingInfo is built from property metadata (store type,
    /// max length, collation, etc.), which is required for correct column-property
    /// mappings in the relational model.
    /// </summary>
    public override RelationalTypeMapping? FindMapping(IProperty property)
    {
        return base.FindMapping(property);
    }

    /// <inheritdoc />
    public override RelationalTypeMapping? FindMapping(IElementType elementType)
    {
        return FindMapping(elementType.ClrType);
    }

    /// <inheritdoc />
    public override RelationalTypeMapping? FindMapping(Type type)
    {
        if (type == typeof(Guid))
        {
            return _guidMapping;
        }

        if (_typeMappings.TryGetValue(type, out var mapping))
        {
            return mapping;
        }
        return base.FindMapping(type);
    }

    /// <inheritdoc />
    public override RelationalTypeMapping? FindMapping(MemberInfo member)
    {
        return FindMapping(GetMemberType(member));
    }

    /// <summary>
    /// Gets the CLR type from a MemberInfo (property or field).
    /// </summary>
    private static Type GetMemberType(MemberInfo member)
    {
        return member switch
        {
            PropertyInfo propertyInfo => propertyInfo.PropertyType,
            FieldInfo fieldInfo => fieldInfo.FieldType,
            _ => throw new ArgumentException($"Unsupported member type: {member.GetType()}", nameof(member))
        };
    }

    /// <inheritdoc />
    public override RelationalTypeMapping? FindMapping(Type type, IModel model, CoreTypeMapping? elementMapping = null)
    {
        return FindMapping(type);
    }

    /// <inheritdoc />
    public override RelationalTypeMapping? FindMapping(MemberInfo member, IModel model, bool useAttributes)
    {
        return FindMapping(member);
    }
}
