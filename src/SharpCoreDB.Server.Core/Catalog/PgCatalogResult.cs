// <copyright file="PgCatalogResult.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.Core.Catalog;

/// <summary>The answer to a catalog query: its rows, its column names and each column's PostgreSQL type OID.</summary>
/// <param name="Rows">The rows, keyed by column name.</param>
/// <param name="Columns">The column names, in order.</param>
/// <param name="ColumnTypes">The PostgreSQL type OID of each column, in the same order.</param>
public sealed record PgCatalogResult(List<Dictionary<string, object?>> Rows, List<string> Columns, List<int> ColumnTypes);
