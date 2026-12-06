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
}
