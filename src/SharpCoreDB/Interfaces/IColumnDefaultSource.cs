// <copyright file="IColumnDefaultSource.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Interfaces;

/// <summary>
/// A table that can answer what an INSERT leaving a column out would store, so <c>UPDATE … SET col = DEFAULT</c> takes
/// the same value: the next generated key for an identity or auto column (drawn from the counter inserts use), the
/// declared <c>DEFAULT</c>, or NULL.
/// </summary>
internal interface IColumnDefaultSource
{
    /// <summary>
    /// The value an INSERT that leaves the column at <paramref name="ordinal"/> out would store. A generated value is
    /// drawn: the column's counter moves on, as for an insert.
    /// </summary>
    /// <param name="ordinal">The column's position.</param>
    /// <returns>The value, or <see cref="System.DBNull.Value"/>.</returns>
    object ResolveColumnDefault(int ordinal);
}
