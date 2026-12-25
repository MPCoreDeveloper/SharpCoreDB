// <copyright file="MvccTableFactory.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;

namespace SharpCoreDB.Storage.Mvcc;

/// <summary>
/// The <see cref="ITableFactory"/> of a multi-writer database (<see cref="ConcurrencyMode.MultiWriter"/>):
/// <c>CREATE TABLE</c> builds an <see cref="MvccTable"/> on the database's <see cref="IMvccStore"/> instead of a
/// single-writer <see cref="Table"/>. The <c>WHERE</c> evaluator stays the engine's own — a schema-only
/// <see cref="Table"/> that receives the same schema and is never initialised for storage (read-only, so it starts no
/// background worker), so a predicate means the same in both layouts.
/// </summary>
internal sealed class MvccTableFactory(IMvccStore store, IStorage storage, DatabaseConfig? config) : ITableFactory
{
    private readonly DatabaseConfig? _config = config;

    /// <inheritdoc />
    public ITable CreateTable(string tableName, bool isReadOnly, DatabaseConfig? config)
    {
        var evaluator = new Table(storage, isReadOnly: true, config ?? _config);
        return new MvccTable(
            store,
            tableName,
            columns: [],
            columnTypes: [],
            primaryKeyIndex: -1,
            matches: null,
            evaluator: evaluator);
    }
}
