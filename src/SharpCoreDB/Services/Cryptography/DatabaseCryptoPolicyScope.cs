// <copyright file="DatabaseCryptoPolicyScope.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB;

using SharpCoreDB.Services.Cryptography;

/// <summary>
/// Carries the caller's <see cref="CryptoPolicy"/> from <see cref="DatabaseFactory"/> into the directory
/// <see cref="Database"/> constructor without changing the public constructor signature (issue #767).
/// </summary>
internal static class DatabaseCryptoPolicyScope
{
    [ThreadStatic]
    private static CryptoPolicy? _pending;

    /// <summary>Gets the policy of the directory database currently being constructed on this thread.</summary>
    internal static CryptoPolicy? Pending => _pending;

    /// <summary>Sets (or clears) the pending policy for the next directory database construction.</summary>
    /// <param name="policy">The policy, or null to clear.</param>
    internal static void Set(CryptoPolicy? policy) => _pending = policy;
}
