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
    /// Whether the column is auto-generated (<c>AUTO</c> / <c>AUTOINCREMENT</c>).
    /// </summary>
    public bool IsAutoIncrement { get; init; }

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
