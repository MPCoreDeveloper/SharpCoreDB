// <copyright file="DirectoryDdlUndoImage.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System.Buffers.Binary;
using System.Text;
using SharpCoreDB.Constants;

/// <summary>
/// The durable undo image of DDL executed inside a directory-layout transaction (issue #1097).
/// <para>
/// The directory layout keeps the row changes of a transaction in write-behind buffers and journals the inserted
/// row positions (<c>batch.undo</c>), but a schema change is not a row: <c>ALTER TABLE</c> rewrites or moves the
/// data file immediately and the metadata file is saved right after the statement. A process killed before
/// <c>COMMIT</c> therefore left the rewritten data file and the new schema on disk, with the uncommitted rows baked
/// into them — and the next open replayed the row journal against the new layout. Before such a change touches a
/// file, its current bytes are appended here (first snapshot per file per transaction) plus a marker for every file
/// a <c>CREATE TABLE</c> added; the next open restores the files when the transaction never committed, and a
/// committed transaction discards the image.
/// </para>
/// <para>
/// Format: the magic line, then repeated entries — <c>kind:byte</c>, a little-endian 32-bit name length, the UTF-8
/// file name (name only, never a path), and for a restore entry a little-endian 64-bit length with the bytes. Every
/// entry is flushed to the OS before the DDL statement runs; a process kill keeps the page cache, so an entry the
/// process wrote is there for the next open. A truncated tail belongs to a snapshot the kill interrupted before the
/// DDL changed anything and is ignored.
/// </para>
/// </summary>
internal static class DirectoryDdlUndoImage
{
    private const string ImageSuffix = "SCDB-DDL-UNDO-1\n";
    private const byte EntryRestore = 1;
    private const byte EntryDelete = 2;

    private static readonly byte[] Magic = Encoding.UTF8.GetBytes(ImageSuffix);

    /// <summary>Appends the current bytes of <paramref name="fileName"/> to the undo image (restore entry).</summary>
    /// <param name="imagePath">The undo image path in the database directory.</param>
    /// <param name="fileName">The file name to restore on rollback.</param>
    /// <param name="content">The file's current bytes.</param>
    internal static void AppendFile(string imagePath, string fileName, ReadOnlySpan<byte> content) =>
        AppendEntry(imagePath, EntryRestore, fileName, content);

    /// <summary>Appends a delete entry: <paramref name="fileName"/> did not exist before the transaction's DDL.</summary>
    /// <param name="imagePath">The undo image path in the database directory.</param>
    /// <param name="fileName">The file name to remove on rollback.</param>
    internal static void AppendDelete(string imagePath, string fileName) =>
        AppendEntry(imagePath, EntryDelete, fileName, ReadOnlySpan<byte>.Empty);

    private static void AppendEntry(string imagePath, byte kind, string fileName, ReadOnlySpan<byte> content)
    {
        var safeName = Path.GetFileName(fileName);
        if (string.IsNullOrEmpty(safeName))
        {
            return;
        }

        byte[] name = Encoding.UTF8.GetBytes(safeName);
        var fullImage = Path.GetFullPath(imagePath);
        var imageDirectory = Path.GetDirectoryName(fullImage);
        var safeImagePath = imageDirectory is null ? Path.GetFileName(fullImage) : Path.Combine(imageDirectory, Path.GetFileName(fullImage));
        using var stream = new FileStream(safeImagePath, FileMode.Append, FileAccess.Write, FileShare.Read, bufferSize: 0);
        if (stream.Length == 0)
        {
            stream.Write(Magic);
        }

        Span<byte> buffer = stackalloc byte[4];
        stream.WriteByte(kind);
        BinaryPrimitives.WriteInt32LittleEndian(buffer, name.Length);
        stream.Write(buffer);
        stream.Write(name);
        if (kind == EntryRestore)
        {
            Span<byte> length = stackalloc byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(length, content.Length);
            stream.Write(length);
            stream.Write(content);
        }

        stream.Flush();
    }

