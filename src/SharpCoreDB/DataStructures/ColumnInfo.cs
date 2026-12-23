namespace SharpCoreDB.DataStructures;

/// <summary>
/// Describes a database column for metadata discovery.
/// </summary>
public sealed record ColumnInfo
{
    /// <summary>
    /// Table name the column belongs to.
    /// </summary>
    public required string Table { get; init; }

    /// <summary>
    /// Column name.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>
    /// Data type name.
    /// </summary>
    public required string DataType { get; init; }

    /// <summary>
    /// Ordinal position (0-based).
    /// </summary>
    public int Ordinal { get; init; }

    /// <summary>
    /// Whether the column can contain null values.
    /// </summary>
    public bool IsNullable { get; init; } = true;

    /// <summary>
    /// Collation name for the column (e.g., "NOCASE", "RTRIM").
    /// Null means the default collation (Binary) applies.
    /// ✅ COLLATE Phase 1: Exposed via metadata discovery for ADO.NET/EF Core providers.
    /// </summary>
    public string? Collation { get; init; }

    /// <summary>
    /// Whether this column is a hidden internal column (e.g., auto-generated <c>_rowid</c>).
    /// Hidden columns are not returned by <c>SELECT *</c> but can be explicitly queried.
    /// ✅ AUTO-ROWID: Marks the internal ULID primary key as hidden.
    /// </summary>
    public bool IsHidden { get; init; }

    /// <summary>
    /// Whether this column is part of the table's primary key. Issue #546: the client-facing metadata contract
    /// had no key information at all, so a client could not discover which column to pass to
    /// <c>FindByPrimaryKey</c> / <c>UpdateByPrimaryKey</c> / <c>DeleteByPrimaryKey</c>.
    /// </summary>
    public bool IsPrimaryKey { get; init; }

    /// <summary>
    /// Whether this column has a single-column <c>UNIQUE</c> constraint. A composite constraint is reported on
    /// <see cref="TableInfo.UniqueConstraints"/>, because it belongs to a set of columns rather than to one.
    /// </summary>
    public bool IsUnique { get; init; }

    /// <summary>
    /// Whether the column generates its own key value (<c>AUTO</c> / <c>AUTOINCREMENT</c>, PostgreSQL <c>SERIAL</c>,
    /// or an identity column). Every identity column (<see cref="IsIdentity"/>) is also auto-increment; an
    /// auto-increment column that is not an identity column was declared with a plain <c>AUTOINCREMENT</c>-style
    /// spelling and has no identity generation, start or increment.
    /// </summary>
    public bool IsAutoIncrement { get; init; }

    /// <summary>
    /// Whether the column is a computed column (<c>GENERATED ALWAYS AS (expr) [STORED|VIRTUAL]</c>, or SQLite's
    /// shorthand <c>AS (expr)</c>). Its value is computed from <see cref="GenerationExpression"/> on every write; an
    /// explicit value written to it by <c>INSERT</c> or <c>UPDATE</c> is ignored and the column is recomputed.
    /// </summary>
    public bool IsGenerated { get; init; }

    /// <summary>
    /// The computed column's expression as declared (e.g. <c>qty * price</c>), or <c>null</c> when
    /// <see cref="IsGenerated"/> is <see langword="false"/>.
    /// </summary>
    public string? GenerationExpression { get; init; }

    /// <summary>
    /// The computed column's declared storage keyword — <c>STORED</c> or <c>VIRTUAL</c> — or <c>null</c> when the
    /// column is not computed or the declaration names no storage. The keyword is recorded as declared; the engine
    /// evaluates both the same way.
    /// </summary>
    public string? GeneratedStorage { get; init; }

    /// <summary>
    /// Whether the column is an identity column (<c>GENERATED {ALWAYS|BY DEFAULT} AS IDENTITY</c>, or T-SQL
    /// <c>IDENTITY(seed, step)</c>) — as opposed to a plain <c>AUTOINCREMENT</c> key. An identity column is also
    /// reported as <see cref="IsAutoIncrement"/>.
    /// </summary>
    public bool IsIdentity { get; init; }

    /// <summary>
    /// How the identity column generates values: <c>ALWAYS</c> or <c>BY DEFAULT</c> as declared (T-SQL
    /// <c>IDENTITY(seed, step)</c> reports <c>BY DEFAULT</c>), or <c>null</c> when the column is not an identity column.
    /// </summary>
    public string? IdentityGeneration { get; init; }

    /// <summary>
    /// The identity column's first value (<c>START WITH</c>, 1 when not declared), or <c>null</c> when the column is not
    /// an identity column.
    /// </summary>
    public long? IdentityStart { get; init; }

    /// <summary>
    /// The identity column's increment (<c>INCREMENT BY</c>, 1 when not declared), or <c>null</c> when the column is not
    /// an identity column.
    /// </summary>
    public long? IdentityIncrement { get; init; }

    /// <summary>
    /// The column's declared default value, or <c>null</c> when it has none. A default written as an expression
    /// (<c>CURRENT_TIMESTAMP</c>) is reported through <see cref="DefaultExpression"/> instead.
    /// </summary>
    public object? DefaultValue { get; init; }

    /// <summary>
    /// The column's declared default expression (e.g. <c>CURRENT_TIMESTAMP</c>), or <c>null</c>.
    /// </summary>
    public string? DefaultExpression { get; init; }
}
