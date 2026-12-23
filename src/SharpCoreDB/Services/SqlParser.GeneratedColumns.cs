// <copyright file="SqlParser.GeneratedColumns.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using SharpCoreDB.Interfaces;

/// <summary>
/// SqlParser partial: the profile the generated-column write refusals answer in (<see cref="GeneratedColumnWrites"/>).
/// A user INSERT that names a generated column, or an UPDATE / upsert that assigns one, is refused in every profile —
/// SQLite and PostgreSQL both refuse it — with SQLite's message, or PostgreSQL's under the PostgreSQL profile.
/// </summary>
public partial class SqlParser
{
    /// <summary>Gets the SQL profile in effect for this statement (a session override wins over the configuration).</summary>
    private SqlDialectKind EffectiveDialect => DialectContext.Effective(config?.SqlDialect ?? SqlDialectKind.Native);
}
