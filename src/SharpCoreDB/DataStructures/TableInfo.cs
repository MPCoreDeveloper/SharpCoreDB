namespace SharpCoreDB.DataStructures;

/// <summary>
/// Describes a database table for metadata discovery.
/// </summary>
public sealed record TableInfo
{
    /// <summary>
    /// Table name: the canonical name the object is registered under, schema prefix included (<c>sales.orders</c>),
    /// and the name <c>GetColumns</c>, <c>GetConstraints</c> and SQL accept.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>
    /// The schema the object lives in (issue #874): the prefix of <see cref="Name"/> (<c>sales</c> for
    /// <c>sales.orders</c>), or <c>public</c> for an unqualified name — the same split
    /// <c>information_schema.tables</c> reports.
    /// </summary>
    public string Schema => QualifiedName.Split(Name).Schema;

    /// <summary>
    /// The name within <see cref="Schema"/> (issue #874): <c>orders</c> for <c>sales.orders</c>, or <see cref="Name"/>
    /// itself when it is unqualified.
    /// </summary>
    public string LocalName => QualifiedName.Split(Name).LocalName;

    /// <summary>
    /// Table type (e.g., TABLE, VIEW). Default TABLE.
    /// </summary>
    public string Type { get; init; } = "TABLE";

    /// <summary>
    /// The primary key columns, in key order, or an empty list when the table has no declared primary key.
    /// Issue #546: the client-facing metadata contract had no key information, so a caller could not discover
    /// which column(s) to pass to <c>FindByPrimaryKey</c> / <c>UpdateByPrimaryKey</c> / <c>DeleteByPrimaryKey</c>.
    /// <para>
    /// A table created without a primary key is identified by <see cref="RowIdColumn"/> instead. A composite
    /// key is reported here in single-file mode (which records every key column); directory storage enforces it
    /// as a UNIQUE constraint over those columns and reports it in <see cref="UniqueConstraints"/>.
    /// </para>
    /// </summary>
    public IReadOnlyList<string> PrimaryKeyColumns { get; init; } = [];

    /// <summary>
    /// The unique constraints of the table, each as its column names in declaration order. Includes the
    /// composite key directory storage keeps for a <c>PRIMARY KEY (a, b)</c>.
    /// </summary>
    public IReadOnlyList<IReadOnlyList<string>> UniqueConstraints { get; init; } = [];

    /// <summary>
    /// The documented stable row locator for a table that has no declared primary key: the name of the
    /// internal auto-generated ULID column (<c>_rowid</c>), or <c>null</c> when the table has a primary key.
    /// It is hidden from <c>SELECT *</c> but can be selected and used in a WHERE clause.
    /// </summary>
    public string? RowIdColumn { get; init; }
}
