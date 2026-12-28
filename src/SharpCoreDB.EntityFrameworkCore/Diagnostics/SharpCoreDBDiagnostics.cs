// <copyright file="SharpCoreDBDiagnostics.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.EntityFrameworkCore.Diagnostics;

using System.Diagnostics.CodeAnalysis;

/// <summary>
/// Issue #1035: the ids of the diagnostics the SharpCoreDB EF Core provider reports, in the
/// <c>EF####</c>/<c>&lt;prefix&gt;####</c> shape EF Core uses for its own (<c>EFDiagnostics</c>): an id per
/// <see cref="ExperimentalAttribute"/> so a consumer gets a named warning with a named opt-in instead of a silent
/// behaviour change.
/// </summary>
public static class SharpCoreDBDiagnostics
{
    /// <summary>
    /// The id of the <see cref="ExperimentalAttribute"/> that marks the provider's vector API — the vector type
    /// mapping, <c>HasVectorIndex</c>, <c>EF.Functions.VectorDistance</c> and
    /// <c>VectorSearch(...).WithApproximate()</c>. It is the provider's own id on purpose: EF Core 11 marks the SQL
    /// Server vector API experimental with <c>EF9105</c>, and a consumer who suppresses that id (or has no SQL Server
    /// reference at all) still sees this provider's warning. Opt in by suppressing the id where the API is used —
    /// <c>#pragma warning disable SCDB9105</c> or <c>&lt;NoWarn&gt;$(NoWarn);SCDB9105&lt;/NoWarn&gt;</c>.
    /// </summary>
    public const string ExperimentalVectorApi = "SCDB9105";

    /// <summary>
    /// The id of the <see cref="ExperimentalAttribute"/> that marks the provider's <c>EF.Functions.JsonContains</c> —
    /// EF Core 11 marks the SQL Server one experimental with <c>EF9106</c>, so the provider's own spelling carries the
    /// same opt-in contract under its own id. Opt in by suppressing the id where the API is used —
    /// <c>#pragma warning disable SCDB9106</c> or <c>&lt;NoWarn&gt;$(NoWarn);SCDB9106&lt;/NoWarn&gt;</c>.
    /// </summary>
    public const string ExperimentalJsonApi = "SCDB9106";
}
