// <copyright file="DialectProfile.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

/// <summary>
/// The semantic contract of one active SQL dialect profile (spec 010). A profile is selected per database/session
/// in configuration or a connection string; the engine never guesses a dialect per statement. Native and Sqlite
/// are implemented in Phase 2; PostgreSQL (Phase 3) and T-SQL (Phase 4) are declared but rejected until implemented.
/// </summary>
public sealed class DialectProfile
{
    private DialectProfile(
        SqlDialectKind kind,
        string name,
        bool supportsSqliteRowIdNames,
        bool impliesSqliteIntegerAffinity,
        bool isImplemented,
        string? notImplementedReason)
    {
        Kind = kind;
        Name = name;
        SupportsSqliteRowIdNames = supportsSqliteRowIdNames;
        ImpliesSqliteIntegerAffinity = impliesSqliteIntegerAffinity;
        IsImplemented = isImplemented;
        NotImplementedReason = notImplementedReason;
    }

    /// <summary>Gets the profile kind.</summary>
    public SqlDialectKind Kind { get; }

    /// <summary>Gets the display name of the profile.</summary>
    public string Name { get; }

    /// <summary>Gets whether SQLite's <c>rowid</c>/<c>oid</c>/<c>_rowid_</c> names resolve in this profile.</summary>
    public bool SupportsSqliteRowIdNames { get; }

    /// <summary>Gets whether declared <c>INTEGER</c> maps to 64-bit (SQLite affinity) in this profile.</summary>
    public bool ImpliesSqliteIntegerAffinity { get; }

    /// <summary>Gets whether the profile's execution semantics are implemented.</summary>
    public bool IsImplemented { get; }

    /// <summary>Gets the reason the profile is not implemented yet, or <see langword="null"/> when it is.</summary>
    public string? NotImplementedReason { get; }

    /// <summary>Gets the profile for <paramref name="kind"/>.</summary>
    /// <param name="kind">The dialect kind.</param>
    /// <returns>The profile.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The enum value is unknown.</exception>
    public static DialectProfile For(SqlDialectKind kind) => kind switch
    {
        SqlDialectKind.Native => new DialectProfile(
            kind, "Native", supportsSqliteRowIdNames: true, impliesSqliteIntegerAffinity: false,
            isImplemented: true, notImplementedReason: null),
        SqlDialectKind.Sqlite => new DialectProfile(
            kind, "SQLite", supportsSqliteRowIdNames: true, impliesSqliteIntegerAffinity: true,
            isImplemented: true, notImplementedReason: null),
        SqlDialectKind.Postgres => new DialectProfile(
            kind, "PostgreSQL", supportsSqliteRowIdNames: false, impliesSqliteIntegerAffinity: false,
            isImplemented: false,
            notImplementedReason: "The PostgreSQL dialect profile is planned for Phase 3 (specs/010-dialect-profiles-ulid-rowid/spec.md) and is not implemented yet."),
        SqlDialectKind.TSql => new DialectProfile(
            kind, "T-SQL", supportsSqliteRowIdNames: false, impliesSqliteIntegerAffinity: false,
            isImplemented: false,
            notImplementedReason: "The T-SQL dialect profile is planned for Phase 4 (specs/010-dialect-profiles-ulid-rowid/spec.md) and is not implemented yet."),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown SQL dialect kind."),
    };

    /// <summary>
    /// Refuses a dialect profile whose semantics are not implemented yet, instead of silently executing it with
    /// another dialect's behaviour.
    /// </summary>
    /// <param name="kind">The requested dialect kind.</param>
    /// <exception cref="NotSupportedException">The profile is declared but not implemented.</exception>
    public static void EnsureImplemented(SqlDialectKind kind)
    {
        var profile = For(kind);
        if (!profile.IsImplemented)
        {
            throw new NotSupportedException(profile.NotImplementedReason);
        }
    }
}
