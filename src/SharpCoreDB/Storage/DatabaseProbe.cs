// <copyright file="DatabaseProbe.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Storage;

using System;
using System.Buffers.Binary;
using System.IO;
using SharpCoreDB.Services.Cryptography;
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

    /// <summary>Bytes read from a directory metadata file to recognise plaintext JSON without decrypting it.</summary>
    private const int JsonProbeLength = 256;

    /// <summary>
    /// Identifies <paramref name="path"/> as a SharpCoreDB database, a foreign file, or nothing at all.
    /// </summary>
    /// <param name="path">A single-file database (<c>*.scdb</c>) or a directory-layout database.</param>
    /// <returns>What the path is, described by <see cref="DatabaseIdentity"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="path"/> is null or blank.</exception>
    public static DatabaseIdentity Identify(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        // The path is what the caller asked about — a tool listing a folder — so probing it is the whole job of this
        // method and not an oracle. Suppressed with a #pragma because the security analyzer reported the File.Exists /
        // Directory.Exists pair on these lines with a NOSONAR comment and left the finding open (see
        // DatabaseRegistry.ExistsOnDisk).
#pragma warning disable S2083, S6549 // the caller's own candidate path; the probe is this method's contract
        if (File.Exists(path))
        {
            return IdentifySingleFile(path);
        }

        if (Directory.Exists(path))
        {
            return IdentifyDirectory(path);
        }
#pragma warning restore S2083, S6549

        var identity = DatabaseIdentity.NotADatabase("The path does not exist.");
        return identity with { MayCreate = true };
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
        var isAgile = formatVersion == ScdbFileHeader.FORMAT_VERSION_AGILE;
        var isSupported = formatVersion == ScdbFileHeader.CURRENT_VERSION || isAgile;

        var identity = new DatabaseIdentity(
            IsDatabase: true,
            Layout: DatabaseLayout.SingleFile,
            IsEncrypted: encryptionMode != ScdbFileHeader.ENCRYPTION_MODE_NONE,
            FormatVersion: formatVersion,
            IsFormatVersionSupported: isSupported,
            Detail: isSupported
                ? null
                : $"Format version {formatVersion} is not the current version {ScdbFileHeader.CURRENT_VERSION}: " +
                  "a read-write open migrates it (a copy of the file is kept), a read-only open refuses it.");

        if (isAgile && encryptionMode == ScdbFileHeader.ENCRYPTION_MODE_AGILE)
        {
            var bootstrap = TryReadBootstrap(path, header);
            if (bootstrap is not null)
            {
                identity = identity with
                {
                    AeadSuite = bootstrap.AeadSuite,
                    KdfSuite = bootstrap.KdfSuite,
                    WrapCount = bootstrap.Wraps.Count,
                };
            }
        }

        return identity;
    }

    /// <summary>Reads and authenticates the CryptoBootstrap record of an agile v3 file without a password.</summary>
    private static CryptoBootstrap? TryReadBootstrap(string path, byte[] header)
    {
        var offset = BinaryPrimitives.ReadUInt32LittleEndian(
            header.AsSpan(ScdbFileHeader.CRYPTO_BOOTSTRAP_OFFSET_FIELD, sizeof(uint)));
        var length = BinaryPrimitives.ReadUInt32LittleEndian(
            header.AsSpan(ScdbFileHeader.CRYPTO_BOOTSTRAP_LENGTH_FIELD, sizeof(uint)));
        if (offset != ScdbFileHeader.CRYPTO_BOOTSTRAP_OFFSET ||
            length < CryptoBootstrap.CoreSize + CryptoBootstrap.ChecksumSize ||
            length > CryptoBootstrap.MaxSerializedSize)
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1);
            stream.Position = offset;
            var bytes = new byte[length];
            if (stream.ReadAtLeast(bytes, (int)length, throwOnEndOfStream: false) != length)
            {
                return null;
            }

            return CryptoBootstrap.TryParse(bytes, out var bootstrap) ? bootstrap : null;
        }
        catch (IOException)
        {
            return null;
        }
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
        // A fixed file name inside the directory the caller named, so the probe can only answer about that directory's
        // own metadata file.
