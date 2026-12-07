// <copyright file="BufferedInsert.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Server.Core.Transactions;

/// <summary>
/// One INSERT buffered for an open logical transaction (issue #613). Holds the original statement (for the commit
/// replay) plus the parsed table/columns/values used to build the read-through overlay.
/// </summary>
/// <param name="Sql">The original INSERT statement.</param>
/// <param name="Parameters">The bound parameters for <paramref name="Sql"/>.</param>
/// <param name="Table">The target table.</param>
/// <param name="Columns">The target columns, in value order (derived from the schema when the statement omits them).</param>
/// <param name="Values">The row values, in column order.</param>
internal sealed record BufferedInsert(
    string Sql,
    Dictionary<string, object?> Parameters,
    string Table,
    IReadOnlyList<string> Columns,
    IReadOnlyList<object?> Values);
