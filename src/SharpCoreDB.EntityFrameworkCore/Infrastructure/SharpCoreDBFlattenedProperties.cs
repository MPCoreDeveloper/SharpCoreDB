// <copyright file="SharpCoreDBFlattenedProperties.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

/// <summary>
/// Issue #945: <c>entityType.GetProperties()</c> does not include the properties of a complex type
/// (<c>ComplexProperty(c =&gt; c.Address)</c>), so a provider that enumerates only those columns never creates, writes or
/// reads the flattened columns (<c>Address_Street</c>). <see cref="EnumerateFlattenedProperties"/> walks the entity's
/// own properties and then every complex type's, recursively; <c>property.GetColumnName()</c> answers the flattened
/// column name for them.
/// Issue #1082: a complex type mapped to JSON (<c>ComplexProperty(c =&gt; c.Address, ab =&gt; ab.ToJson())</c>) is the
/// opposite shape — one <c>json</c> column for the whole complex type, its members JSON properties inside that
/// document. Its members carry the container's column name and a JSON property name, so they are not flattened
/// columns: <see cref="EnumerateFlattenedProperties"/> leaves them out and
/// <see cref="EnumerateJsonComplexProperties"/> names the one column they share.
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
            // Issue #1082: a JSON-mapped complex type is a single `json` column, never the flattened set.
            if (complexProperty.ComplexType.IsMappedToJson())
            {
                continue;
            }

            foreach (var property in EnumerateFlattenedProperties(complexProperty.ComplexType))
            {
                yield return property;
            }
        }
    }

    /// <summary>
    /// Issue #1082: the complex properties of <paramref name="type"/> that are mapped to a JSON column
    /// (<c>ToJson()</c>), depth first. A complex type inside a JSON-mapped one is part of that document and has no
    /// column of its own, so the walk does not descend into a JSON-mapped complex type.
    /// </summary>
    /// <param name="type">The entity type being mapped.</param>
    /// <returns>One entry per JSON column.</returns>
    internal static IEnumerable<IReadOnlyComplexProperty> EnumerateJsonComplexProperties(this IReadOnlyTypeBase type)
    {
        foreach (var complexProperty in type.GetComplexProperties())
        {
            if (complexProperty.ComplexType.IsMappedToJson())
            {
                yield return complexProperty;
                continue;
            }

            foreach (var nested in EnumerateJsonComplexProperties(complexProperty.ComplexType))
            {
                yield return nested;
            }
        }
    }
}
