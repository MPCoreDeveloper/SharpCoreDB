// <copyright file="SharpCoreDBFlattenedProperties.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore;

using Microsoft.EntityFrameworkCore.Metadata;

/// <summary>
/// Issue #945: <c>entityType.GetProperties()</c> does not include the properties of a complex type
/// (<c>ComplexProperty(c =&gt; c.Address)</c>), so a provider that enumerates only those columns never creates, writes or
/// reads the flattened columns (<c>Address_Street</c>). <see cref="EnumerateFlattenedProperties"/> walks the entity's
/// own properties and then every complex type's, recursively; <c>property.GetColumnName()</c> answers the flattened
/// column name for them.
/// </summary>
internal static class SharpCoreDBFlattenedProperties
{
    /// <summary>Every mapped scalar property of <paramref name="type"/>, complex-type properties included.</summary>
    /// <param name="type">The entity type being mapped.</param>
    /// <returns>The entity's own properties, then those of each complex property, depth first.</returns>
    internal static IEnumerable<IReadOnlyProperty> EnumerateFlattenedProperties(this IReadOnlyTypeBase type)
    {
        foreach (var property in type.GetProperties())
        {
            yield return property;
        }

        foreach (var complexProperty in type.GetComplexProperties())
        {
            foreach (var property in EnumerateFlattenedProperties(complexProperty.ComplexType))
            {
                yield return property;
            }
        }
    }
}
