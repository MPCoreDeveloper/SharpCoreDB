// <copyright file="QueryResultColumns.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Server.Core;

using SharpCoreDB.Interfaces;

/// <summary>
/// Describes the columns of a query result — including an <b>empty</b> one.
/// </summary>
/// <remarks>
/// The engine returns rows as name/value dictionaries, so a result set with no rows carries no column information at
/// all. Both protocol surfaces used to derive the columns from row 0, which meant a filter that matched nothing
/// answered with an empty column list: a studio then rendered an empty grid with no headers and could not tell "no
/// rows" from "the query failed". The projection is resolved from the statement (via <see cref="SqlProjection"/>, the
/// same resolver the gRPC path uses) when the result is empty.
/// </remarks>
public static class QueryResultColumns
{
    /// <summary>A resolved output column.</summary>
    /// <param name="Name">The column name as the result set reports it.</param>
    /// <param name="ClrType">The CLR type name of the values (e.g. <c>Int32</c>, <c>Double</c>, <c>String</c>).</param>
    public readonly record struct Column(string Name, string ClrType);

    /// <summary>
    /// Describes <paramref name="rows"/>: the keys of the first row when there is one, otherwise the statement's
    /// projection resolved against the live schema.
    /// </summary>
    /// <param name="sql">The executed statement.</param>
    /// <param name="database">The database the statement ran against.</param>
    /// <param name="rows">The materialised rows (may be empty).</param>
    /// <returns>The columns, in ordinal order.</returns>
    public static IReadOnlyList<Column> Resolve(
        string sql,
        IDatabase database,
        IReadOnlyList<Dictionary<string, object>> rows)
    {
        ArgumentNullException.ThrowIfNull(sql);
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(rows);

        if (rows.Count > 0)
        {
            var first = rows[0];
            var fromRow = new List<Column>(first.Count);
            foreach (var (name, value) in first)
            {
                fromRow.Add(new Column(name, value?.GetType().Name ?? nameof(String)));
            }

            return fromRow;
        }

        var projection = SqlProjection.Parse(sql, database);
        var fromProjection = new List<Column>(projection.Names.Count);
        foreach (var name in projection.Names)
        {
            fromProjection.Add(new Column(
                name,
                ToClrTypeName(SqlProjection.InferDataType(database, projection.Table, name, rows))));
        }

        return fromProjection;
    }

    /// <summary>
    /// Maps an engine data type to the CLR type name a result row would report, so an empty result set and a
    /// non-empty one describe the same column identically.
    /// </summary>
    /// <param name="type">The engine data type.</param>
    /// <returns>The CLR type name.</returns>
    public static string ToClrTypeName(DataType type) => type switch
    {
        DataType.Integer => nameof(Int32),
        DataType.Long => nameof(Int64),
        DataType.Real => nameof(Double),
        DataType.Decimal => nameof(Decimal),
        DataType.Boolean => nameof(Boolean),
        DataType.DateTime => nameof(DateTime),
        DataType.Guid or DataType.Ulid or DataType.RowRef => nameof(Guid),
        DataType.Blob => "Byte[]",
        DataType.Vector => "Single[]",
        _ => nameof(String),
    };
}
