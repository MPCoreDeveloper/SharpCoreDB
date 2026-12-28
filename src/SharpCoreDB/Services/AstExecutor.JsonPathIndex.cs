// <copyright file="AstExecutor.JsonPathIndex.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;

/// <summary>
/// The planner half of the JSON path index (issue #957, SQL/JSON tier 4): a single-table SELECT whose WHERE holds an
/// equality between a JSON path of the tier-0/1 functions and a constant is answered from the declared JSON path
/// index on exactly that column and path, instead of reading every row.
/// <para>
/// The shapes are the ones the SQL/JSON epic established: <c>json_extract(doc, '$.path')</c>,
/// <c>JSON_VALUE(doc, '$.path')</c>, <c>doc -&gt; '$.path'</c> and <c>doc -&gt;&gt; '$.path'</c>, compared with
/// <c>=</c> against a literal or parameter, in a conjunction of the WHERE. The index answers <em>candidates</em>; the
/// WHERE is then evaluated over them exactly as over a scan, so the result is the same either way. When no index covers
/// the path — or the index declines because the column holds a malformed document — the general scan runs.
/// </para>
/// </summary>
internal sealed partial class AstExecutor
{
    /// <summary>
    /// Answers a single-table SELECT's WHERE from the table's JSON path index, when one covers the predicate.
    /// </summary>
    /// <param name="query">The SELECT being executed.</param>
    /// <param name="rows">The rows that satisfy the WHERE, when the index answered.</param>
    /// <returns><see langword="true"/> when the index answered; <see langword="false"/> keeps the general path.</returns>
    private bool TryFilterByJsonPathIndex(SelectNode query, out List<Dictionary<string, object>> rows)
    {
        rows = [];
        if (this.ReadsHiddenColumns || query.From is not { } from || from.Joins.Count > 0 ||
            from.Subquery is not null || from.CompoundSubquery is not null || from.WithSubquery is not null ||
            from.ValuesSubquery is not null || from.JsonTableFunction is not null ||
            string.IsNullOrWhiteSpace(from.TableName) || this._commonTables.ContainsKey(from.TableName) ||
            !this._tables.TryGetValue(from.TableName, out var table) || table is not Table concrete ||
            query.Where?.Condition is not { } condition)
        {
            return false;
        }

        if (!JsonPathPredicate.TryFind(condition, this._normalizedParameters, out var column, out var path, out var constant) ||
            !concrete.TrySelectJsonPathCandidates(column, path, constant, out var candidates))
        {
            return false;
        }

        // Qualified the way ResolveSourceRows qualifies a table's rows, so the projection and the WHERE read the same
        // keys they read on the scan, and filtered by the WHERE itself — the index only narrowed the candidates.
        var alias = string.IsNullOrWhiteSpace(from.Alias) ? from.TableName : from.Alias;
        var qualified = this.QualifiedTableRows(candidates, alias, from.TableName, cacheable: false);
        rows = this.FilterByWhere(qualified, condition, from, outerRow: null);
        return true;
    }
}
