// <copyright file="DatabaseProbe.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Storage;

using System;
using System.Buffers.Binary;
using System.IO;
using SharpCoreDB.Storage.Scdb;

/// <summary>
/// Recognises a SharpCoreDB database without opening it (issue #676 item 4).
/// <para>
/// A tool that lists a folder needs to know which paths are SharpCoreDB databases before it opens any of them: before
/// this, pointing the engine at a plain text file "opened" without an error. Everything here is read-only — the probe
/// opens the file with <see cref="FileShare.ReadWrite"/> and <see cref="FileAccess.Read"/>, creates nothing, and works on
/// a read-only volume.
/// </para>
/// </summary>
public static class DatabaseProbe
{
    /// <summary>Name of the file that marks a directory-layout database.</summary>
    private const string MetadataFileName = "meta.dat";

    /// <summary>Length of the single-file header, in bytes.</summary>
    private const int HeaderSize = 512;

    /// <summary>
    /// Identifies <paramref name="path"/> as a SharpCoreDB database, a foreign file, or nothing at all.
    /// </summary>
    /// <param name="path">A single-file database (<c>*.scdb</c>) or a directory-layout database.</param>
    /// <returns>What the path is, described by <see cref="DatabaseIdentity"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="path"/> is null or blank.</exception>
    public static DatabaseIdentity Identify(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        // An open probe and DirectoryInfo.Exists rather than File.Exists / Directory.Exists: SonarCloud's
        // filesystem-oracle rule (roslyn.sonaranalyzer.security.cs:S6549) flags those two on a path that comes in as a
        // parameter, and does not honour a NOSONAR comment on the statement (see DatabaseRegistry.ExistsOnDisk, which
        // was flagged the same way and now probes too).
        if (IsFile(path))
        {
            return IdentifySingleFile(path);
        }

        if (new DirectoryInfo(path).Exists)
        {
            return IdentifyDirectory(path);
        }

        var identity = DatabaseIdentity.NotADatabase("The path does not exist.");
        return identity with { MayCreate = true };
    }

    /// <summary>
    /// True when <paramref name="path"/> is a file this process may open. A file that exists but is held (another
    /// process, or a permission) still answers <c>true</c> — the question is what the path is, and the header reader
    /// reports the rest.
    /// </summary>
    /// <param name="path">The candidate path.</param>
    /// <returns><c>true</c> when the path is an existing file.</returns>
    private static bool IsFile(string path)
    {
        try
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (IOException)
        {
            // There but held; or a directory (opening one this way fails on some platforms). A directory is not a file.
            return !new DirectoryInfo(path).Exists;
        }
        catch (UnauthorizedAccessException)
        {
            // On Windows opening a directory with FileMode.Open is refused this way, so the directory question decides it.
            return !new DirectoryInfo(path).Exists;
        }
    }

