// <copyright file="QualifiedName.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.DataStructures;

/// <summary>
/// Splits a catalog name into its schema and local name (issue #874). A schema is a prefix of the name a table or view
/// is registered under: <c>CREATE TABLE sales.orders</c> registers <c>sales.orders</c>, which lives in schema
/// <c>sales</c> with local name <c>orders</c>. An unqualified name lives in <see cref="DefaultSchema"/>.
/// </summary>
internal static class QualifiedName
{
    /// <summary>The schema of an unqualified name, as <c>information_schema</c> reports it.</summary>
    internal const string DefaultSchema = "public";

    /// <summary>Splits a registered name at its first dot.</summary>
    /// <param name="name">The name the object is registered under.</param>
    /// <returns>The schema (<see cref="DefaultSchema"/> when unqualified) and the local name.</returns>
    internal static (string Schema, string LocalName) Split(string name)
    {
        int dot = name.IndexOf('.');
        return dot > 0 && dot < name.Length - 1
            ? (name[..dot], name[(dot + 1)..])
            : (DefaultSchema, name);
    }

    /// <summary>The schema part of a registered name, or <c>null</c> when it is unqualified.</summary>
    /// <param name="name">The name the object is registered under.</param>
    /// <returns>The explicit schema, or <c>null</c>.</returns>
    internal static string? ExplicitSchema(string name)
    {
        int dot = name.IndexOf('.');
        return dot > 0 && dot < name.Length - 1 ? name[..dot] : null;
    }
}
