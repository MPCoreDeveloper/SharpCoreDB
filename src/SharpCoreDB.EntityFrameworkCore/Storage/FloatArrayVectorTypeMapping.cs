// <copyright file="FloatArrayVectorTypeMapping.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore.Storage;

using Microsoft.EntityFrameworkCore.Storage;
using SharpCoreDB.EntityFrameworkCore.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

/// <summary>
/// Issue #946: a <c>float[]</c> property maps to the engine's <c>VECTOR</c> column type. The literal is the engine's
/// bracketed vector form (<c>[0.5, 0.25]</c>), which the parser and the engine's vector codec read back as a
/// <c>float[]</c>. Issue #1035: the mapping is experimental (<c>SCDB9105</c>), the provider's counterpart of EF Core
/// 11's <c>EF9105</c> SQL Server vector type.
/// </summary>
[Experimental(SharpCoreDBDiagnostics.ExperimentalVectorApi)]
public sealed class FloatArrayVectorTypeMapping : RelationalTypeMapping
{
    /// <summary>Initializes a new instance of the <see cref="FloatArrayVectorTypeMapping"/> class.</summary>
    public FloatArrayVectorTypeMapping()
        : base(new RelationalTypeMappingParameters(
            new CoreTypeMappingParameters(typeof(float[])),
            "VECTOR",
            StoreTypePostfix.None,
            System.Data.DbType.Object))
    {
    }

    private FloatArrayVectorTypeMapping(RelationalTypeMappingParameters parameters)
        : base(parameters)
    {
    }

    /// <summary>Formats a vector as the engine's bracketed literal (<c>[0.5, 0.25]</c>).</summary>
    /// <param name="vector">The vector to format.</param>
    /// <returns>The literal text.</returns>
    public static string FormatVector(float[] vector)
    {
        var builder = new StringBuilder("[");
        for (int i = 0; i < vector.Length; i++)
        {
            if (i > 0)
            {
                builder.Append(", ");
            }

            builder.Append(vector[i].ToString("R", CultureInfo.InvariantCulture));
        }

        return builder.Append(']').ToString();
    }

    /// <inheritdoc />
    protected override RelationalTypeMapping Clone(RelationalTypeMappingParameters parameters) =>
        new FloatArrayVectorTypeMapping(parameters);

    /// <inheritdoc />
    protected override string GenerateNonNullSqlLiteral(object value) =>
        value is float[] vector ? FormatVector(vector) : base.GenerateNonNullSqlLiteral(value);
}