    /// <summary>
    /// Replays the undo image into <paramref name="databaseRoot"/> and removes it. Each restore entry writes its
    /// bytes back (idempotent, so a kill during the restore replays it safely), each delete entry removes the file,
    /// and a truncated tail entry is ignored. A missing image is a no-op.
    /// </summary>
    /// <param name="imagePath">The undo image path in the database directory.</param>
    /// <param name="databaseRoot">The database directory the entries resolve under.</param>
    /// <returns>
    /// The file names the image restored to their pre-transaction bytes or removed. The row journal
    /// (<c>batch.undo</c>) must not tombstone positions in these files: their bytes are already the state before
    /// the transaction, and a tombstone recorded for an uncommitted insert into a dropped-and-recreated table would
    /// otherwise delete a committed row at the same storage position.
    /// </returns>
    internal static HashSet<string> ApplyAndDelete(string imagePath, string databaseRoot)
    {
        var touched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // The root is rebuilt and every entry name re-applied through Path.GetFileName — the sanitiser
        // RecoverBatchUndoJournal uses — so an image entry can only name a file inside the database directory.
        var rootFull = Path.GetFullPath(databaseRoot);
        var rootParent = Path.GetDirectoryName(rootFull);
        var root = rootParent is null ? Path.GetFileName(rootFull) : Path.Combine(rootParent, Path.GetFileName(rootFull));
        var imageFull = Path.GetFullPath(imagePath);
        var imageParent = Path.GetDirectoryName(imageFull);
        var image = imageParent is null ? Path.GetFileName(imageFull) : Path.Combine(imageParent, Path.GetFileName(imageFull));

        FileStream? stream;
        try
        {
            stream = new FileStream(image, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 65536);
        }
        catch (FileNotFoundException)
        {
            return touched;
        }
        catch (DirectoryNotFoundException)
        {
            return touched;
        }

        using (stream)
        {
            Span<byte> magic = stackalloc byte[Magic.Length];
            if (stream.Length >= Magic.Length && TryReadExactly(stream, magic) && magic.SequenceEqual(Magic))
            {
                ApplyEntries(stream, root, touched);
            }
        }

        try
        {
            File.Delete(image);
        }
        catch (IOException)
        {
            // A leftover image only repeats the idempotent restore on the next open.
        }

        return touched;
    }

    private static void ApplyEntries(FileStream stream, string root, HashSet<string> touched)
    {
        Span<byte> int4 = stackalloc byte[4];
        Span<byte> int8 = stackalloc byte[8];
        while (stream.Position < stream.Length)
        {
            int kind = stream.ReadByte();
            if (kind != EntryRestore && kind != EntryDelete)
            {
                return;
            }

            if (!TryReadExactly(stream, int4))
            {
                return;   // truncated tail: the snapshot never completed, so its DDL never ran
            }

            int nameLength = BinaryPrimitives.ReadInt32LittleEndian(int4);
            if (nameLength <= 0 || nameLength > 4096 || stream.Length - stream.Position < nameLength)
            {
                return;
            }

            byte[] nameBytes = new byte[nameLength];
            if (!TryReadExactly(stream, nameBytes))
            {
                return;
            }

            var safeName = Path.GetFileName(Encoding.UTF8.GetString(nameBytes));
            if (safeName.Length == 0)
            {
                return;
            }

            var target = Path.Combine(root, safeName);
            touched.Add(safeName);
            if (kind == EntryDelete)
            {
                if (File.Exists(target))
                {
                    try
                    {
                        File.Delete(target);
                    }
                    catch (IOException)
                    {
                        // An orphan file the restored metadata does not name is harmless.
                    }
                }

                continue;
            }

            if (!TryReadExactly(stream, int8))
            {
                return;
            }

            long length = BinaryPrimitives.ReadInt64LittleEndian(int8);
            if (length < 0 || length > int.MaxValue || stream.Length - stream.Position < length)
            {
                return;
            }

            byte[] content = new byte[length];
            if (!TryReadExactly(stream, content))
            {
                return;
            }

            if (string.Equals(Path.GetFileName(target), PersistenceConstants.MetaFileName, StringComparison.OrdinalIgnoreCase))
            {
                // meta.dat is read whole through IStorage and has no cached handle; restore it atomically so a
                // kill during rollback cannot leave the metadata empty or partly written (issue #1289).
                AtomicFile.WriteAllBytes(target, content);
            }
            else
            {
                // Table files are restored idempotently: the image is replayed before Load() on the next open,
                // and writing through the destination works while the rolled-back tables still hold cached
                // handles on Windows.
                File.WriteAllBytes(target, content);
            }
        }
    }

    private static bool TryReadExactly(Stream stream, Span<byte> buffer)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int count = stream.Read(buffer[read..]);
            if (count == 0)
            {
                return false;
            }

            read += count;
        }

        return true;
    }
}
