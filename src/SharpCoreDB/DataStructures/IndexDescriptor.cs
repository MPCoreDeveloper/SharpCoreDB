namespace SharpCoreDB.DataStructures;

/// <summary>
/// Describes an index for metadata discovery (issue #676): the ADO.NET <c>Indexes</c> collection, the gRPC
/// <c>GetSchema</c> RPC and the REST <c>/schema</c> endpoint all describe a table's indexes through
/// <see cref="IndexCatalog"/>, and this is the record they hand to a client.
/// </summary>
public sealed record IndexDescriptor
{
    /// <summary>
    /// Table the index belongs to.
    /// </summary>
    public required string Table { get; init; }

    /// <summary>
    /// Index name. The primary key is reported under its key column's name, because that is the name a reopened
    /// database can reproduce from what it persisted.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>
    /// Indexed column.
    /// </summary>
    public required string Column { get; init; }

    /// <summary>
    /// Index kind: <c>BTREE</c>, <c>HASH</c>, or the vector algorithm (<c>FLAT</c>, <c>HNSW</c>) for a vector index.
    /// </summary>
    public required string Kind { get; init; }

    /// <summary>
    /// Whether the index rejects duplicate values.
    /// </summary>
    public bool IsUnique { get; init; }

    /// <summary>
    /// Whether the index enforces the table's primary key.
    /// </summary>
    public bool IsPrimaryKey { get; init; }
}
