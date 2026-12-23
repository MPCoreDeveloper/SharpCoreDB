using SharpCoreDB.DataStructures;

namespace SharpCoreDB.Interfaces;

/// <summary>
/// Optional metadata provider for schema discovery (tables/columns).
/// Implemented by Database; consumers may probe via cast.
/// </summary>
public interface IMetadataProvider
{
    /// <summary>
    /// Gets table metadata. Default interface implementation returns an empty list.
    /// </summary>
    IReadOnlyList<TableInfo> GetTables() => [];

    /// <summary>
    /// Gets column metadata for a table. Default interface implementation returns an empty list.
    /// </summary>
    IReadOnlyList<ColumnInfo> GetColumns(string tableName) => [];

    /// <summary>
    /// Gets a table's indexes — the primary key and every declared index, one record per indexed column, read from the
    /// <b>persisted</b> catalogue so a handle opened after a restart answers the same thing (issue #676: the ADO.NET
    /// <c>Indexes</c> collection used to throw while <c>information_schema.indexes</c> answered).
    /// Default interface implementation returns an empty list.
    /// </summary>
    /// <param name="tableName">The table name.</param>
    /// <returns>One record per indexed column, the key first.</returns>
    IReadOnlyList<IndexDescriptor> GetIndexes(string tableName) => [];

    /// <summary>
    /// Gets a table's constraints — primary key, unique, NOT NULL, CHECK and FOREIGN KEY, with the referenced
    /// table/column and the referential actions (issue #574: the ADO.NET provider and the network protocols could
    /// not describe a foreign key or a CHECK constraint at all, so a schema tool had to mark its DDL "approximate").
    /// Default interface implementation returns an empty list.
    /// </summary>
    /// <param name="tableName">The table name.</param>
    /// <returns>One record per constraint, in a stable order.</returns>
    IReadOnlyList<ConstraintDescriptor> GetConstraints(string tableName) => [];

    /// <summary>
    /// Gets a <c>CREATE TABLE</c> statement that recreates the table from metadata — primary key, unique, foreign
    /// key, CHECK, DEFAULT, NOT NULL and AUTOINCREMENT included — so a client can script or compare a schema
    /// without silently dropping a constraint (issue #574).
    /// Default interface implementation returns <c>null</c>.
    /// </summary>
    /// <param name="tableName">The table name.</param>
    /// <returns>The statement, or <c>null</c> when the provider cannot script tables or the table does not exist.</returns>
    string? GetCreateTableScript(string tableName) => null;

    /// <summary>
    /// Gets the views of the database — name, defining <c>SELECT</c> and the columns derived from it — so a catalog
    /// can list more than tables (issue #570). A view is also reported by <see cref="GetTables"/> with
    /// <see cref="TableInfo.Type"/> = <c>VIEW</c>, and its columns are answered by <see cref="GetColumns"/>.
    /// <para>
    /// A view is <b>not persisted</b> today: it lives in the database's parser for the lifetime of the process, so it
    /// does not survive a reopen (an engine limitation, recorded in the changelog).
    /// </para>
    /// Default interface implementation returns an empty list.
    /// </summary>
    /// <returns>One record per view, ordered by name.</returns>
    IReadOnlyList<ViewInfo> GetViews() => [];

    /// <summary>
    /// Gets the stored procedures of the database — name, declared parameters and body — so a catalog can list an
    /// object the engine has persisted since 2.3.9 (issue #658). Before this, the engine knew the procedure, the
    /// catalogue carried it, and every consumer was blind to it: <c>information_schema.routines</c> answered empty
    /// by design and the gRPC contract had no procedure field.
    /// <para>
    /// A procedure is read from the same registry the persistence path writes, so a reopened database reports its
    /// procedures on both storage layouts. A database without procedures answers an empty list.
    /// </para>
    /// Default interface implementation returns an empty list, so an implementation that predates the member keeps
    /// compiling and simply reports none.
    /// </summary>
    /// <returns>One record per procedure, ordered by name.</returns>
    IReadOnlyList<ProcedureInfo> GetProcedures() => [];

    /// <summary>
    /// Gets the sequences of the database (<c>CREATE SEQUENCE</c>) — name, schema, <c>START WITH</c>,
    /// <c>INCREMENT BY</c> and the value last handed out — so a catalog or export can list and recreate them
    /// (issue #874). The records are read from the registry the catalogue persists, so a reopened database reports
    /// the same sequences and current values on both storage layouts. <see cref="SequenceInfo.Name"/> is the name
    /// <c>NEXT VALUE FOR</c> accepts; <see cref="SequenceInfo.Schema"/> is <c>public</c> for an unqualified sequence.
    /// Default interface implementation returns an empty list.
    /// </summary>
    /// <returns>One record per sequence, ordered by name.</returns>
    IReadOnlyList<SequenceInfo> GetSequences() => [];

    /// <summary>
    /// Gets the schemas of the database (issue #874): the built-in <c>public</c>, <c>information_schema</c> and
    /// <c>pg_catalog</c> first, then every schema created with <c>CREATE SCHEMA</c> or named by a table or view
    /// (<c>CREATE TABLE sales.orders</c> without <c>CREATE SCHEMA sales</c>), ordered by name — the list
    /// <c>information_schema.schemata</c> answers. <see cref="TableInfo.Schema"/> names the schema of each table.
    /// <para>
    /// A schema is the prefix of the name a table is registered under, so <see cref="TableInfo.Name"/> stays the
    /// canonical identifier (<c>sales.orders</c>) that <see cref="GetColumns"/> and SQL accept.
    /// </para>
    /// Default interface implementation returns an empty list.
    /// </summary>
    /// <returns>The schema names.</returns>
    IReadOnlyList<string> GetSchemas() => [];
}
