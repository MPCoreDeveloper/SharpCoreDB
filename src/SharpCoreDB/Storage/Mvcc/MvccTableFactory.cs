// <copyright file="MvccTableFactory.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using SharpCoreDB.Interfaces;

namespace SharpCoreDB.Storage.Mvcc;

/// <summary>
/// The <see cref="ITableFactory"/> of a multi-writer database (<see cref="ConcurrencyMode.MultiWriter"/>):
/// <c>CREATE TABLE</c> builds an <see cref="MvccTable"/> on the database's <see cref="IMvccStore"/> instead of a
/// single-writer <c>Table</c>. The <c>WHERE</c> evaluator is the engine's shared <c>SqlWhereEvaluator</c>, which the
/// table builds over its own schema, so a predicate means the same in both layouts — and no schema-only shadow table
/// is created per table.
/// </summary>
internal sealed class MvccTableFactory(IMvccStore store) : ITableFactory
{
    /// <inheritdoc />
    public ITable CreateTable(string tableName, bool isReadOnly, DatabaseConfig? config) =>
        new MvccTable(store, tableName, columns: [], columnTypes: [], primaryKeyIndex: -1);
}
