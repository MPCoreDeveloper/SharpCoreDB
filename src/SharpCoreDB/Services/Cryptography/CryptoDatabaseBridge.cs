// <copyright file="CryptoDatabaseBridge.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services.Cryptography;

using SharpCoreDB.Interfaces;

/// <summary>
/// Dispatches the <see cref="IDatabase"/> crypto-agility default members to the concrete database classes
/// (issue #767), keeping the dispatch out of the interface defaults.
/// </summary>
internal static class CryptoDatabaseBridge
{
    internal static CryptoInfo GetCryptoInfo(IDatabase database)
    {
        switch (database)
        {
            case Database concrete: // NOSONAR: two built-in implementations, the interface default keeps additive compatibility
                return concrete.GetCryptoInfo();
            case SingleFileDatabase singleFile: // NOSONAR: two built-in implementations
                return singleFile.GetCryptoInfo();
            default:
                throw new NotSupportedException("This database implementation does not expose crypto information.");
        }
    }

    internal static Task<CryptoMigrationResult> UpgradeCryptoSuiteAsync(
        IDatabase database,
        AeadSuiteId targetSuite,
        CryptoMigrationOptions? options,
        CancellationToken cancellationToken)
    {
        switch (database)
        {
            case Database concrete: // NOSONAR: two built-in implementations
                return concrete.UpgradeCryptoSuiteAsync(targetSuite, options, cancellationToken);
            case SingleFileDatabase singleFile: // NOSONAR: two built-in implementations
                return singleFile.UpgradeCryptoSuiteAsync(targetSuite, options, cancellationToken);
            default:
                throw new NotSupportedException("This database implementation does not support crypto suite migration.");
        }
    }
}
