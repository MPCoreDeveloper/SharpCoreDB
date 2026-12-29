// <copyright file="PgCatalogTypes.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.Core.Catalog;

using System.Buffers.Binary;
using System.Globalization;
using System.Text;

/// <summary>
/// The PostgreSQL types of the catalog's columns, and the wire form of a catalog value in its column's type. A
/// pg_catalog column has the type PostgreSQL declares for it (<c>pg_class.relhasindex</c> bool, <c>relnatts</c> int2,
/// <c>oid</c> oid, <c>indkey</c> int2vector); an information_schema column has the base type of its domain, as the
/// wire carries it to a client that resolves the domain: <c>sql_identifier</c> name, <c>cardinal_number</c> int4,
/// <c>character_data</c> and <c>yes_or_no</c> varchar, <c>time_stamp</c> timestamptz. A column this table does not
/// type (regproc, aclitem[], pg_node_tree, xid) stays text, as every catalog column was before.
/// </summary>
internal static class PgCatalogTypes
{
    public const int Bool = 16;
    public const int Bytea = 17;
    public const int Char = 18;
    public const int Name = 19;
    public const int Int8 = 20;
    public const int Int2 = 21;
    public const int Int2Vector = 22;
    public const int Int4 = 23;
    public const int Text = 25;
    public const int Oid = 26;
    public const int OidVector = 30;
    public const int Float4 = 700;
    public const int Float8 = 701;
    public const int Int2Array = 1005;
    public const int TextArray = 1009;
    public const int OidArray = 1028;
    public const int Varchar = 1043;
    public const int Timestamptz = 1184;