#pragma warning disable S2083, S6549 // fixed metadata file inside the caller's own database directory
        if (!File.Exists(metadataPath))
        {
            return new DatabaseIdentity(
                IsDatabase: false,
                Layout: DatabaseLayout.Directory,
                IsEncrypted: false,
                FormatVersion: null,
                IsFormatVersionSupported: true,
                Detail: $"The directory holds no {MetadataFileName} yet, so this database has not been created. " +
                        "A read-write open creates it here.",
                MayCreate: true);
        }
#pragma warning restore S2083, S6549

        return new DatabaseIdentity(
            IsDatabase: true,
            Layout: DatabaseLayout.Directory,
            IsEncrypted: !LooksLikeJson(metadataPath),
            FormatVersion: null,
            IsFormatVersionSupported: true,
            Detail: null);
    }

    /// <summary>
    /// True when the file starts as a JSON object, which is how plaintext metadata is stored.
    /// </summary>
    /// <param name="path">Path of the metadata file.</param>
    /// <returns><c>true</c> for plaintext metadata.</returns>
    private static bool LooksLikeJson(string path)
    {
        Span<byte> head = stackalloc byte[JsonProbeLength];
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
            int read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            return LooksLikeJsonObjectPrefix(head[..read]);
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>
    /// Recognises the start of a JSON object in a probe window. A single leading <c>{</c> is not enough:
    /// an encrypted AES-GCM frame starts with a random 12-byte nonce, and one in 256 nonces starts with
    /// <c>0x7B</c> (<c>{</c>) — that made an encrypted directory database report <c>IsEncrypted = false</c>
    /// on Linux and macOS CI. Requiring the object's first key syntax (<c>{"key":</c>) or an empty object
    /// (<c>{}</c>) makes random ciphertext indistinguishable from plaintext JSON with negligible probability.
    /// </summary>
    /// <param name="bytes">The prefix read from the metadata file.</param>
    /// <returns><c>true</c> when the prefix is a JSON object start.</returns>
    internal static bool LooksLikeJsonObjectPrefix(ReadOnlySpan<byte> bytes)
    {
        int index = 0;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            index = 3;
        }

        while (index < bytes.Length && IsJsonWhitespace(bytes[index]))
        {
            index++;
        }

        if (index >= bytes.Length || bytes[index++] != (byte)'{')
        {
            return false;
        }

        while (index < bytes.Length && IsJsonWhitespace(bytes[index]))
        {
            index++;
        }

        if (index >= bytes.Length)
        {
            return false;
        }

        if (bytes[index] == (byte)'}')
        {
            return true;
        }

        if (bytes[index] != (byte)'"')
        {
            return false;
        }

        index++;
        while (index < bytes.Length)
        {
            byte value = bytes[index++];
            if (value == (byte)'"')
            {
                while (index < bytes.Length && IsJsonWhitespace(bytes[index]))
                {
                    index++;
                }

                return index < bytes.Length && bytes[index] == (byte)':';
            }

            if (value == (byte)'\\')
            {
                if (index >= bytes.Length)
                {
                    return false;
                }

                index++;
                continue;
            }

            if (value < 0x20)
            {
                return false;
            }
        }

        return false;
    }

    private static bool IsJsonWhitespace(byte value) =>
        value is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t';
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

    /// <summary>Gets the AEAD suite id of an agile v3 database, when known (issue #767).</summary>
    public AeadSuiteId? AeadSuite { get; init; }

    /// <summary>Gets the KDF suite id of an agile v3 database, when known (issue #767).</summary>
    public KdfSuiteId? KdfSuite { get; init; }

    /// <summary>Gets the number of key wraps of an agile v3 database, when known (issue #767).</summary>
    public int? WrapCount { get; init; }
}
