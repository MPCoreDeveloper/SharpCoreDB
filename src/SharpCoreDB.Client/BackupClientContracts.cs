// <copyright file="BackupClientContracts.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Client;

/// <summary>
/// The kind of backup the server takes (issue #659), typed instead of the wire spelling
/// (<c>full</c> | <c>differential</c> | <c>incremental</c>) so a caller does not re-implement the parsing.
/// </summary>
public enum BackupKind
{
    /// <summary>A full backup — the base every delta is measured against.</summary>
    Full = 0,

    /// <summary>An incremental backup: everything since the base backup, by file delta.</summary>
    Incremental = 1,

    /// <summary>A differential backup: the difference against the named full backup.</summary>
    Differential = 2,
}

/// <summary>
/// One backup the server holds (issue #659), the typed form of the protocol's <c>BackupInfo</c>.
/// </summary>
/// <param name="Id">Server-assigned backup id.</param>
/// <param name="Database">The database it belongs to.</param>
/// <param name="Kind">Its kind; an unknown wire value maps to <see cref="BackupKind.Full"/> — see <see cref="RawKind"/>.</param>
/// <param name="CreatedUtc">When it was taken, in UTC.</param>
/// <param name="SizeBytes">Its size on disk.</param>
/// <param name="Path">Where the server keeps it.</param>
/// <param name="BaseId">The backup it is measured against, or <see langword="null"/> for a full backup.</param>
/// <param name="ContentSha256">
/// The lower-case hex SHA-256 of the backup's stored payload recorded in its manifest (audit #10), or
/// <see langword="null"/> for a manifest written before the field existed.
/// </param>
public sealed record BackupDescriptor(
    string Id,
    string Database,
    BackupKind Kind,
    DateTimeOffset CreatedUtc,
    long SizeBytes,
    string Path,
    string? BaseId,
    string? ContentSha256 = null)
{
    /// <summary>
    /// The kind exactly as the server spelled it, so a value this client version does not know yet stays visible
    /// instead of being silently rewritten: an unknown kind must never make the list throw.
    /// </summary>
    public string RawKind { get; init; } = string.Empty;
}

/// <summary>
/// What a restore did (issue #659), the typed form of the protocol's <c>RestoreInfo</c>. The server performs the
/// restore and validates it; this client reports its facts unchanged and adds no retries or guesses of its own.
/// </summary>
/// <param name="Database">The database that was restored.</param>
/// <param name="BackupId">The backup that was restored.</param>
/// <param name="RestoredPath">Where the server put the restored files.</param>
/// <param name="BytesRestored">How many bytes were written.</param>
/// <param name="Validated">Whether the server validated the restored database.</param>
/// <param name="RolledBack">Whether the server rolled the restore back (the live database is then unchanged).</param>
/// <param name="ChecksumVerified">
/// Whether every backup in the restored chain carried a payload checksum and it matched before the live
/// database was touched (audit #10); <see langword="false"/> for a legacy manifest without one.
/// </param>
public sealed record RestoreOutcome(
    string Database,
    string BackupId,
    string RestoredPath,
    long BytesRestored,
    bool Validated,
    bool RolledBack,
    bool ChecksumVerified = false);

/// <summary>
/// What verifying a backup found (audit #10), the typed form of the protocol's <c>BackupVerification</c>.
/// </summary>
/// <param name="Database">The database the backup belongs to.</param>
/// <param name="BackupId">The verified backup.</param>
/// <param name="Kind">Its kind.</param>
/// <param name="ChecksumPresent">Whether every backup in the chain carries a manifest checksum.</param>
/// <param name="ChecksumVerified">Whether every checksum was present and matched the stored payload.</param>
/// <param name="TestRestoreValidated">Whether the server restored it to a temporary path and reopened it read-only.</param>
public sealed record BackupVerificationOutcome(
    string Database,
    string BackupId,
    BackupKind Kind,
    bool ChecksumPresent,
    bool ChecksumVerified,
    bool TestRestoreValidated)
{
    /// <summary>The kind exactly as the server spelled it, like <see cref="BackupDescriptor.RawKind"/>.</summary>
    public string RawKind { get; init; } = string.Empty;
}

/// <summary>
/// Maps the backup kind between the typed enum and the wire spelling (issue #659).
/// </summary>
public static class BackupKindNames
{
    /// <summary>
    /// Parses the wire spelling the server uses (<c>full</c> | <c>differential</c> | <c>incremental</c>).
    /// An unknown non-empty value is rejected instead of silently being treated as <see cref="BackupKind.Full"/>
    /// (issue #1213); callers that display a list from a newer server can preserve the raw value with
    /// <see cref="BackupDescriptor.RawKind"/>.
    /// </summary>
    /// <param name="wireKind">The wire value, or <see langword="null"/>.</param>
    /// <returns>The typed kind.</returns>
    /// <exception cref="ArgumentException">The value is not a known backup kind.</exception>
    public static BackupKind Parse(string? wireKind)
    {
        if (string.IsNullOrWhiteSpace(wireKind))
        {
            return BackupKind.Full;
        }

        return wireKind.Trim().ToLowerInvariant() switch
        {
            "full" => BackupKind.Full,
            "incremental" => BackupKind.Incremental,
            "differential" => BackupKind.Differential,
            _ => throw new ArgumentException($"Unknown backup kind '{wireKind}'.", nameof(wireKind)),
        };
    }

    /// <summary>Parses a wire kind for display, falling back to Full for values this client does not know.</summary>
    internal static BackupKind ParseForDisplay(string? wireKind)
    {
        try
        {
            return Parse(wireKind);
        }
        catch (ArgumentException)
        {
            return BackupKind.Full;
        }
    }

    /// <summary>Spells a typed kind the way the server expects it.</summary>
    /// <param name="kind">The typed kind.</param>
    /// <returns>The wire value.</returns>
    public static string ToWire(BackupKind kind) => kind switch
    {
        BackupKind.Incremental => "incremental",
        BackupKind.Differential => "differential",
        _ => "full",
    };
}

/// <summary>
/// Thrown when the server refuses a backup operation for a permission reason (issue #659). The backup RPCs are
/// administrator-only, so a <c>writer</c>/<c>reader</c> account reaches this one documented exception instead of a raw
/// <c>RpcException</c> that a caller has to know to decode.
/// </summary>
public sealed class BackupPermissionException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="BackupPermissionException"/> class.</summary>
    /// <param name="message">The message, which names the administrator requirement.</param>
    /// <param name="innerException">The gRPC failure the server returned.</param>
    public BackupPermissionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Thrown when the server refuses a backup or restore because its stored payload failed integrity verification
/// (audit #10: the SHA-256 no longer matches the manifest, or a test restore could not reopen it). A restore that
/// reaches this exception left the live database untouched.
/// </summary>
public sealed class BackupIntegrityException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="BackupIntegrityException"/> class.</summary>
    /// <param name="message">The server's explanation.</param>
    /// <param name="innerException">The gRPC failure the server returned.</param>
    public BackupIntegrityException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