    // PostgreSQL's epoch for timestamps: microseconds since 2000-01-01 00:00:00 UTC.
    private static readonly DateTimeOffset PostgresEpoch = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static readonly Dictionary<string, Dictionary<string, int>> CatalogColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        ["pg_namespace"] = Declare((Oid, "oid nspowner"), (Name, "nspname")),
        ["pg_roles"] = Declare(
            (Oid, "oid"), (Name, "rolname"), (Int4, "rolconnlimit"), (Timestamptz, "rolvaliduntil"), (TextArray, "rolconfig"),
            (Bool, "rolsuper rolinherit rolcreaterole rolcreatedb rolcanlogin rolreplication rolbypassrls")),
        ["pg_user"] = Declare(
            (Name, "usename"), (Oid, "usesysid"), (Bool, "usecreatedb usesuper userepl usebypassrls"),
            (Timestamptz, "valuntil"), (TextArray, "useconfig")),
        ["pg_am"] = Declare((Oid, "oid"), (Name, "amname"), (Char, "amtype")),
        ["pg_tablespace"] = Declare((Oid, "oid spcowner"), (Name, "spcname"), (TextArray, "spcoptions")),
        ["pg_database"] = Declare(
            (Oid, "oid datdba dattablespace"), (Name, "datname"), (Int4, "encoding datconnlimit"), (Char, "datlocprovider"),
            (Bool, "datistemplate datallowconn")),
        ["pg_type"] = Declare(
            (Oid, "oid typnamespace typowner typrelid typelem typarray typbasetype typcollation"), (Name, "typname"),
            (Int2, "typlen"), (Int4, "typtypmod typndims"), (Char, "typtype typcategory typdelim typalign typstorage"),
            (Bool, "typbyval typispreferred typisdefined typnotnull")),
        ["pg_class"] = Declare(
            (Oid, "oid relnamespace reltype reloftype relowner relam relfilenode reltablespace reltoastrelid relrewrite"),
            (Name, "relname"), (Int4, "relpages relallvisible"), (Float4, "reltuples"), (Int2, "relnatts relchecks"),
            (Char, "relpersistence relkind relreplident"), (TextArray, "reloptions"),
            (Bool, "relhasindex relisshared relhasrules relhastriggers relhassubclass relrowsecurity relforcerowsecurity relispopulated relispartition")),
        ["pg_attribute"] = Declare(
            (Oid, "attrelid atttypid attcollation"), (Name, "attname"), (Int2, "attstattarget attlen attnum attndims attinhcount"),
            (Int4, "attcacheoff atttypmod"), (Char, "attalign attstorage attcompression attidentity attgenerated"),
            (Bool, "attbyval attnotnull atthasdef atthasmissing attisdropped attislocal"), (TextArray, "attoptions attfdwoptions")),
        ["pg_attrdef"] = Declare((Oid, "oid adrelid"), (Int2, "adnum")),
        ["pg_constraint"] = Declare(
            (Oid, "oid connamespace conrelid contypid conindid conparentid confrelid"), (Name, "conname"),
            (Char, "contype confupdtype confdeltype confmatchtype"), (Int2, "coninhcount"),
            (Bool, "condeferrable condeferred convalidated conislocal connoinherit"),
            (Int2Array, "conkey confkey confdelsetcols"), (OidArray, "conpfeqop conppeqop conffeqop conexclop")),
        ["pg_index"] = Declare(
            (Oid, "indexrelid indrelid"), (Int2, "indnatts indnkeyatts"), (Int2Vector, "indkey indoption"),
            (OidVector, "indcollation indclass"),
            (Bool, "indisunique indnullsnotdistinct indisprimary indisexclusion indimmediate indisclustered indisvalid indcheckxmin indisready indislive indisreplident")),
        ["pg_indexes"] = Declare((Name, "schemaname tablename indexname tablespace")),
        ["pg_views"] = Declare((Name, "schemaname viewname viewowner")),
        ["pg_tables"] = Declare((Name, "schemaname tablename tableowner tablespace"), (Bool, "hasindexes hasrules hastriggers rowsecurity")),
        ["pg_trigger"] = Declare(
            (Oid, "oid tgrelid tgparentid tgfoid tgconstrrelid tgconstrindid tgconstraint"), (Name, "tgname tgoldtable tgnewtable"),
            (Int2, "tgtype tgnargs"), (Char, "tgenabled"), (Bool, "tgisinternal tgdeferrable tginitdeferred"), (Int2Vector, "tgattr")),
        ["pg_proc"] = Declare(
            (Oid, "oid pronamespace proowner prolang provariadic prorettype"), (Name, "proname"), (Float4, "procost prorows"),
            (Char, "prokind provolatile proparallel"), (Bool, "prosecdef proleakproof proisstrict proretset"),
            (Int2, "pronargs pronargdefaults"), (OidVector, "proargtypes"), (OidArray, "proallargtypes protrftypes"),
            (TextArray, "proconfig")),
        ["pg_depend"] = Declare((Oid, "classid objid refclassid refobjid"), (Int4, "objsubid refobjsubid"), (Char, "deptype")),
        ["pg_inherits"] = Declare((Oid, "inhrelid inhparent"), (Int4, "inhseqno"), (Bool, "inhdetachpending")),
        ["pg_description"] = Declare((Oid, "objoid classoid"), (Int4, "objsubid")),
        ["pg_stat_user_tables"] = Declare(
            (Oid, "relid"), (Name, "schemaname relname"),
            (Int8, "seq_scan seq_tup_read idx_scan idx_tup_fetch n_tup_ins n_tup_upd n_tup_del n_tup_hot_upd n_live_tup n_dead_tup n_mod_since_analyze n_ins_since_vacuum vacuum_count autovacuum_count analyze_count autoanalyze_count"),
            (Timestamptz, "last_vacuum last_autovacuum last_analyze last_autoanalyze")),
        ["pg_sequence"] = Declare((Oid, "seqrelid seqtypid"), (Int8, "seqstart seqincrement seqmax seqmin seqcache"), (Bool, "seqcycle")),
        ["pg_sequences"] = Declare(
            (Name, "schemaname sequencename sequenceowner"), (Int8, "start_value min_value max_value increment_by cache_size last_value"),
            (Bool, "cycle")),
        ["pg_enum"] = Declare((Oid, "oid enumtypid"), (Float4, "enumsortorder"), (Name, "enumlabel")),
    };

    /// <summary>The information_schema columns of the <c>cardinal_number</c> domain; every other non-identifier column is character data.</summary>
    private static readonly HashSet<string> CardinalColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        "ordinal_position", "character_maximum_length", "character_octet_length", "numeric_precision",
        "numeric_precision_radix", "numeric_scale", "datetime_precision", "interval_precision", "maximum_cardinality",
        "position_in_unique_constraint", "action_order", "max_dynamic_result_sets",
    };

    /// <summary>The information_schema columns of the <c>sql_identifier</c> domain whose name does not end in _catalog, _schema or _name.</summary>
    private static readonly HashSet<string> IdentifierColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        "dtd_identifier", "event_object_table", "action_reference_old_table", "action_reference_new_table",
        "action_reference_old_row", "action_reference_new_row", "schema_owner", "reference_generation",
    };

    /// <summary>The information_schema columns of the <c>time_stamp</c> domain.</summary>
    private static readonly HashSet<string> TimestampColumns = new(StringComparer.OrdinalIgnoreCase)
    {
        "created", "last_altered",
    };

    /// <summary>The types of <paramref name="columns"/> of the catalog source <paramref name="source"/>, keyed by column.</summary>
    public static Dictionary<string, int> For(string source, IEnumerable<string> columns)
    {
        var types = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        bool informationSchema = source.StartsWith(PgCatalogModel.InformationSchemaPrefix, StringComparison.OrdinalIgnoreCase);
        var declared = informationSchema ? null : CatalogColumns.GetValueOrDefault(source);
        foreach (var column in columns)
        {
            types[column] = informationSchema ? InformationSchemaType(column) : declared?.GetValueOrDefault(column, Text) ?? Text;
        }

        return types;
    }

    /// <summary>The base type of an information_schema column's domain.</summary>
    internal static int InformationSchemaType(string column)
    {
        if (CardinalColumns.Contains(column)) return Int4;
        if (TimestampColumns.Contains(column)) return Timestamptz;
        if (IdentifierColumns.Contains(column) ||
            column.EndsWith("_catalog", StringComparison.OrdinalIgnoreCase) ||
            column.EndsWith("_schema", StringComparison.OrdinalIgnoreCase) ||
            column.EndsWith("_name", StringComparison.OrdinalIgnoreCase))
        {
            return Name;
        }

        return Varchar;
    }

    /// <summary>The type OID a PostgreSQL type name written in a cast stands for; text for one this table does not type.</summary>
    public static int OfTypeName(string typeName)
    {
        string compact = string.Join(' ', typeName.Trim().Trim('"').ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        compact = compact[(compact.LastIndexOf('.') + 1)..].Trim('"');
        int paren = compact.IndexOf('(', StringComparison.Ordinal);
        if (paren > 0) compact = compact[..paren].TrimEnd();
        return compact switch
        {
            "bool" or "boolean" => Bool,
            "int2" or "smallint" => Int2,
            "int" or "int4" or "integer" => Int4,
            "int8" or "bigint" => Int8,
            "oid" => Oid,
            "name" => Name,
            "char" => Char,
            "varchar" or "character varying" => Varchar,
            "float4" or "real" => Float4,
            "float8" or "double precision" or "double" => Float8,
            "timestamptz" or "timestamp with time zone" => Timestamptz,
            "int2vector" => Int2Vector,
            "oidvector" => OidVector,
            "int2[]" or "smallint[]" or "_int2" => Int2Array,
            "oid[]" or "_oid" => OidArray,
            "text[]" or "_text" => TextArray,
            _ => Text,
        };
    }

    /// <summary>
    /// The DataRow cell of a catalog value in its column's type and the format Bind asked for; <see langword="null"/>
    /// for SQL NULL. The catalog keeps OIDs as text and arrays as space-separated text (<c>" 1 2 "</c>), so each is
    /// converted to the column's type first; a value that cannot be is sent as its text.
    /// </summary>
    public static byte[]? Encode(object? value, int typeOid, short format)
    {
        if (value is null or DBNull)
        {
            return null;
        }

        try
        {
            return typeOid switch
            {
                Bool => PgValueEncoder.Encode(ToBool(value), Bool, format),
                Int2 => PgValueEncoder.Encode(checked((short)ToLong(value)), Int2, format),
                Int4 => PgValueEncoder.Encode(checked((int)ToLong(value)), Int4, format),
                Int8 => PgValueEncoder.Encode(ToLong(value), Int8, format),
                Oid => PgValueEncoder.Encode(unchecked((uint)ToLong(value)), Oid, format),
                Float4 => PgValueEncoder.Encode((float)ToDouble(value), Float4, format),
                Float8 => PgValueEncoder.Encode(ToDouble(value), Float8, format),
                Char => EncodeChar(value, format),
                Timestamptz => EncodeTimestamptz(ToTimestamp(value), format),
                Int2Vector or OidVector or Int2Array or OidArray or TextArray => EncodeArray(value, typeOid, format),
                _ => PgValueEncoder.Encode(value, typeOid, format),
            };
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException)
        {
            return Encoding.UTF8.GetBytes(PgValueEncoder.EncodeText(value));
        }
    }

    private static Dictionary<string, int> Declare(params (int Type, string Columns)[] groups)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var (type, columns) in groups)
        {
            foreach (var column in columns.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                map[column] = type;
            }
        }

        return map;
    }

    private static bool ToBool(object value) => value switch
    {
        bool b => b,
        string s => s.Trim().ToLowerInvariant() switch
        {
            "t" or "true" or "1" or "y" or "yes" or "on" => true,
            "f" or "false" or "0" or "n" or "no" or "off" or "" => false,
            _ => throw new FormatException($"'{s}' is not a boolean"),
        },
        IConvertible c => c.ToDouble(CultureInfo.InvariantCulture) != 0,
        _ => throw new InvalidCastException(),
    };

    private static long ToLong(object value) => value switch
    {
        string s => long.Parse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture),
        bool b => b ? 1 : 0,
        IConvertible c => Convert.ToInt64(c, CultureInfo.InvariantCulture),
        _ => throw new InvalidCastException(),
    };

    private static double ToDouble(object value) => value switch
    {
        string s => double.Parse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture),
        IConvertible c => Convert.ToDouble(c, CultureInfo.InvariantCulture),
        _ => throw new InvalidCastException(),
    };

    private static DateTimeOffset ToTimestamp(object value) => value switch
    {
        DateTimeOffset dto => dto.ToUniversalTime(),
        DateTime dt => new DateTimeOffset(dt.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(dt, DateTimeKind.Utc) : dt.ToUniversalTime()),
        string s => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).ToUniversalTime(),
        _ => throw new InvalidCastException(),
    };

    /// <summary>A <c>"char"</c>: one byte, the empty value being the zero byte, which PostgreSQL's text form leaves out.</summary>
    private static byte[] EncodeChar(object value, short format)
    {
        string text = PgValueEncoder.EncodeText(value);
        if (format == PgValueEncoder.Binary)
        {
            return [text.Length == 0 ? (byte)0 : (byte)text[0]];
        }

        return text.Length == 0 ? [] : Encoding.UTF8.GetBytes(text[..1]);
    }

    private static byte[] EncodeTimestamptz(DateTimeOffset value, short format)
    {
        if (format != PgValueEncoder.Binary)
        {
            return Encoding.UTF8.GetBytes(value.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss.FFFFFF", CultureInfo.InvariantCulture) + "+00");
        }

        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, (value - PostgresEpoch).Ticks / 10);
        return bytes;
    }

    /// <summary>
    /// An int2vector or oidvector (text <c>1 2</c>, lower bound 0) or a one-dimensional array (text <c>{1,2}</c>,
    /// lower bound 1), from the catalog's space-separated text, an array literal or a CLR array; binary as
    /// PostgreSQL's array_send writes it.
    /// </summary>
    private static byte[] EncodeArray(object value, int typeOid, short format)
    {
        int elementOid = typeOid switch
        {
            Int2Vector or Int2Array => Int2,
            OidVector or OidArray => Oid,
            _ => Text,
        };
        var elements = Elements(value, elementOid == Text ? [','] : [' ', ',']);
        bool vector = typeOid is Int2Vector or OidVector;
        if (format != PgValueEncoder.Binary)
        {
            return Encoding.UTF8.GetBytes(vector ? string.Join(' ', elements) : ArrayText(elements, elementOid));
        }

        using var stream = new MemoryStream();
        WriteInt32(stream, elements.Count == 0 ? 0 : 1);
        WriteInt32(stream, 0);
        WriteInt32(stream, elementOid);
        if (elements.Count > 0)
        {
            WriteInt32(stream, elements.Count);
            WriteInt32(stream, vector ? 0 : 1);
        }

        foreach (var element in elements)
        {
            byte[] bytes = PgValueEncoder.Encode(ElementValue(element, elementOid), elementOid, PgValueEncoder.Binary)!;
            WriteInt32(stream, bytes.Length);
            stream.Write(bytes);
        }

        return stream.ToArray();
    }

    private static object ElementValue(string element, int elementOid) => elementOid switch
    {
        Int2 => short.Parse(element, NumberStyles.Integer, CultureInfo.InvariantCulture),
        Oid => uint.Parse(element, NumberStyles.Integer, CultureInfo.InvariantCulture),
        _ => element,
    };

    private static List<string> Elements(object value, char[] separators)
    {
        if (value is string text)
        {
            string trimmed = text.Trim();
            if (trimmed.StartsWith('{') && trimmed.EndsWith('}'))
            {
                trimmed = trimmed[1..^1];
            }

            return [.. trimmed.Split(separators, StringSplitOptions.RemoveEmptyEntries).Select(static e => e.Trim().Trim('"'))];
        }

        if (value is System.Collections.IEnumerable items)
        {
            return [.. items.Cast<object?>().Select(static e => e is null ? string.Empty : PgValueEncoder.EncodeText(e))];
        }

        return [PgValueEncoder.EncodeText(value)];
    }

    private static string ArrayText(List<string> elements, int elementOid) =>
        "{" + string.Join(',', elementOid == Text ? elements.Select(QuoteArrayElement) : elements) + "}";

    private static string QuoteArrayElement(string element) =>
        element.Length == 0 || element.IndexOfAny(['{', '}', ',', '"', '\\', ' ']) >= 0 || element.Equals("NULL", StringComparison.OrdinalIgnoreCase)
            ? "\"" + element.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\""
            : element;

    private static void WriteInt32(Stream stream, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        stream.Write(bytes);
    }
}
