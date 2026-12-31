// <copyright file="SharpCoreDBProviderRegistration.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Data.Provider;

using System.Data.Common;
using System.Runtime.CompilerServices;

/// <summary>
/// Registers the ADO.NET provider under its documented invariant name when the assembly is loaded (#1218).
/// </summary>
internal static class SharpCoreDBProviderRegistration
{
    /// <summary>The documented invariant name used with <see cref="DbProviderFactories.GetFactory(string)"/>.</summary>
    public const string InvariantName = "SharpCoreDB";

    [ModuleInitializer]
    internal static void Register()
    {
        try
        {
            DbProviderFactories.RegisterFactory(InvariantName, SharpCoreDBProviderFactory.Instance);
        }
        catch (ArgumentException)
        {
            // Another copy already registered the invariant name; the existing factory remains valid.
        }
    }
}
