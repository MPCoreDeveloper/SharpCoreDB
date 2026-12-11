// <copyright file="ProcedureInfo.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.DataStructures;

using SharpCoreDB.Services;

/// <summary>
/// Describes one declared parameter of a stored procedure (issue #658).
/// </summary>
/// <param name="Name">Parameter name, including the <c>@</c> prefix the DDL declared it with.</param>
/// <param name="TypeName">The SQL type name as written in the DDL (<c>INTEGER</c>, <c>TEXT</c>, …).</param>
/// <param name="Mode">Parameter direction — <c>In</c>, <c>Out</c> or <c>InOut</c>.</param>
public sealed record ProcedureParameterInfo(string Name, string TypeName, ParameterMode Mode);

/// <summary>
/// Describes a stored procedure for metadata discovery (issue #658: procedures are persisted in the catalogue and
/// re-seeded on reopen, but no client could read them back — the metadata contract had no record for them,
/// <c>information_schema.routines</c> answered empty by design and the gRPC contract had no procedure field).
/// <para>
/// The record mirrors <see cref="ViewInfo"/>: it is the very definition the engine executes, so a consumer never has
/// to parse DDL to list or describe a procedure. It is filled from the database's own registry, which is persisted
/// with the catalogue on both storage layouts, so a reopened database reports it again.
/// </para>
/// </summary>
public sealed record ProcedureInfo
{
    /// <summary>Procedure name.</summary>
    public required string Name { get; init; }

    /// <summary>The declared parameters, in declaration order; empty when the procedure takes none.</summary>
    public IReadOnlyList<ProcedureParameterInfo> Parameters { get; init; } = [];

    /// <summary>The SQL body between <c>BEGIN</c> and <c>END</c>, without either keyword.</summary>
    public required string Body { get; init; }
}
