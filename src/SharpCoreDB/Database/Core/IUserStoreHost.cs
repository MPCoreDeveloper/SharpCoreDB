// <copyright file="IUserStoreHost.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB;

/// <summary>
/// A database that owns a user store, so a copy can carry it across. Directory storage keeps the store as
/// <c>users.json</c> beside its tables and single-file storage keeps it in the <c>sys:users</c> block; both expose it as the
/// same document, which is why a migration can move it without knowing the layout.
/// </summary>
internal interface IUserStoreHost
{
    /// <summary>Reads the user store document.</summary>
    /// <returns>The plaintext JSON, or <see langword="null"/> when the database has no users.</returns>
    string? ReadUserStoreJson();

    /// <summary>Replaces the user store document.</summary>
    /// <param name="json">The plaintext JSON; <see langword="null"/> or empty is ignored.</param>
    void WriteUserStoreJson(string? json);
}
