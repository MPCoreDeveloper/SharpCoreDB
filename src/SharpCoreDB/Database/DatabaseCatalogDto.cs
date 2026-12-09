// <copyright file="DatabaseCatalogDto.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB;

using SharpCoreDB.Services;

/// <summary>
/// The catalog objects a database owns beside its tables — views, stored procedures and the table-level CHECK
/// constraints single-file storage keeps outside the table directory — as one versioned document.
/// <para>
/// Both storage layouts persist this same shape: directory storage under the metadata document's
/// <c>catalog</c> key, single-file storage in the <c>sys:catalog</c> block. Up to 2.3.7 neither did, so a
/// <c>CREATE VIEW</c> or <c>CREATE PROCEDURE</c> was visible to the session that issued it and gone for the next
/// handle — which is what a client's per-call metadata route opens.
/// </para>
/// <para>
/// Every member is optional and absent means "none", so a document written before a field existed keeps working and
/// an unknown <see cref="Version"/> is read as "written by a newer engine": the objects it carries are still read,
/// because they are additive by construction.
/// </para>
/// </summary>
public sealed class DatabaseCatalogDto
{
    /// <summary>The catalog document version this engine writes.</summary>
    public const int CurrentVersion = 1;

    /// <summary>Gets or sets the document version.</summary>
    public int Version { get; set; } = CurrentVersion;

    /// <summary>Gets or sets the registered views.</summary>
    public List<PersistedViewDto>? Views { get; set; }

    /// <summary>Gets or sets the registered stored procedures.</summary>
    public List<PersistedProcedureDto>? Procedures { get; set; }

    /// <summary>
    /// Gets or sets the table-level <c>CHECK</c> expressions per table, keyed by table name. Only single-file storage
    /// needs this: its table directory has a per-column slot for a column CHECK but none for a table constraint.
    /// </summary>
    public Dictionary<string, List<string>>? TableChecks { get; set; }
}

/// <summary>One persisted view: its name, its defining <c>SELECT</c> and whether it is materialized.</summary>
public sealed class PersistedViewDto
{
    /// <summary>Gets or sets the view name.</summary>
    public string? Name { get; set; }

    /// <summary>Gets or sets the <c>SELECT</c> statement that defines the view.</summary>
    public string? SelectQuery { get; set; }

    /// <summary>Gets or sets whether the view was declared <c>MATERIALIZED</c>.</summary>
    public bool IsMaterialized { get; set; }
}

/// <summary>One persisted stored procedure: its name, its parameters and its body.</summary>
public sealed class PersistedProcedureDto
{
    /// <summary>Gets or sets the procedure name.</summary>
    public string? Name { get; set; }

    /// <summary>Gets or sets the declared parameters, in declaration order.</summary>
    public List<PersistedProcedureParameterDto>? Parameters { get; set; }

    /// <summary>Gets or sets the SQL body between <c>BEGIN</c> and <c>END</c>.</summary>
    public string? Body { get; set; }
}

/// <summary>One persisted procedure parameter.</summary>
public sealed class PersistedProcedureParameterDto
{
    /// <summary>Gets or sets the parameter name, including its <c>@</c> prefix.</summary>
    public string? Name { get; set; }

    /// <summary>Gets or sets the declared SQL type name.</summary>
    public string? TypeName { get; set; }

    /// <summary>Gets or sets the parameter direction.</summary>
    public ParameterMode Mode { get; set; }
}
