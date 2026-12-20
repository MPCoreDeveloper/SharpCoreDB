// <copyright file="Database.Savepoints.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB;

using System;

/// <summary>
/// Savepoint bridge of the directory layout (issue #789, item E2): exposes the storage transaction-buffer snapshot to
/// <see cref="Services.SqlSavepointManager"/>, because a directory transaction is write-behind and its buffered state
/// is the only complete picture of the work done since the savepoint.
/// </summary>
public partial class Database
{
    /// <summary>Captures the storage transaction buffers for a savepoint.</summary>
    /// <returns>An opaque snapshot for <see cref="RestoreStorageSavepoint"/>.</returns>
    internal object CaptureStorageSavepoint() =>
        storage is Services.Storage storageImpl
            ? storageImpl.CaptureTransactionSavepoint()
            : new object();

    /// <summary>Restores the storage transaction buffers captured at a savepoint.</summary>
    /// <param name="state">The snapshot from <see cref="CaptureStorageSavepoint"/>.</param>
    internal void RestoreStorageSavepoint(object state)
    {
        if (storage is Services.Storage storageImpl && state is Services.Storage.TransactionSavepointState snapshot)
        {
            storageImpl.RestoreTransactionSavepoint(snapshot);
        }
    }
}
