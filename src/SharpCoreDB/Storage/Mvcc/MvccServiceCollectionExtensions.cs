// <copyright file="MvccServiceCollectionExtensions.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using Microsoft.Extensions.DependencyInjection;

namespace SharpCoreDB.Storage.Mvcc;

/// <summary>
/// Dependency-injection registration for <see cref="IMvccStore"/>: the composition root decides the store (the log
/// path, or an implementation of its own) and everything else depends on the interface —
/// <see cref="IMvccTransaction"/>, <see cref="IMvccSnapshot"/> and <see cref="MvccContext"/> come with it.
/// </summary>
public static class MvccServiceCollectionExtensions
{
    /// <summary>Registers the disk-backed store (<see cref="MvccStore"/>) on <paramref name="logPath"/> as a singleton.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="logPath">The store's log file — the database's multi-version log.</param>
    /// <returns>The service collection, for chaining.</returns>
    public static IServiceCollection AddMvccStore(this IServiceCollection services, string logPath)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(logPath);
        return services.AddSingleton<IMvccStore>(_ => new MvccStore(logPath));
    }

    /// <summary>Registers an <see cref="IMvccStore"/> the container builds from its provider as a singleton.</summary>
    /// <param name="services">The service collection.</param>
    /// <param name="factory">Builds the store from the provider — the host decides the path or the implementation.</param>
    /// <returns>The service collection, for chaining.</returns>
    public static IServiceCollection AddMvccStore(this IServiceCollection services, Func<IServiceProvider, IMvccStore> factory)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(factory);
        return services.AddSingleton(factory);
    }

    /// <summary>Registers <typeparamref name="TStore"/> as the <see cref="IMvccStore"/> implementation, as a singleton.</summary>
    /// <typeparam name="TStore">The store implementation — <see cref="MvccStore"/> in the engine.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The service collection, for chaining.</returns>
    public static IServiceCollection AddMvccStore<TStore>(this IServiceCollection services)
        where TStore : class, IMvccStore
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.AddSingleton<IMvccStore, TStore>();
    }
}
