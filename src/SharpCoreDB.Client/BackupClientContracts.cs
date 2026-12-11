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
public sealed record BackupDescriptor(
    string Id,
    string Database,
    BackupKind Kind,
    DateTimeOffset CreatedUtc,
    long SizeBytes,
    string Path,
    string? BaseId)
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
public sealed record RestoreOutcome(
    string Database,
    string BackupId,
    string RestoredPath,
    long BytesRestored,
    bool Validated,
    bool RolledBack);

/// <summary>
/// Maps the backup kind between the typed enum and the wire spelling (issue #659).
/// </summary>
public static class BackupKindNames
{
    /// <summary>
    /// Parses the wire spelling the server uses (<c>full</c> | <c>differential</c> | <c>incremental</c>). An unknown
    /// value maps to <see cref="BackupKind.Full"/> instead of throwing, so a newer server cannot break an older
    /// client's list; the caller keeps the original string in <see cref="BackupDescriptor.RawKind"/>.
    /// </summary>
    /// <param name="wireKind">The wire value, or <see langword="null"/>.</param>
    /// <returns>The typed kind.</returns>
    public static BackupKind Parse(string? wireKind) => wireKind?.Trim().ToLowerInvariant() switch
    {
        "incremental" => BackupKind.Incremental,
        "differential" => BackupKind.Differential,
        _ => BackupKind.Full,
    };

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
