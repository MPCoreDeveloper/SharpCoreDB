// <copyright file="SequenceInfo.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.DataStructures;

using System.Globalization;

/// <summary>
/// Describes a sequence object (<c>CREATE SEQUENCE</c>) for metadata discovery (issue #874). Sequences have been
/// persisted with the catalogue since issue #789, but no client could enumerate them: there was no metadata member,
/// no <c>information_schema.sequences</c> view and no gRPC field, so a schema export silently lost every sequence.
/// <para>
/// The record is filled from the same registry the catalogue persists, so a reopened database reports the same
/// sequences, with their current value, on both storage layouts.
/// </para>
/// <para>
/// Naming follows <see cref="TableInfo"/>: <see cref="Name"/> is the canonical flat name the engine resolves
/// (<c>order_seq</c>, or <c>sales.seq</c> for a sequence created schema-qualified) and is what
/// <c>NEXT VALUE FOR</c>, <c>nextval()</c> and <c>DROP SEQUENCE</c> accept; <see cref="Schema"/> and
/// <see cref="LocalName"/> are its two parts, split at the first dot as <c>information_schema</c> splits table names.
/// An unqualified sequence lives in the default schema, <c>public</c>.
/// </para>
/// </summary>
public sealed record SequenceInfo
{
    /// <summary>The canonical flat name, schema prefix included when the sequence was created qualified.</summary>
    public required string Name { get; init; }

    /// <summary>The schema part of <see cref="Name"/>, or <c>public</c> for an unqualified sequence. Never null.</summary>
    public required string Schema { get; init; }

    /// <summary>The name without its schema prefix (equal to <see cref="Name"/> for an unqualified sequence).</summary>
    public required string LocalName { get; init; }

    /// <summary>The declared <c>START WITH</c> value — the first value <c>NEXT VALUE FOR</c> returns.</summary>
    public long StartWith { get; init; }

    /// <summary>The declared <c>INCREMENT BY</c> step.</summary>
    public long IncrementBy { get; init; }

    /// <summary>
    /// The value the sequence last handed out, or <see langword="null"/> before the first <c>NEXT VALUE FOR</c>
    /// (the next call then returns <see cref="StartWith"/>).
    /// </summary>
    public long? CurrentValue { get; init; }

    /// <summary>
    /// Gets a <c>CREATE SEQUENCE</c> statement that recreates the declared definition:
    /// <c>CREATE SEQUENCE name START WITH n INCREMENT BY n</c>. The current value is not part of the definition; an
    /// exporter that wants the copy to continue where this one stopped can emit
    /// <c>START WITH <see cref="CurrentValue"/> + <see cref="IncrementBy"/></c> instead.
    /// </summary>
    /// <returns>The statement, without a trailing semicolon.</returns>
    public string GetCreateScript() =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"CREATE SEQUENCE {QuoteName(Name)} START WITH {StartWith} INCREMENT BY {IncrementBy}");

    /// <summary>Writes each dot-separated part bare when it is a plain identifier, else double-quoted.</summary>
    private static string QuoteName(string name)
    {
        var parts = name.Split('.');
        for (int i = 0; i < parts.Length; i++)
        {
            parts[i] = IsPlainIdentifier(parts[i]) ? parts[i] : "\"" + parts[i].Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        }

        return string.Join('.', parts);
    }

    private static bool IsPlainIdentifier(string part)
    {
        if (part.Length == 0 || !(char.IsAsciiLetter(part[0]) || part[0] == '_'))
        {
            return false;
        }

        foreach (var c in part)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_'))
            {
                return false;
            }
        }

        return true;
    }
}