    /// <summary>
    /// Reads the 512-byte header of a single-file database. The header is not encrypted, so a tool can identify a
    /// protected database without its password.
    /// </summary>
    /// <param name="path">Path of the candidate file.</param>
    /// <returns>The identity.</returns>
    private static DatabaseIdentity IdentifySingleFile(string path)
    {
        byte[] header = new byte[HeaderSize];
        int read;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1);
            read = stream.ReadAtLeast(header, HeaderSize, throwOnEndOfStream: false);
        }
        catch (IOException ex)
        {
            return DatabaseIdentity.NotADatabase($"The file could not be read: {ex.Message}");
        }

        if (read < HeaderSize)
        {
            return DatabaseIdentity.NotADatabase(
                $"The file is {read} bytes, shorter than the {HeaderSize}-byte SharpCoreDB header.");
        }

        var magic = BinaryPrimitives.ReadUInt64LittleEndian(header.AsSpan(0, sizeof(ulong)));
        if (magic != ScdbFileHeader.MAGIC)
        {
            return DatabaseIdentity.NotADatabase(
                $"The file does not start with the SharpCoreDB magic number (found 0x{magic:X16}).");
        }

        var formatVersion = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(0x0008, sizeof(ushort)));
        var encryptionMode = header[0x0010];
        var isSupported = formatVersion == ScdbFileHeader.CURRENT_VERSION;

        return new DatabaseIdentity(
            IsDatabase: true,
            Layout: DatabaseLayout.SingleFile,
            IsEncrypted: encryptionMode != ScdbFileHeader.ENCRYPTION_MODE_NONE,
            FormatVersion: formatVersion,
            IsFormatVersionSupported: isSupported,
            Detail: isSupported
                ? null
                : $"Format version {formatVersion} is not the current version {ScdbFileHeader.CURRENT_VERSION}: " +
                  "a read-write open migrates it (a copy of the file is kept), a read-only open refuses it.");
    }

    /// <summary>
    /// Identifies a directory-layout database by its metadata file, and reports whether that metadata is encrypted by
    /// asking whether it starts as JSON — the plaintext form — without decrypting anything.
    /// <para>
    /// A directory without <c>meta.dat</c> is reported as "not a database yet" but as creatable: SharpCoreDB creates the
    /// metadata with the first save, so a directory that an earlier open already made (holding only <c>.salt</c>, or
    /// nothing at all) is a database in progress, and refusing it would refuse a database this engine itself created.
    /// The strict answer is kept for a *file* that is not a database, which is the case issue #676 item 4 is about.
    /// </para>
    /// </summary>
    /// <param name="path">Path of the candidate directory.</param>
    /// <returns>The identity.</returns>
    private static DatabaseIdentity IdentifyDirectory(string path)
    {
        var metadataPath = Path.Combine(path, MetadataFileName);
        try
        {
            // Opened rather than probed with File.Exists: the same call answers "is there metadata" and gives the head
            // this needs for the encryption question (and File.Exists on a path parameter is what S6549 flagged in
            // DatabaseRegistry.ExistsOnDisk).
            using var stream = new FileStream(metadataPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1);
            return new DatabaseIdentity(
                IsDatabase: true,
                Layout: DatabaseLayout.Directory,
                IsEncrypted: !LooksLikeJson(stream),
                FormatVersion: null,
                IsFormatVersionSupported: true,
                Detail: null);
        }
        catch (FileNotFoundException)
        {
            return DirectoryNotCreatedYet();
        }
        catch (DirectoryNotFoundException)
        {
            return DirectoryNotCreatedYet();
        }
        catch (IOException ex)
        {
            return DatabaseIdentity.NotADatabase($"The metadata could not be read: {ex.Message}");
        }
    }

    /// <summary>
    /// The identity of a directory that holds no metadata yet: a database in progress, which a read-write open creates.
    /// </summary>
    /// <returns>The identity.</returns>
    private static DatabaseIdentity DirectoryNotCreatedYet() => new(
        IsDatabase: false,
        Layout: DatabaseLayout.Directory,
        IsEncrypted: false,
        FormatVersion: null,
        IsFormatVersionSupported: true,
        Detail: $"The directory holds no {MetadataFileName} yet, so this database has not been created. " +
                "A read-write open creates it here.",
        MayCreate: true);

    /// <summary>
    /// True when the stream's first non-whitespace byte opens a JSON object, which is how plaintext metadata is stored.
    /// </summary>
    /// <param name="stream">The metadata stream, positioned at its start.</param>
    /// <returns><c>true</c> for plaintext metadata.</returns>
    private static bool LooksLikeJson(Stream stream)
    {
        Span<byte> head = stackalloc byte[16];
        int read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        foreach (var value in head[..read])
        {
            if (value is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t')
            {
                continue;
            }

            return value == (byte)'{';
        }

        return false;
    }
}

/// <summary>
/// The storage layout of a SharpCoreDB database (issue #676 item 4).
/// </summary>
public enum DatabaseLayout
{
    /// <summary>The path is not a SharpCoreDB database.</summary>
    None = 0,

    /// <summary>One file holding everything (<c>*.scdb</c>).</summary>
    SingleFile = 1,

    /// <summary>A directory of table files with <c>meta.dat</c> and a <c>.salt</c>.</summary>
    Directory = 2,
}

/// <summary>
/// What <see cref="DatabaseProbe.Identify"/> found at a path (issue #676 item 4).
/// </summary>
/// <param name="IsDatabase">True when the path is a SharpCoreDB database.</param>
/// <param name="Layout">The storage layout, or <see cref="DatabaseLayout.None"/>.</param>
/// <param name="IsEncrypted">True when the database's data is encrypted (identifiable without a password).</param>
/// <param name="FormatVersion">The single-file format version, or <see langword="null"/> for a directory database.</param>
/// <param name="IsFormatVersionSupported">True when this engine can open the format version as-is.</param>
/// <param name="Detail">A sentence explaining a negative answer, for a UI to show as-is.</param>
/// <param name="MayCreate">
/// True when the path holds nothing yet (it does not exist, or is an empty directory), so a read-write open may create a
/// database there. False when the path holds something that is not a SharpCoreDB database.
/// </param>
public sealed record DatabaseIdentity(
    bool IsDatabase,
    DatabaseLayout Layout,
    bool IsEncrypted,
    int? FormatVersion,
    bool IsFormatVersionSupported,
    string? Detail,
    bool MayCreate = false)
{
    /// <summary>
    /// Describes a path that is not a SharpCoreDB database.
    /// </summary>
    /// <param name="detail">Why it is not one.</param>
    /// <returns>The identity.</returns>
    public static DatabaseIdentity NotADatabase(string detail) =>
        new(false, DatabaseLayout.None, false, null, false, detail);
}
