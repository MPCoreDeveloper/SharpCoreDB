// <copyright file="SingleFileStorageProvider.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Storage;

using SharpCoreDB.Services;
using SharpCoreDB.Services.Cryptography;
using SharpCoreDB.Storage.Scdb;
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

/// <summary>
/// ✅ C# 15: Inline array for SHA256 checksum (32 bytes, zero heap allocation).
/// Used in hot paths to avoid allocating byte arrays for checksums.
/// </summary>
[InlineArray(32)]
file struct ChecksumBuffer
{
    private byte _element0;
}

/// <summary>
/// ✅ C# 15: Write operation record for batching disk writes (Task 1.3).
/// Used by write-behind cache to queue and batch operations efficiently.
/// </summary>
internal sealed record WriteOperation
{
    /// <summary>Unique block identifier in the storage system.</summary>
    required public string BlockName { get; init; }

    /// <summary>Block data to write to disk. Immutable array (copied from input).</summary>
    required public byte[] Data { get; init; }

    /// <summary>Pre-computed SHA256 checksum (32 bytes, from input data in memory).</summary>
    required public byte[] Checksum { get; init; }

    /// <summary>Byte offset in the file where this block will be written.</summary>
    required public ulong Offset { get; init; }

    /// <summary>Block registry entry to update after write.</summary>
    required public SharpCoreDB.Storage.Scdb.BlockEntry Entry { get; init; }

    /// <summary>Returns human-readable representation for debugging.</summary>
    public override string ToString() =>
        $"WriteOp({BlockName}, {Data.Length} bytes, offset: {Offset:X})";
}

/// <summary>
/// Single-file storage provider using .scdb format.
/// Features: Zero-copy reads, memory-mapped I/O, WAL, FSM, encryption.
/// C# 15: Uses modern async patterns, primary constructors, field keyword.
/// ✅ Phase 1 Optimized: Batched registry flush + pre-computed checksums.
/// </summary>
// SonarCloud S2083 ("I/O function should not be called with paths from untrusted data") flags the file
// operations in this class. That is this class's contract: it opens, migrates, backs up and deletes the database
// file at the path the host supplied, exactly as SQLite does. The path is never derived from SQL text or from
// network input — it is the argument the application passed to DatabaseOptions/DatabaseFactory, so the trust
// boundary is the host. SonarCloud's server-side security analyzer ignores Roslyn [SuppressMessage], so the rule
// is excluded per project settings for this file only (`sonar.issue.ignore.multicriteria`, recorded in
// sonar-project.properties and docs/quality/SONAR_AND_COVERAGE.md); a genuine path-injection elsewhere is still
// reported.
public sealed class SingleFileStorageProvider : IStorageProvider
{
    private readonly string _filePath;
    private readonly DatabaseOptions _options;
    // Issue #343: NOT readonly — VacuumFullAsync swaps the stream after the file move.
    // (Readonly was enforced via reflection before, which breaks under .NET trimming/AOT.)
    private FileStream _fileStream;
    private MemoryMappedFile? _memoryMappedFile;
    private readonly BlockRegistry _blockRegistry;
    private readonly FreeSpaceManager _freeSpaceManager;
    private readonly WalManager _walManager;
    private readonly TableDirectoryManager _tableDirectoryManager;
    private readonly ConcurrentDictionary<string, BlockMetadata> _blockCache;
    private readonly Lock _transactionLock = new();
    // ✅ C# 15 / .NET 10: async-friendly gate to serialize I/O and registry updates without blocking threads
    private readonly SemaphoreSlim _ioGate = new(1, 1);
    // ✅ Phase 3 Fix: Flush signal to immediately trigger batch processing
    private readonly SemaphoreSlim _flushSignal = new(0, 1);
    private int _hasPendingWrites;

    // Issue #1287: a logical write advances the write generation; a complete durable flush advances the durable
    // generation to the write generation it captured before it started. A statement boundary can therefore ask
    // whether anything it wrote has not yet reached the disk even if the write-behind worker or a concurrent read
    // already cleared _hasPendingWrites by draining the queue (which only hands bytes to the OS and does not fsync).
    private long _writeGeneration;
    private long _durableGeneration;
    
    // ✅ Phase 3.2: Block metadata cache for fast lookups
    private readonly BlockMetadataCache _metadataCache = new();
    
    // ✅ Phase 3.3: Delta-update optimization - track dirty pages
    private readonly DirtyPageTracker _dirtyTracker = new();
    
    // ✅ C# 15: Write-behind cache for batched disk writes (Task 1.3)
    private Channel<WriteOperation> _writeQueue = Channel.CreateBounded<WriteOperation>(
        new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.Wait });
    private readonly Task _writeWorkerTask;
    private readonly CancellationTokenSource _writeCts = new();
    private readonly Lock _writeBatchLock = new();
    
    // ✅ Configuration for write batching - Phase 3 optimized
    private const int WRITE_BATCH_SIZE = 200;          // Batch 200 writes together (increased from 50)
    private const int WRITE_BATCH_TIMEOUT_MS = 200;    // Or flush after 200ms (increased from 50ms)
    
    private bool _isInTransaction;
    private bool _disposed;
    private bool _isDisposing;
    private int _autoMaintenanceRunning;
    internal static Action<string>? VacuumPhaseObserver { get; set; }

    private readonly Lock _maintenanceStateLock = new();
    private DateTime? _nextMaintenanceUtc;
    private DateTime? _lastMaintenanceUtc;
    private long _lastMaintenanceReclaimedBytes;
    private string? _lastMaintenanceReason;
    private string? _lastMaintenanceError;
    private ScdbFileHeader _header;

    /// <summary>
    /// The undo log of the transaction that is open (issue #930): one entry per page the transaction overwrites,
    /// written before the page itself is. Created by <see cref="BeginTransaction"/>, dropped at commit (after the data
    /// is flushed) and after a completed rollback; an open that finds it replays it (see <see cref="TransactionUndoLog"/>).
    /// </summary>
    private TransactionUndoLog? _undoLog;

    // Issue #675: exclusive, cross-process access to this file, held for as long as the provider is open.
    private readonly DatabaseFileLock _fileLock;

    // #1168/#1171: one read-write provider per file in this process. A second writer would keep its own block
    // cache, free-space map and registry and overwrite this one's blocks (checksum mismatch) or silently return
    // stale counts; the cross-process lock is reference counted in-process and did not catch that.
    private static readonly Lock InProcessWriterGate = new();
    private static readonly Dictionary<string, int> InProcessWriters = new(StringComparer.Ordinal);
    private string? _writerReservationKey;

    // AES-256-GCM encryption for the whole single-file database at rest. With the v2 key
    // model, a random per-file data-encryption-key (DEK) encrypts block data AND the metadata
    // regions including the block registry, the free space map, and the WAL when full encryption
    // is active; the header and key bundle stay plaintext bootstrap only. The DEK is either the
    // caller-supplied raw key or a random key wrapped by a password-derived KEK (envelope encryption).
    private IScdbContentCipher? _encryption;

    // The agile crypto bootstrap of a v3 file (issue #767): null for legacy v2 files.
    private CryptoBootstrap? _cryptoBootstrap;

    // The current data-encryption-key bytes. Kept so password rotation can re-wrap the same DEK
    // and DEK rotation can re-encrypt every region under a fresh DEK. Zeroized on dispose.
    private byte[]? _dek;

    // ✅ Compression: block-level compression mode. Compression is applied before encryption
    // on write, and removed after decryption on read. Per-block Compressed flag tracks state.
    private readonly BlockCompressionMode _compressionMode;

    /// <summary>
    /// Initializes a new instance of the <see cref="SingleFileStorageProvider"/> class.
    /// </summary>
    /// <param name="filePath">Path to .scdb file</param>
    /// <param name="options">Database options</param>
    /// <param name="fileStream">Open file stream</param>
    /// <param name="mmf">Optional memory-mapped file</param>
    /// <param name="header">File header structure</param>
    private SingleFileStorageProvider(string filePath, DatabaseOptions options, FileStream fileStream, 
        MemoryMappedFile? mmf, ScdbFileHeader header, DatabaseFileLock fileLock, CryptoBootstrap? bootstrap)
    {
        _filePath = filePath;
        _options = options;
        _fileStream = fileStream;
        _memoryMappedFile = mmf;
        _header = header;
        _fileLock = fileLock;
        _cryptoBootstrap = bootstrap;
        _blockCache = new ConcurrentDictionary<string, BlockMetadata>();

        // Resolve the data-encryption-key (raw caller key or wrapped DEK) and create the content cipher
        // before any subsystem loads block data (table directory, metadata, registry reads) so encrypted
        // regions decrypt on first access. v3 files dispatch through the bootstrap's suite with AAD.
        _dek = ResolveKeyMaterial(options, header, filePath, bootstrap);
        _encryption = CreateContentCipher(header, _dek, bootstrap);

        // ✅ Compression: store the compression mode for use in write/read paths.
        _compressionMode = options.BlockCompression;

        // Initialize subsystems
        _blockRegistry = new BlockRegistry(this);
        // ✅ Dynamic metadata (issue #345): the FSM is a named block (sys:fsm) whose location is
        // resolved from the block registry instead of a fixed header offset.
        _freeSpaceManager = _blockRegistry.TryGetBlock(ScdbFileHeader.FSM_BLOCK_NAME, out var fsmEntry)
            ? new FreeSpaceManager(this, fsmEntry.Offset, fsmEntry.Length, header.PageSize,
                options.DatabaseConfig?.SingleFileMinExtensionBytes ?? 0)
            : new FreeSpaceManager(this, 0, 0, header.PageSize,
                options.DatabaseConfig?.SingleFileMinExtensionBytes ?? 0);
        ReserveRegisteredPages();
        _walManager = new WalManager(this, header.WalOffset, header.WalLength, options.WalBufferSizePages);
        _tableDirectoryManager = new TableDirectoryManager(this, header.TableDirOffset, header.TableDirLength);
        ValidateFileLayout();

        // ✅ C# 15: Start write-behind worker task (Task 1.3)
        _writeWorkerTask = Task.Run(ProcessWriteQueueAsync, _writeCts.Token);
    }

    /// <summary>
    /// Issue #1198: rejects a file whose header regions or registered blocks reach past the end of the file, so a
    /// truncated database fails loudly on open instead of reopening as an empty schema.
    /// </summary>
    private void ValidateFileLayout()
    {
        // A 2.3.20 whole-file image restored in place is verified block by block in ConfirmRestoredImage, which rolls
        // the database back when the fragment is incomplete (issue #930). Do not reject it here before that verdict.
        if (DatabaseFileLock.LockFileExists(TransactionUndoLog.RestoreBackupPath(_filePath)))
        {
            return;
        }

        long fileLength = _fileStream.Length;
        ValidateRegion("WAL", _header.WalOffset, _header.WalLength, fileLength);
        ValidateRegion("table directory", _header.TableDirOffset, _header.TableDirLength, fileLength);
        ValidateRegion("block registry root", _header.RegistryRootOffset, _header.RegistryRootLength, fileLength);

        foreach (var blockName in _blockRegistry.EnumerateBlockNames())
        {
            if (!_blockRegistry.TryGetBlock(blockName, out var entry) || entry.Length == 0)
            {
                continue;
            }

            if (entry.Offset > (ulong)fileLength || entry.Length > (ulong)fileLength - entry.Offset)
            {
                throw new ScdbCorruptionException(
                    $"The database file is truncated: block '{blockName}' extends past the end of the file ({fileLength} bytes).",
                    CorruptionSeverity.Critical,
                    (long)entry.Offset,
                    blockName);
            }
        }
    }

    private static void ValidateRegion(string regionName, ulong offset, ulong length, long fileLength)
    {
        if (offset > (ulong)fileLength || length > (ulong)fileLength - offset)
        {
            throw new ScdbCorruptionException(
                $"The database file is truncated: the {regionName} region extends past the end of the file ({fileLength} bytes).",
                CorruptionSeverity.Critical,
                (long)offset);
        }
    }

    /// <summary>
    /// Marks every page that the block registry, the registry root and the fixed metadata regions occupy as allocated in
    /// the free-space map. The registry is persisted on its own timer and on every durable write, the map only on a full
    /// flush, so a process that ends without closing the file can leave a registry that points at pages the map on disk
    /// lists as free. Without this, the next allocation reused those pages and overwrote a live block (seen as
    /// "authentication tag did not match" on an encrypted file). Only marks pages, never frees them; the corrected map is
    /// written with the next flush.
    /// </summary>
    private void ReserveRegisteredPages()
    {
        var reserved = _freeSpaceManager.ReserveRange(0, _header.WalOffset);
        reserved += _freeSpaceManager.ReserveRange(_header.WalOffset, _header.WalLength);
        reserved += _freeSpaceManager.ReserveRange(_header.TableDirOffset, _header.TableDirLength);
        reserved += _freeSpaceManager.ReserveRange(_header.RegistryRootOffset, _header.RegistryRootLength);

        foreach (var entry in _blockRegistry.EnumerateEntries())
        {
            reserved += _freeSpaceManager.ReserveRange(entry.Offset, entry.Length);
        }

        if (reserved > 0)
        {
            Trace.TraceWarning(
                $"[SingleFileStorageProvider] {reserved} page(s) in use by registered blocks were marked free " +
                "(the file was not closed cleanly); they are now reserved.");
        }
    }

    /// <summary>
    /// Resolves the data-encryption-key (DEK) for this file.
    /// Raw-key mode: the caller-supplied <c>options.EncryptionKey</c> is used directly.
    /// Password mode: a per-file DEK is unwrapped from <c>header.WrappedDek</c> using a KEK
    /// derived from <c>options.EncryptionPassword</c> + <c>header.KdfSalt</c> (PBKDF2-HMAC-SHA256).
    /// </summary>
    private static byte[]? ResolveDataEncryptionKey(DatabaseOptions options, ScdbFileHeader header)
    {
        if (!options.EnableEncryption)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(options.EncryptionPassword))
        {
            // Envelope-encryption mode: the wrapped DEK must already exist in the header
            // (a fresh file was initialized by InitializeKeyBundle before the provider was built).
            if (header.KeyMaterialPresent != ScdbFileHeader.KEY_MATERIAL_WRAPPED_DEK)
            {
                throw new InvalidOperationException(
                    "This SCDB file was not created with password-based encryption; provide EncryptionKey instead.");
            }

            var salt = ReadHeaderBytes(header, ScdbFileHeader.KDF_SALT_OFFSET, ScdbFileHeader.KDF_SALT_SIZE);
            var iterations = header.KdfIterations > 0
                ? (int)header.KdfIterations
                : options.EncryptionKeyDerivationIterations;
            var kek = AesGcmEncryption.DeriveKeyFromPassword(options.EncryptionPassword, salt, iterations);
            try
            {
                var wrapped = ReadHeaderBytes(header, ScdbFileHeader.WRAPPED_DEK_OFFSET, ScdbFileHeader.WRAPPED_DEK_SIZE);
                return AesGcmEncryption.UnwrapKey(kek, wrapped);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(kek);
            }
        }

        if (options.EncryptionKey is not null)
        {
            // Return a COPY: the provider zeroizes _dek on dispose, and must not clobber the
            // caller's key array (which may be reused to reopen the file).
            return [.. options.EncryptionKey];
        }

        throw new InvalidOperationException(
            "EncryptionKey or EncryptionPassword is required when EnableEncryption is true.");
    }

    /// <summary>
    /// Resolves the content key for v2 or v3 files: v3 unwraps/reads the DEK through the verified
    /// <see cref="CryptoBootstrap"/> under the active <see cref="CryptoPolicy"/>; v2 keeps the legacy header bundle.
    /// </summary>
    private static byte[]? ResolveKeyMaterial(
        DatabaseOptions options, ScdbFileHeader header, string filePath, CryptoBootstrap? bootstrap)
    {
        if (!options.EnableEncryption)
        {
            return null;
        }

        if (!header.IsAgileFormat)
        {
            return ResolveDataEncryptionKey(options, header);
        }

        if (bootstrap is null)
        {
            throw new InvalidDataException("The agile SCDB file has no parsed crypto bootstrap.");
        }

        var policy = options.CryptoPolicy ?? CryptoPolicy.Default;
        policy.ValidateRead(bootstrap.AeadSuite, filePath, migration: policy.AllowRevokedForMigration);
        if (bootstrap.KeyMaterialKind == CryptoBootstrap.KeyMaterialRaw)
        {
            if (options.EncryptionKey is not { Length: Constants.CryptoConstants.AES_KEY_SIZE } rawKey)
            {
                throw new InvalidOperationException(
                    "This agile SCDB file uses a raw encryption key; provide EncryptionKey (32 bytes).");
            }

            return [.. rawKey];
        }

        if (string.IsNullOrWhiteSpace(options.EncryptionPassword))
        {
            throw new InvalidOperationException(
                "This agile SCDB file is password-protected; provide EncryptionPassword to unwrap its data key.");
        }

        var wrap = bootstrap.Wraps.FirstOrDefault(static candidate =>
            candidate.Salt.Length > 0 && candidate.WrappedKey.Length > 0)
            ?? throw new InvalidDataException(
                "The crypto bootstrap has no usable password wrap for password-based encryption.");
        try
        {
            return CryptoEnvelope.UnwrapPasswordWrap(bootstrap, wrap, options.EncryptionPassword);
        }
        catch (CryptographicException ex)
        {
            throw new InvalidOperationException(
                "The password could not unwrap the data-encryption key (wrong password or tampered crypto bootstrap).",
                ex);
        }
    }

    private static IScdbContentCipher? CreateContentCipher(
        ScdbFileHeader header, byte[]? dek, CryptoBootstrap? bootstrap)
    {
        if (dek is null)
        {
            return null;
        }

        return header.IsAgileFormat && bootstrap is not null
            ? new SuiteFrameCipher(bootstrap.AeadSuite, dek, bootstrap.FileId, bootstrap.FormatVersion, bootstrap.KeyId)
            : new LegacyAesGcmContentCipher(dek);
    }

    /// <summary>Creates the header bootstrap and DEK of a new agile v3 file.</summary>
    private static (byte[] Dek, CryptoBootstrap Bootstrap, byte[] Bytes) InitializeAgileBootstrap(
        DatabaseOptions options, string filePath, ref ScdbFileHeader header)
    {
        var policy = options.CryptoPolicy ?? CryptoPolicy.Default;
        policy.ValidateWrite(policy.WriteSuite, filePath);
        var isPassword = !string.IsNullOrWhiteSpace(options.EncryptionPassword);
        byte[] dek;
        if (isPassword)
        {
            dek = RandomNumberGenerator.GetBytes(Constants.CryptoConstants.AES_KEY_SIZE);
        }
        else if (options.EncryptionKey is { Length: Constants.CryptoConstants.AES_KEY_SIZE } rawKey)
        {
            dek = [.. rawKey];
        }
        else
        {
            throw new InvalidOperationException(
                "EncryptionKey or EncryptionPassword is required when EnableEncryption is true.");
        }

        var fileId = RandomNumberGenerator.GetBytes(CryptoBootstrap.FileIdSize);
        var bootstrap = new CryptoBootstrap
        {
            FormatVersion = ScdbFileHeader.FORMAT_VERSION_AGILE,
            FileId = fileId,
            AeadSuite = policy.WriteSuite,
            KdfSuite = policy.WriteKdfSuite,
            KeyId = 1,
            KeyMaterialKind = isPassword ? CryptoBootstrap.KeyMaterialWrapped : CryptoBootstrap.KeyMaterialRaw,
        };
        if (isPassword)
        {
            var wrap = CryptoEnvelope.CreatePasswordWrap(
                bootstrap,
                options.EncryptionPassword!,
                policy.WriteKdfSuite,
                options.EncryptionKeyDerivationIterations,
                dek,
                "password");
            bootstrap = bootstrap with { Wraps = [wrap] };
            header.KeyMaterialPresent = ScdbFileHeader.KEY_MATERIAL_WRAPPED_DEK;
        }
        else
        {
            header.KeyMaterialPresent = ScdbFileHeader.KEY_MATERIAL_RAW;
        }

        var bytes = bootstrap.Serialize();
        Span<byte> field = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(field, ScdbFileHeader.CRYPTO_BOOTSTRAP_OFFSET);
        SetHeaderBytes(ref header, ScdbFileHeader.CRYPTO_BOOTSTRAP_OFFSET_FIELD, field);
        BinaryPrimitives.WriteUInt32LittleEndian(field, (uint)bytes.Length);
        SetHeaderBytes(ref header, ScdbFileHeader.CRYPTO_BOOTSTRAP_LENGTH_FIELD, field);
        Span<byte> checksum = stackalloc byte[CryptoBootstrap.ChecksumSize];
        SHA256.HashData(bytes, checksum);
        SetHeaderBytes(ref header, ScdbFileHeader.CRYPTO_BOOTSTRAP_CHECKSUM_FIELD, checksum);
        return (dek, bootstrap, bytes);
    }

    /// <summary>Reads, checksum-verifies and parses the CryptoBootstrap record of an existing v3 file.</summary>
    private static CryptoBootstrap LoadAgileBootstrap(FileStream fileStream, ScdbFileHeader header)
    {
        var offset = BinaryPrimitives.ReadUInt32LittleEndian(
            ReadHeaderBytes(header, ScdbFileHeader.CRYPTO_BOOTSTRAP_OFFSET_FIELD, 4));
        var length = BinaryPrimitives.ReadUInt32LittleEndian(
            ReadHeaderBytes(header, ScdbFileHeader.CRYPTO_BOOTSTRAP_LENGTH_FIELD, 4));
        if (offset != ScdbFileHeader.CRYPTO_BOOTSTRAP_OFFSET ||
            length < CryptoBootstrap.CoreSize + CryptoBootstrap.ChecksumSize ||
            length > CryptoBootstrap.MaxSerializedSize)
        {
            throw new InvalidDataException(
                $"The CryptoBootstrap reference in the header is invalid (offset={offset}, length={length}).");
        }

        var bytes = new byte[length];
        fileStream.Position = offset;
        fileStream.ReadExactly(bytes);
        var expected = ReadHeaderBytes(header, ScdbFileHeader.CRYPTO_BOOTSTRAP_CHECKSUM_FIELD, CryptoBootstrap.ChecksumSize);
        Span<byte> actual = stackalloc byte[CryptoBootstrap.ChecksumSize];
        SHA256.HashData(bytes, actual);
        if (!CryptographicOperations.FixedTimeEquals(actual, expected))
        {
            throw new InvalidDataException("The CryptoBootstrap record does not match the header checksum.");
        }

        return CryptoBootstrap.Parse(bytes);
    }

    private static byte[] ReadHeaderBytes(ScdbFileHeader header, int offset, int length)
    {
        var bytes = MemoryMarshal.AsBytes(new ReadOnlySpan<ScdbFileHeader>(in header));
        return bytes.Slice(offset, length).ToArray();
    }

    /// <summary>
    /// Overwrites a byte range inside the header struct (used for the plaintext key bundle).
    /// </summary>
    private static void SetHeaderBytes(ref ScdbFileHeader header, int offset, ReadOnlySpan<byte> data)
    {
        var bytes = MemoryMarshal.AsBytes(new Span<ScdbFileHeader>(ref header));
        data.CopyTo(bytes.Slice(offset, data.Length));
    }

    /// <summary>
    /// Generates the envelope key bundle for a brand-new password-encrypted file: a random DEK
    /// and a random salt, a KEK derived from the password, and the wrapped DEK — all baked into
    /// the header struct. Returns the DEK so the caller can build the cipher before any region is
    /// written. The caller owns and is responsible for zeroizing the returned DEK.
    /// </summary>
    private static byte[] InitializeKeyBundle(DatabaseOptions options, ref ScdbFileHeader header)
    {
        var salt = RandomNumberGenerator.GetBytes(ScdbFileHeader.KDF_SALT_SIZE);
        var dek = RandomNumberGenerator.GetBytes(Constants.CryptoConstants.AES_KEY_SIZE);

        var password = options.EncryptionPassword
            ?? throw new InvalidOperationException(
                "EncryptionPassword must be set when password-based encryption is enabled.");
        var kek = AesGcmEncryption.DeriveKeyFromPassword(
            password, salt, options.EncryptionKeyDerivationIterations);
        byte[]? wrapped = null;
        try
        {
            wrapped = AesGcmEncryption.WrapKey(kek, dek);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }

        SetHeaderBytes(ref header, ScdbFileHeader.KDF_SALT_OFFSET, salt);
        SetHeaderBytes(ref header, ScdbFileHeader.WRAPPED_DEK_OFFSET, wrapped);
        header.KdfIterations = (uint)options.EncryptionKeyDerivationIterations;
        header.KdfAlgorithm = ScdbFileHeader.KDF_ALGORITHM_PBKDF2_SHA256;
        header.KeyMaterialPresent = ScdbFileHeader.KEY_MATERIAL_WRAPPED_DEK;

        return dek;
    }

    /// <summary>
    /// Writes the current header (including the key bundle) to the start of the file and fsyncs.
    /// </summary>
    private static void PersistHeader(FileStream fs, ref ScdbFileHeader header)
    {
        fs.Position = 0;
        var buffer = new byte[ScdbFileHeader.HEADER_SIZE];
        header.WriteTo(buffer);
        fs.Write(buffer);
        fs.Flush(flushToDisk: true);
    }

    /// <summary>
    /// Gets whether the metadata regions (block registry / FSM / WAL) are encrypted.
    /// False for unencrypted files and for legacy block-data-only encrypted files (#341).
    /// </summary>
    internal bool IsMetadataEncrypted
        => _encryption is not null && (_header.EncryptionMode == ScdbFileHeader.ENCRYPTION_MODE_FULL ||
            _header.EncryptionMode == ScdbFileHeader.ENCRYPTION_MODE_AGILE);

    /// <summary>
    /// Encrypts a fixed-size region buffer in place (block registry / FSM). No-op when not
    /// metadata-encrypted. The useful plaintext must fit in <c>buffer.Length - OverheadSize</c>.
    /// </summary>
    internal void EncryptRegion(Span<byte> buffer)
    {
        if (IsMetadataEncrypted && _encryption is { } encryption)
        {
            encryption.EncryptPage(buffer, "region"u8);
        }
    }

    /// <summary>
    /// Decrypts a fixed-size region buffer in place. No-op when not metadata-encrypted.
    /// Throws on GCM authentication failure (wrong key / tampered region).
    /// </summary>
    internal void DecryptRegion(Span<byte> buffer)
    {
        if (IsMetadataEncrypted && _encryption is { } encryption)
        {
            encryption.DecryptPage(buffer, "region"u8);
        }
    }

    /// <summary>
    /// Writes <paramref name="data"/> at an explicit file offset under the write-batch lock.
    /// All writers that share the single-file <see cref="_fileStream"/> (background write worker,
    /// block-registry flush, free-space-map flush, WAL, table directory) must go through this
    /// method so the shared <see cref="FileStream.Position"/> can never be raced — previously a
    /// metadata-region flush could set Position and have the worker move it before the write
    /// executed, corrupting data pages with registry/FSM content (issue #345).
    /// </summary>
    internal void WriteAt(long position, ReadOnlySpan<byte> data)
    {
        lock (_writeBatchLock)
        {
            WriteRangeLocked(position, data);
        }
    }

    /// <summary>Offset of the root block-registry chunk (dynamic metadata layout, issue #345).</summary>
    internal ulong RootRegistryOffset => _header.RegistryRootOffset;

    /// <summary>Length of the root block-registry chunk.</summary>
    internal ulong RootRegistryLength => _header.RegistryRootLength;

    /// <summary>
    /// Grows (relocates) the block-registry block so it can hold <paramref name="requiredSize"/>
    /// bytes. Allocates a new, larger block at the end of the file, frees the old block and
    /// updates the header + FSM. Called by the BlockRegistry when it outgrows its current block.
    /// </summary>
    internal async Task GrowRegistryBlockAsync(int requiredSize, CancellationToken cancellationToken)
    {
        var pageSize = _header.PageSize;
        var aligned = (ulong)AlignTo(requiredSize, pageSize);
        if (aligned <= _header.RegistryRootLength)
        {
            return;
        }

        var newOffset = _freeSpaceManager.AllocatePages((int)(aligned / pageSize));
        if (_header.RegistryRootLength > 0)
        {
            _freeSpaceManager.FreePages(_header.RegistryRootOffset, (int)(_header.RegistryRootLength / pageSize));
        }

        _header.RegistryRootOffset = newOffset;
        _header.RegistryRootLength = aligned;
        _blockRegistry.UpdateLocation(newOffset, aligned);

        await _freeSpaceManager.FlushAsync(cancellationToken).ConfigureAwait(false);
        await WriteHeaderAsync().ConfigureAwait(false);
        _fileStream.Flush(flushToDisk: true);
    }

    /// <summary>
    /// Grows (relocates) the Free Space Map block so it can hold <paramref name="requiredSize"/>
    /// bytes. Allocates a new, larger block at the end of the file, updates the sys:fsm registry
    /// entry + in-memory FSM location, frees the old FSM block and persists the FSM bitmap.
    /// Called by the FreeSpaceManager when its serialized bitmap outgrows the current block.
    /// </summary>
    internal async Task GrowFsmBlockAsync(int requiredSize, CancellationToken cancellationToken)
    {
        var pageSize = _header.PageSize;

        // Current FSM location (from the sys:fsm registry entry).
        var currentOffset = _freeSpaceManager.FsmBlockOffset;
        var currentLength = _freeSpaceManager.FsmBlockLength;

        // Grow with headroom (double) so repeated growth is amortized.
        var aligned = (ulong)AlignTo(requiredSize, pageSize);
        var doubled = Math.Max(aligned, currentLength * 2);
        var newLength = (ulong)AlignTo((int)Math.Min(doubled, 1L << 30), pageSize); // cap at 1 GiB
        var newPages = (int)(newLength / pageSize);

        var newOffset = _freeSpaceManager.AllocatePages(newPages);

        // Update the sys:fsm registry entry + in-memory FSM location FIRST (before any nested
        // flush), then free the old FSM block pages.
        var namedEntry = BlockEntry.WithName(ScdbFileHeader.FSM_BLOCK_NAME, new BlockEntry
        {
            BlockType = (uint)Scdb.BlockType.FreeSpaceMap,
            Offset = newOffset,
            Length = newLength,
            Flags = 0
        });
        _blockRegistry.AddOrUpdateBlock(ScdbFileHeader.FSM_BLOCK_NAME, namedEntry);
        _freeSpaceManager.UpdateLocation(newOffset, newLength);

        if (currentLength > 0)
        {
            _freeSpaceManager.FreePages(currentOffset, (int)(currentLength / pageSize));
        }

        // Persist: registry (with the new sys:fsm entry) then the FSM bitmap. If we are already
        // inside a registry flush (registry growth → nested FSM flush), the registry's retry loop
        // persists sys:fsm; flushing here would deadlock on the held flush gate.
        if (!_blockRegistry.InFlush)
        {
            await _blockRegistry.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        await _freeSpaceManager.FlushAsync(cancellationToken).ConfigureAwait(false);
        await WriteHeaderAsync().ConfigureAwait(false);
        _fileStream.Flush(flushToDisk: true);
    }

    private static int AlignTo(int value, int pageSize) => (value + pageSize - 1) / pageSize * pageSize;

    /// <summary>
    /// Encrypts a WAL entry slot in place. No-op when not metadata-encrypted.
    /// </summary>
    internal void EncryptWalEntry(Span<byte> entrySlot)
    {
        if (IsMetadataEncrypted && _encryption is { } encryption)
        {
            encryption.EncryptPage(entrySlot, "wal"u8);
        }
    }

    /// <summary>
    /// Decrypts a WAL entry slot in place. No-op when not metadata-encrypted.
    /// </summary>
    internal void DecryptWalEntry(Span<byte> entrySlot)
    {
        if (IsMetadataEncrypted && _encryption is { } encryption)
        {
            encryption.DecryptPage(entrySlot, "wal"u8);
        }
    }

    /// <summary>
    /// Gets a copy of the current data-encryption-key (for rotation operations).
    /// </summary>
    internal byte[]? GetEncryptionKey() => _dek is null ? null : [.. _dek];

    /// <summary>Gets the cryptographic-agility information of this file (issue #767).</summary>
    internal CryptoInfo GetCryptoInfo()
    {
        var policy = _options.CryptoPolicy ?? CryptoPolicy.Default;
        if (_cryptoBootstrap is not null)
        {
            return CryptoInfo.FromBootstrap(_cryptoBootstrap, policy);
        }

        var isPassword = _header.KeyMaterialPresent == ScdbFileHeader.KEY_MATERIAL_WRAPPED_DEK;
        return CryptoInfo.Legacy(_header.EncryptionKeyId, isPassword, policy);
    }

    /// <summary>
    /// Opens or creates a single-file storage provider.
    /// </summary>
    /// <param name="filePath">Path to .scdb file</param>
    /// <param name="options">Database options</param>
    /// <returns>Initialized provider</returns>
    public static SingleFileStorageProvider Open(string filePath, DatabaseOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(options);

        options.Validate();

        // Ensure .scdb extension
        if (!filePath.EndsWith(".scdb", StringComparison.OrdinalIgnoreCase))
        {
            filePath += ".scdb";
        }

        // Issue #675: two processes writing one file silently lose each other's rows (separate block caches, separate
        // free-space maps, one file), so a database belongs to one process at a time. The lock is taken before the file
        // is touched; a read-only open passes mayCreate: false because it must not create anything.
        //
        // Issue #930 follow-up: the second pass is the one after a 2.3.20 whole-file image turned out to be a fragment.
        // The first attempt put the image in place, found it incomplete block by block, rolled the original database
        // back and returned "nothing opened" — so the caller opens its database without ever seeing the rejected image.
        // #1168/#1171: refuse a competing read-write handle in this process with a clear lock error before any
        // file is touched; the cross-process lock is shared (reference counted) inside one process.
        var writerReservation = ReserveWriterSlot(filePath, options);
        SingleFileStorageProvider provider;
        try
        {
            provider = OpenWithFileLockRetry(filePath, options);
        }
        catch
        {
            if (writerReservation is not null)
            {
                ReleaseInProcessWriter(writerReservation);
            }

            throw;
        }

        provider._writerReservationKey = writerReservation;
        return provider;
    }

    private static string? ReserveWriterSlot(string filePath, DatabaseOptions options)
    {
        if (options.IsReadOnly)
        {
            return null;
        }

        if (!TryReserveInProcessWriter(filePath, out var reservationKey))
        {
            throw new DatabaseInUseException(
                $"The database '{filePath}' is already open read-write in this process. SharpCoreDB allows one " +
                "writer per database at a time; close the existing handle before opening another one.");
        }

        return reservationKey;
    }

    private static SingleFileStorageProvider OpenWithFileLockRetry(string filePath, DatabaseOptions options)
    {
        var retryAllowed = true;
        while (true)
        {
            var fileLock = DatabaseFileLock.Acquire(
                DatabaseFileLock.ForFile(filePath),
                filePath,
                mayCreate: !options.IsReadOnly);

            SingleFileStorageProvider? provider;
            try
            {
                provider = OpenLocked(filePath, options, fileLock);
            }
            catch
            {
                // Nothing was opened, so the lock must not be left behind by this attempt.
                fileLock.Dispose();
                throw;
            }

            if (provider is not null)
            {
                return provider;
            }

            // The image was a fragment: the database has been put back in its place, so this open starts over on it.
            fileLock.Dispose();
            if (!retryAllowed)
            {
                throw new InvalidOperationException(
                    $"The database '{filePath}' could not be opened: the transaction image beside it was rejected twice.");
            }

            retryAllowed = false;
        }
    }

    /// <summary>The canonical key used for the in-process writer registry (case-insensitive on Windows/macOS).</summary>
    private static string InProcessWriterKey(string filePath)
    {
        var full = Path.GetFullPath(filePath);
        return OperatingSystem.IsLinux() ? full : full.ToLowerInvariant();
    }

    /// <summary>Reserves the single read-write slot for <paramref name="filePath"/> in this process.</summary>
    private static bool TryReserveInProcessWriter(string filePath, out string key)
    {
        key = InProcessWriterKey(filePath);
        lock (InProcessWriterGate)
        {
            if (InProcessWriters.ContainsKey(key))
            {
                return false;
            }

            InProcessWriters[key] = 1;
            return true;
        }
    }

    private static void ReleaseInProcessWriter(string key)
    {
        lock (InProcessWriterGate)
        {
            InProcessWriters.Remove(key);
        }
    }

    private static bool HasLiveInProcessWriter(string filePath)
    {
        var key = InProcessWriterKey(filePath);
        lock (InProcessWriterGate)
        {
            return InProcessWriters.ContainsKey(key);
        }
    }

    /// <summary>
    /// #1169: replays an unfinished transaction's undo log before the file is read, except for a read-only reader
    /// opened beside a live in-process writer (that log belongs to the live writer, not to a dead process).
    /// </summary>
    private static void RecoverUndoLogBeforeOpen(string filePath, DatabaseOptions options)
    {
        if (!options.IsReadOnly || !HasLiveInProcessWriter(filePath))
        {
            TransactionUndoLog.Recover(filePath, options.IsReadOnly);
        }
    }

    /// <summary>
    /// Restores the pre-VACUUM image when a Full VACUUM died after moving the original to <c>.backup</c> but before
    /// promoting the compacted temp file. Stale compacted temp files are removed; a backup beside an existing original
    /// is left intact because legacy v1→v2 migration intentionally keeps it.
    /// </summary>
    private static void RecoverInterruptedVacuum(string filePath, DatabaseOptions options)
    {
        if (options.IsReadOnly)
        {
            return;
        }

        var backupPath = filePath + ".backup";
        var tempPath = filePath + ".vacuum.tmp.scdb";
        if (!File.Exists(filePath) && File.Exists(backupPath))
        {
            File.Move(backupPath, filePath);
        }

        if (File.Exists(tempPath))
        {
            try
            {
                File.Delete(tempPath);
            }
            catch (IOException)
            {
                // Best effort: a leftover temp file is never read by Open.
            }
        }
    }

    /// <summary>
    /// Opens the provider for a caller that already holds the database lock; the returned provider owns it. Returns
    /// <see langword="null"/> when a 2.3.20 image beside the database turned out to be a fragment and was rolled back
    /// (issue #930 follow-up): the caller then retries on the database that is back in place.
    /// </summary>
    private static SingleFileStorageProvider? OpenLocked(
        string filePath, DatabaseOptions options, DatabaseFileLock fileLock)
    {
        RecoverInterruptedVacuum(filePath, options);
        RecoverUndoLogBeforeOpen(filePath, options);

        // Create or open the file. `CreateImmediately` means "a fresh file when there is none", which used to be decided
        // by asking File.Exists first: that both races another process (the file can appear between the check and the
        // create) and answers a caller who supplies the path whether an arbitrary file exists. The create is attempted
        // instead, and an existing file falls through to open.
        var fileOptions = FileOptions.RandomAccess;
        if (options.UseUnbufferedIO)
        {
            // Note: O_DIRECT equivalent on Windows requires special handling
            // For now, use RandomAccess which hints to OS
        }

        FileStream fileStream;
        if (options.IsReadOnly)
        {
            // A read-only open must not create and must not write, so the file has to exist: FileMode.Open reports a
            // missing one as FileNotFoundException. A File.Exists probe first would be a filesystem oracle (S6549) and
            // would race a writer that creates or removes the file between the probe and the open.
            fileStream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                options.FileShareMode,
                bufferSize: 0, // Unbuffered
                FileOptions.RandomAccess);
        }
        else if (options.CreateImmediately)
        {
            try
            {
                fileStream = new FileStream(
                    filePath,
                    FileMode.CreateNew,
                    FileAccess.ReadWrite,
                    options.FileShareMode,
                    bufferSize: 0, // Unbuffered
                    fileOptions);
            }
            catch (IOException)
            {
                // The file is already there (or its directory is not, in which case this second attempt reports it).
                fileStream = new FileStream(
                    filePath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    options.FileShareMode,
                    bufferSize: 0, // Unbuffered
                    fileOptions);
            }
        }
        else
        {
            fileStream = new FileStream(
                filePath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                options.FileShareMode,
                bufferSize: 0, // Unbuffered
                fileOptions);
        }

        ScdbFileHeader header;
        byte[]? dekForNewFile;
        CryptoBootstrap? bootstrap;
        (header, dekForNewFile, bootstrap, fileStream) = InitializeFileState(filePath, options, fileStream);

        // Create memory-mapped file if enabled
        MemoryMappedFile? mmf = null;
        if (options.EnableMemoryMapping && fileStream.Length > 0)
        {
            try
            {
                mmf = MemoryMappedFile.CreateFromFile(
                    fileStream,
                    mapName: null,
                    capacity: 0,
                    MemoryMappedFileAccess.Read,
                    HandleInheritability.None,
                    leaveOpen: true);
            }
            catch
            {
                // Fall back to non-memory-mapped if OS doesn't support it
            }
        }

        SingleFileStorageProvider provider;
        try
        {
            provider = new SingleFileStorageProvider(filePath, options, fileStream, mmf, header, fileLock, bootstrap);
        }
        catch
        {
            try
            {
                mmf?.Dispose();
            }
            catch
            {
                // best effort: release the mapping before the stream
            }

            fileStream.Dispose();
            throw;
        }

        // Issue #930 follow-up: a 2.3.20 whole-file image that was moved into place is checked here, block by block,
        // and only then is the copy of the database it replaced thrown away. A fragment (the kill caught the copy half
        // way — its header is valid, its blocks are not) puts the original database back and asks for a retry instead
        // of handing the caller a database that is a piece of one.
        if (!provider.ConfirmRestoredImage(filePath))
        {
            provider.Dispose();   // releases the fragment's handles and the lock, so the files can be renamed
            TransactionUndoLog.RollBackLegacyRestore(filePath);
            return null;          // the original database is back in place: the caller opens it again
        }

        return provider;
    }

    /// <summary>
    /// Confirms a legacy-image restore (issue #930 follow-up): true when the file that is open now holds every block its
    /// registry names, with the checksum that block was written with — the copy of the replaced database is then spent
    /// and removed. Also true when there was nothing to confirm (no image restore happened, or the image was the only
    /// copy). False when the restored file is a fragment.
    /// </summary>
    /// <param name="filePath">The database file that was just opened.</param>
    /// <returns><see langword="false"/> when the restored image is not a complete database.</returns>
    private bool ConfirmRestoredImage(string filePath)
    {
        var backup = TransactionUndoLog.RestoreBackupPath(filePath);
        if (!DatabaseFileLock.LockFileExists(backup))
        {
            return true;   // no legacy image was restored for this open (or there was no database to replace)
        }

        if (!HasEveryBlockItsBytes())
        {
            return false;
        }

        try
        {
            File.Delete(TransactionUndoLog.RestoreBackupPath(filePath));
        }
        catch (IOException)
        {
            // Leaving the copy costs disk space, not data: the restored image verified block for block.
        }

        return true;
    }

    /// <summary>
    /// True when every block the registry names lies inside the file and — for the blocks that carry one — matches the
    /// SHA-256 it was written with. A killed copy is a prefix of the real database, so its header parses and its
    /// registry loads; the blocks are what is missing, and this is what finds them (issue #930 follow-up).
    /// </summary>
    /// <returns><see langword="true"/> when every block is present and intact.</returns>
    private bool HasEveryBlockItsBytes()
    {
        long fileLength = _fileStream.Length;
        int blocks = 0;
        foreach (var blockName in _blockRegistry.EnumerateBlockNames())
        {
            if (!_blockRegistry.TryGetBlock(blockName, out var entry) || entry.Length == 0)
            {
                continue;
            }

            blocks++;

            if (entry.Offset > (ulong)fileLength || entry.Length > (ulong)fileLength - entry.Offset)
            {
                return false;   // the block reaches past the end of the file: this is a fragment
            }

            byte[]? stored;
            try
            {
                stored = ReadStoredBlockBytes(blockName);
            }
            catch (Exception ex) when (ex is IOException or EndOfStreamException or OverflowException)
            {
                return false;
            }

            if (stored is null)
            {
                return false;
            }

            if (HasStoredChecksum(entry) && !ValidateChecksum(entry, stored))
            {
                return false;   // the bytes are there but they are not the block: interrupted or damaged
            }
        }

        // A database always names at least its free-space map. No block at all means the registry itself was cut off —
        // the fragment's metadata, not a database.
        return blocks > 0;
    }

    /// <summary>True when the registry entry carries a checksum (the metadata blocks are written without one).</summary>
    /// <param name="entry">The registry entry.</param>
    /// <returns><see langword="true"/> when a checksum is stored.</returns>
    /// <remarks>
    /// Reads the entry's fixed 32-byte buffer in place: the managed alternative allocates a 64-byte array for every block
    /// of every restore. The <c>unsafe</c> block is deliberate — SonarCloud's S6640 is resolved as WONTFIX for this
    /// file's neighbours (<see cref="GetChecksum(BlockEntry)"/>, <see cref="SetChecksum"/>,
    /// <see cref="ValidateChecksum"/>) for the same reason.
    /// </remarks>
    private static unsafe bool HasStoredChecksum(BlockEntry entry) =>
        new ReadOnlySpan<byte>(entry.Checksum, 32).IndexOfAnyExcept((byte)0) >= 0;

    /// <summary>
    /// Bootstraps a new single-file database (header bootstrap + initial metadata regions) or loads
    /// an existing file's header, migrating legacy format-v1 files to the dynamic-metadata layout (v2).
    /// Returns the resolved header, the DEK for a freshly created encrypted file, and the (possibly
    /// re-opened) file stream.
    /// </summary>
    private static (ScdbFileHeader Header, byte[]? DekForNewFile, CryptoBootstrap? Bootstrap, byte[]? BootstrapBytes) PrepareNewFileState(
        string filePath, DatabaseOptions options)
    {
        // Prepare the header bootstrap (ULID marker, encryption mode, nonce and — for password mode — the
        // wrapped-DEK key bundle) BEFORE InitializeNewFile writes the initial metadata regions, so those
        // regions are encrypted from the very first byte (no plaintext BREG/FSM window).
        var header = ScdbFileHeader.CreateDefault((ushort)options.PageSize);
        header.FeatureFlags |= ScdbFileHeader.FEATURE_ULID_SPEC;
        if (!options.EnableEncryption)
        {
            return (header, null, null, null);
        }

        if (options.CryptoPolicy.UseFormatV3)
        {
            header.FormatVersion = ScdbFileHeader.FORMAT_VERSION_AGILE;
            header.EncryptionMode = ScdbFileHeader.ENCRYPTION_MODE_AGILE;
            header.EncryptionKeyId = 1;
            header.FeatureFlags |= ScdbFileHeader.FEATURE_CRYPTO_BOOTSTRAP;
            var (dek, bootstrap, bytes) = InitializeAgileBootstrap(options, filePath, ref header);
            return (header, dek, bootstrap, bytes);
        }

        header.EncryptionMode = ScdbFileHeader.ENCRYPTION_MODE_FULL;
        header.EncryptionKeyId = 1;
        var nonce = new byte[12];
        RandomNumberGenerator.Fill(nonce);
        unsafe
        {
            var nonceSpan = new Span<byte>(header.Nonce, 12);
            nonce.CopyTo(nonceSpan);
        }

        var legacyDek = !string.IsNullOrWhiteSpace(options.EncryptionPassword)
            ? InitializeKeyBundle(options, ref header)
            : options.EncryptionKey;
        return (header, legacyDek, null, null);
    }

    private static (ScdbFileHeader Header, byte[]? DekForNewFile, CryptoBootstrap? Bootstrap, FileStream FileStream) InitializeFileState(
        string filePath, DatabaseOptions options, FileStream fileStream)
    {
        if (fileStream.Length == 0)
        {
            var (newHeader, dekForNewFile, newBootstrap, bootstrapBytes) = PrepareNewFileState(filePath, options);
            InitializeNewFile(fileStream, options, ref newHeader, dekForNewFile, newBootstrap, bootstrapBytes);
            return (newHeader, dekForNewFile, newBootstrap, fileStream);
        }

        CryptoBootstrap? bootstrap = null;
        ScdbFileHeader header = LoadHeader(fileStream);

        // A plaintext file cannot honour a password: nothing in it is encrypted, so any password opens it. That is the
        // other half of GHSA-86xv-48fp-47r6, and it used to be silent. Say so instead of pretending, and name the way
        // out; a host that must keep serving such a file can set AllowPlaintextFileWithPassword.
        if (header.EncryptionMode != ScdbFileHeader.ENCRYPTION_MODE_FULL &&
            header.EncryptionMode != ScdbFileHeader.ENCRYPTION_MODE_AGILE &&
            (!string.IsNullOrWhiteSpace(options.EncryptionPassword) || options.EncryptionKey is not null) &&
            !options.AllowPlaintextFileWithPassword)
        {
            fileStream.Dispose();
            throw new InvalidOperationException(
                $"The single-file database '{Path.GetFileName(filePath)}' is not encrypted, but a password or key was supplied. " +
                "A plaintext file cannot honour a password - any password opens it (GHSA-86xv-48fp-47r6). " +
                "Open the file once without a password and run DatabaseFactory.ChangePassword, or rewrite it with " +
                "StorageFormatSwitcher and EnableEncryption = true, to encrypt it. Set " +
                "DatabaseOptions.AllowPlaintextFileWithPassword to keep the old behaviour while you migrate.");
        }

        // An encrypted file cannot be opened with encryption switched off, and for most callers the master password is
        // the only key material they pass. A header that says "encrypted" plus a supplied password/key therefore means
        // "open it encrypted" — detection, not a default change: a NEW file still follows options.EnableEncryption
        // exactly, so nothing starts being encrypted behind a caller's back.
        if (!options.EnableEncryption &&
            (header.EncryptionMode == ScdbFileHeader.ENCRYPTION_MODE_FULL ||
                header.EncryptionMode == ScdbFileHeader.ENCRYPTION_MODE_AGILE) &&
            (!string.IsNullOrWhiteSpace(options.EncryptionPassword) || options.EncryptionKey is not null))
        {
            options.EnableEncryption = true;
        }

        ValidateHeader(header, options);

        if (header.IsAgileFormat)
        {
            if (!header.SupportsCryptoBootstrap)
            {
                throw new InvalidDataException(
                    "This SCDB file uses the agile format (v3) but carries no CryptoBootstrap feature flag.");
            }

            bootstrap = LoadAgileBootstrap(fileStream, header);
        }

        // ✅ Issue #345 Phase 2: migrate legacy format-v1 files (fixed-offset metadata) to the
        // dynamic-metadata layout (v2) on open. The file is rebuilt via a temp file and
        // swapped in with the original preserved as <path>.backup.
        if (header.FormatVersion == 1)
        {
            if (options.IsReadOnly)
            {
                throw new InvalidOperationException(
                    "This single-file database still uses the legacy format-v1 layout, which is migrated by rewriting the " +
                    "file. Open it read-write once to migrate it, then it can be opened read-only.");
            }

            fileStream.Dispose();
            var dek = ResolveDataEncryptionKey(options, header);
            MigrateV1ToV2(filePath, options, ref header, dek);
            fileStream = new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite,
                options.FileShareMode, bufferSize: 0, FileOptions.RandomAccess);
        }

        return (header, null, bootstrap, fileStream);
    }

    /// <summary>
    /// Gets whether delta-updates are supported and enabled (Phase 3.3).
    /// </summary>
    internal bool SupportsDeltaUpdates => _header.SupportsDeltaUpdates && _options.EnableDeltaUpdates && _encryption is null;

    /// <summary>
    /// Gets whether the file stores ULIDs in the ULID-spec-compliant encoding (1.9.5+).
    /// Files created before 1.9.5 lack the marker and may contain legacy-encoded ULIDs.
    /// </summary>
    internal bool SupportsSpecUlids => _header.SupportsSpecUlids;

    /// <summary>
    /// Marks the file as storing ULID-spec-compliant ULIDs and persists the header.
    /// Used by <c>Database.MigrateLegacyUlids()</c> after all ULID values were rewritten.
    /// </summary>
    internal void MarkSpecUlids()
    {
        if (SupportsSpecUlids)
        {
            return;
        }

        _header.FeatureFlags |= ScdbFileHeader.FEATURE_ULID_SPEC;
        WriteHeaderAsync().GetAwaiter().GetResult();
    }

    /// <inheritdoc/>
    public StorageMode Mode => StorageMode.SingleFile;

    /// <inheritdoc/>
    public string RootPath => _filePath;

    /// <inheritdoc/>
    public bool IsEncrypted => _options.EnableEncryption;

    /// <inheritdoc/>
    public int PageSize => _header.PageSize;

    /// <summary>
    /// Gets the database options used to create this provider.
    /// </summary>
    public DatabaseOptions Options => _options;

    internal bool HasPendingChanges => Volatile.Read(ref _hasPendingWrites) != 0
        || NeedsDurableFlush
        || _blockRegistry.InFlush
        || _blockRegistry.HasDirtyEntries
        || _freeSpaceManager.IsDirty
        || _tableDirectoryManager.IsDirty
        || _walManager.HasPendingEntries;

    /// <summary>
    /// True when a logical write (block write/delete, in-place block update or raw write stream close) has happened
    /// since the last complete durable flush (issue #1287). A queue drain with <c>flushToDisk: false</c> hands bytes
    /// to the OS and can clear <see cref="_hasPendingWrites"/>, but it is not a durability boundary; this flag keeps
    /// the flush point from early-returning while those bytes are still only in the OS cache.
    /// </summary>
    internal bool NeedsDurableFlush =>
        Interlocked.Read(ref _writeGeneration) > Interlocked.Read(ref _durableGeneration);

    /// <summary>Marks a logical write as pending for the durability boundary and advances its generation.</summary>
    private void MarkLogicalWrite()
    {
        Volatile.Write(ref _hasPendingWrites, 1);
        Interlocked.Increment(ref _writeGeneration);
    }

    /// <summary>Records that every logical write up to <paramref name="generation"/> reached the disk in a durable flush.</summary>
    /// <param name="generation">The write generation captured before the flush started.</param>
    private void AdvanceDurableGeneration(long generation)
    {
        while (true)
        {
            var current = Interlocked.Read(ref _durableGeneration);
            if (generation <= current)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _durableGeneration, generation, current) == current)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Issue #921 test seam: awaited at the tail of a flush, after the write queue has been drained and before the
    /// pending flag is decided — the window in which a racing write is queued. Lets a test place a write into that
    /// window in a fixed order instead of hoping for the race.
    /// </summary>
    internal Func<Task>? FlushTailForTesting { get; set; }

    /// <summary>
    /// Issue #993 test seam: invoked by the write-behind worker while it holds <see cref="_writeBatchLock"/>, after it
    /// has dequeued a batch and before the batch is written and committed to the registry — the window in which the
    /// queue is empty while a dequeued batch is not committed yet. Blocks the worker until the test releases it.
    /// </summary>
    internal Action? WriteBatchDequeuedForTesting { get; set; }

    /// <summary>
    /// Whether a flush that returns has nothing left to persist (issue #993). Taken under
    /// <see cref="_writeBatchLock"/> — the lock the write-behind worker holds while it dequeues a batch AND commits its
    /// entries to the registry — so the answer cannot be "nothing" while the worker sits on dequeued writes that are
    /// not committed yet. Read without the lock, that window made a flush clear the pending flag and return with the
    /// tail write off the registry snapshot on disk (the coverage-run failure: the local registry named the block, the
    /// file did not).
    /// </summary>
    /// <returns><see langword="true"/> when the queue is empty and the registry holds nothing dirty.</returns>
    private bool NothingPendingLocked()
    {
        lock (_writeBatchLock)
        {
            return _writeQueue.Reader.Count == 0 && !_blockRegistry.HasDirtyEntries;
        }
    }

    /// <summary>
    /// Gets the table directory manager for schema operations.
    /// </summary>
    internal TableDirectoryManager TableDirectoryManager => _tableDirectoryManager;

/// <summary>
/// Internal accessor for the block registry (issue #343: AOT-safe batch flushing without
/// reflection + dynamic dispatch, which fail under Native AOT / trimming).
/// </summary>
internal BlockRegistry BlockRegistry => _blockRegistry;

    /// <summary>
    /// Gets the free-space manager (internal test seam for FSM relocation/allocation tests, issue #1146).
    /// </summary>
    internal FreeSpaceManager FsmManager => _freeSpaceManager;

    /// <summary>
    /// Gets the WAL manager for transaction operations.
    /// ✅ Phase 3: Exposed for crash recovery testing.
    /// </summary>
    internal WalManager WalManager => _walManager;

    /// <inheritdoc/>
    public bool BlockExists(string blockName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _blockRegistry.TryGetBlock(blockName, out _);
    }

    /// <inheritdoc/>
    public Stream? GetReadStream(string blockName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!_blockRegistry.TryGetBlock(blockName, out var entry))
        {
            return null;
        }

        bool isCompressed = (entry.Flags & (uint)BlockFlags.Compressed) != 0;

        // ✅ Issue #341 & Compression: encrypted or compressed blocks cannot be served as a zero-copy sub-stream of
        // the file; materialize, decrypt, and decompress the block instead.
        if (_encryption is not null || isCompressed)
        {
            var data = ReadBlockAsync(blockName, CancellationToken.None).GetAwaiter().GetResult();
            return data is null ? null : new MemoryStream(data);
        }

        // Create a sub-stream view of the block. Issue #905: the stream moves the shared FileStream's position on
        // every read, so it takes the same lock as every other file-stream user.
        return new BlockStream(_fileStream, entry.Offset, entry.Length, FileAccess.Read, onClosed: null, _writeBatchLock);
    }

    /// <inheritdoc/>
    public unsafe ReadOnlySpan<byte> GetReadSpan(string blockName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!_blockRegistry.TryGetBlock(blockName, out var entry))
        {
            return ReadOnlySpan<byte>.Empty;
        }

        bool isCompressed = (entry.Flags & (uint)BlockFlags.Compressed) != 0;

        // ✅ Issue #341 & Compression: encrypted or compressed blocks are materialized + decrypted/decompressed (no zero-copy span).
        if (_encryption is not null || isCompressed)
        {
            var data = ReadBlockAsync(blockName, CancellationToken.None).GetAwaiter().GetResult();
            return data is null ? ReadOnlySpan<byte>.Empty : data.AsSpan();
        }

        // Guard against invalid lengths
        if (entry.Length == 0)
        {
            return ReadOnlySpan<byte>.Empty;
        }

        // If length cannot fit in int (required by span overload), fallback to stream
        if (entry.Length > int.MaxValue)
        {
            // Fallback: regular read (allocates)
            var buffer = new byte[checked((int)Math.Min(entry.Length, (ulong)int.MaxValue))];
            lock (_writeBatchLock)
            {
                _fileStream.Position = (long)entry.Offset;
                _fileStream.ReadExactly(buffer);
            }
            return buffer;
        }

        // Use memory-mapped file for zero-copy access
        if (_memoryMappedFile != null)
        {
            try
            {
                var viewOffset = checked((long)entry.Offset);
                var viewLength = checked((long)entry.Length);

                using var accessor = _memoryMappedFile.CreateViewAccessor(
                    viewOffset,
                    viewLength,
                    MemoryMappedFileAccess.Read);

                byte* ptr = null;
                accessor.SafeMemoryMappedViewHandle.AcquirePointer(ref ptr);

                if (ptr != null)
                {
                    return new ReadOnlySpan<byte>(ptr, (int)entry.Length);
                }
            }
            catch
            {
                // Fall through to regular read
            }
        }

        // Fallback: regular read (allocates)
        var buffer2 = new byte[(int)entry.Length];
        lock (_writeBatchLock)
        {
            _fileStream.Position = (long)entry.Offset;
            _fileStream.ReadExactly(buffer2);
        }
        return buffer2;
    }

    /// <inheritdoc/>
    public Stream GetWriteStream(string blockName, bool append = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // ✅ Issue #341: a raw write stream would bypass encryption.
        if (_encryption is not null)
        {
            throw new NotSupportedException(
                "Raw write streams (GetWriteStream) are not supported on encrypted databases; use WriteBlockAsync.");
        }

        ulong offset;
        ulong length;

        // A queued write of this block would land on top of the stream's bytes; write it first.
        lock (_writeBatchLock)
        {
            DrainWriteQueueLocked();
        }

        if (_blockRegistry.TryGetBlock(blockName, out var existingEntry))
        {
            if (append)
            {
                offset = existingEntry.Offset + existingEntry.Length;
                length = 0; // Will grow
            }
            else
            {
                // Overwrite: reuse existing space
                offset = existingEntry.Offset;
                length = existingEntry.Length;
            }
        }
        else
        {
            // Allocate new block
            var pages = 1; // Start with 1 page, will grow if needed
            offset = _freeSpaceManager.AllocatePages(pages);
            length = (ulong)_header.PageSize;

            // Register new block
            var newEntry = new BlockEntry
            {
                BlockType = (uint)Scdb.BlockType.TableData,
                Offset = offset,
                Length = length,
                Flags = (uint)BlockFlags.Dirty
            };
            // Register as pending (issue #906): the raw stream writes its bytes next, and the close callback
            // commits the entry (RecordStoredChecksum → AddOrUpdateBlock) before any snapshot may persist it.
            _blockRegistry.AddPendingBlock(blockName, newEntry);
        }

        // The stream writes raw bytes, so the block's checksum is recorded when the stream is closed.
        // Issue #905: the stream takes the same write lock as every other file-stream user.
        // Issue #930: its writes go through WriteRangeLocked like every other write, so a transaction's undo log covers
        // them too — a raw stream was the one path that could reach the file behind the log's back.
        return new BlockStream(
            _fileStream,
            offset,
            length,
            FileAccess.Write,
            () => RecordStoredChecksum(blockName),
            _writeBatchLock,
            WriteRangeLocked);
    }

    /// <summary>
    /// Compresses (when beneficial) and encrypts block data before it is checksummed and queued.
    /// Returns the prepared bytes and whether compression was applied.
    /// </summary>
    private (ReadOnlyMemory<byte> Data, bool IsCompressed, bool IsOwned) PrepareBlockData(ReadOnlyMemory<byte> data)
    {
        bool isCompressed = false;
        bool isOwned = false;
        if (_compressionMode != BlockCompressionMode.None && data.Length >= _options.CompressionThreshold)
        {
            var compressedData = BlockCompressor.Compress(
                data.Span,
                _compressionMode,
                _options.BlockCompressionLevel);
            if (compressedData.Length < data.Length)
            {
                data = compressedData;
                isCompressed = true;
                isOwned = true;
            }
        }

        if (_encryption is not null)
        {
            data = _encryption.Encrypt(data.ToArray(), "block"u8);
            isOwned = true;
        }

        return (data, isCompressed, isOwned);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// ✅ Phase 1 Task 1.2: Pre-computes checksum from input data (no read-back).
    /// ✅ Phase 1 Task 1.3: Queues write operations for batching (40-50% improvement).
    /// Combined: Improves performance by ~60% by eliminating read-back + batching writes.
    /// </remarks>
    public Task WriteBlockAsync(string blockName, ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default) =>
        WriteBlockCoreAsync(blockName, data, takeOwnership: false, cancellationToken);

    /// <summary>
    /// Writes a block whose <paramref name="data"/> array is freshly built and handed over to the provider — the
    /// caller never touches it again. Used by <see cref="SingleFileTable"/>'s JSON/fixed-width flush, whose arrays
    /// come straight from <c>JsonSerializer.SerializeToUtf8Bytes</c>/the record buffer; this skips the defensive
    /// <c>data.ToArray()</c> copy of the full block on the calling thread (2026-12-17, single-file INSERT probe).
    /// </summary>
    internal Task WriteBlockOwnedAsync(string blockName, byte[] data, CancellationToken cancellationToken = default) =>
        WriteBlockCoreAsync(blockName, data, takeOwnership: true, cancellationToken);

    private async Task WriteBlockCoreAsync(
        string blockName,
        ReadOnlyMemory<byte> data,
        bool takeOwnership,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed || _isDisposing, this);

        // Second lock on the read-only mode, at the storage entry point: the engine refuses a write at the statement and
        // table level, and this makes the provider itself refuse one as well instead of writing into a read-only handle.
        if (_options.IsReadOnly)
        {
            throw new InvalidOperationException(
                "This database was opened read-only; a write is refused. Open it read-write to modify it.");
        }

        // ✅ Compression: compress before encrypt (ciphertext is incompressible); only compress
        // above the threshold when compression actually reduces size. Encrypt block data at rest
        // before computing the checksum and queuing the write (Issue #341): the on-disk block is
        // ciphertext (nonce, ciphertext, tag) and the checksum + registry length describe that
        // ciphertext, not the plaintext.
        (data, var isCompressed, var isOwned) = PrepareBlockData(data);

        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Calculate required pages
            var requiredPages = (data.Length + _header.PageSize - 1) / _header.PageSize;

            // ✅ Compression fix (#344/#352): the Compressed flag must reflect the state of THIS write.
            // The old flag may be stale (e.g., first write was below threshold, subsequent writes
            // are above threshold). We preserve all other flags but clear and re-set Compressed,
            // so an existing block that got compressed cannot lose its Compressed bit and reopen
            // read raw Brotli/GZip bytes as JSON (JsonException "invalid start of a value").
            ulong offset;
            BlockEntry entry;

            if (_blockRegistry.TryGetBlock(blockName, out var existingEntry))
            {
                var existingPages = (existingEntry.Length + (ulong)_header.PageSize - 1) / (ulong)_header.PageSize;

                var updatedFlags = (existingEntry.Flags & ~(uint)BlockFlags.Compressed) | (uint)BlockFlags.Dirty;
                if (isCompressed)
                {
                    updatedFlags |= (uint)BlockFlags.Compressed;
                }

                if (requiredPages <= (int)existingPages)
                {
                    // Fits in existing space
                    offset = existingEntry.Offset;
                    entry = existingEntry with { Length = (ulong)data.Length, Flags = updatedFlags };
                }
                else
                {
                    // Need more space: free old, allocate new. A zero-length payload — the single-file overflow block
                    // of a table whose values all fit inline (plan §8c / decision 8) — needs no pages at all:
                    // allocating zero throws, and the old pages are freed rather than kept, because the block no
                    // longer stores anything.
                    _freeSpaceManager.FreePages(existingEntry.Offset, (int)existingPages);
                    offset = requiredPages > 0 ? _freeSpaceManager.AllocatePages(requiredPages) : 0UL;
                    entry = existingEntry with { Offset = offset, Length = (ulong)data.Length, Flags = updatedFlags };
                }
            }
            else
            {
                // New block. A zero-length payload allocates no pages (see the branch above) and keeps offset 0, which
                // no reader ever dereferences: every read path honours the entry's Length.
                offset = requiredPages > 0 ? _freeSpaceManager.AllocatePages(requiredPages) : 0UL;

                // Defensive guard (issue #1146): with the dynamic-metadata layout (issue #345) all metadata
                // (header, WAL, table directory, registry chunk, FSM block) is tracked by the FSM as allocated.
                // Pages of a *previous* FSM block below FsmBlockEnd are legitimate free space once a relocation
                // frees them, so only reject an allocated extent that actually overlaps the current FSM block:
                // extent [offset, offset + requiredPages * PageSize) vs FSM [FsmBlockEnd - FsmBlockLength, FsmBlockEnd).
                if (requiredPages > 0)
                {
                    var fsmEnd = _freeSpaceManager.FsmBlockEnd;
                    var fsmStart = fsmEnd - _freeSpaceManager.FsmBlockLength;
                    var extentEnd = checked(offset + ((ulong)requiredPages * (ulong)_header.PageSize));
                    if (offset < fsmEnd && extentEnd > fsmStart)
                    {
                        // Undo the allocation so the rejected write leaks neither pages nor a block entry.
                        _freeSpaceManager.FreePages(offset, requiredPages);
                        throw new InvalidDataException(
                            $"Allocated extent [{offset}, {extentEnd}) for new block '{blockName}' overlaps the FSM block [{fsmStart}, {fsmEnd}).");
                    }
                }

                // ✅ Compression: set the Compressed flag if this block was compressed (the algorithm lives in
                // the file header's CompressionMode, which ValidateHeader enforces on open).
                var flags = (uint)BlockFlags.Dirty;
                if (isCompressed)
                {
                    flags |= (uint)BlockFlags.Compressed;
                }

                entry = new BlockEntry
                {
                    BlockType = (uint)Scdb.BlockType.TableData,
                    Offset = offset,
                    Length = (ulong)data.Length,
                    Flags = flags
                };
            }

            // ✅ OPTIMIZED: Compute checksum BEFORE write (from input data in memory)
            // Phase 1 Task 1.2: No read-back needed, validates on READ instead
            ChecksumBuffer checksumBuffer = default;
            Span<byte> checksumSpan = checksumBuffer;
            
            if (!SHA256.TryHashData(data.Span, checksumSpan, out var bytesWritten) || bytesWritten != 32)
            {
                throw new InvalidOperationException("Failed to compute SHA256 checksum");
            }

            // ✅ Convert to array immediately (before async operations)
            var checksumArray = checksumSpan.ToArray();

            // Write to WAL first (crash safety)
            if (_isInTransaction)
            {
                await _walManager.LogWriteAsync(blockName, offset, data, cancellationToken).ConfigureAwait(false);
            }

            // ✅ Phase 1 Task 1.3: Queue write instead of direct I/O
            // Copy data to array (required for safe batching), unless the array is already ours: a fresh
            // compression/encryption buffer, or the caller handed ownership of its exact-length array over.
            byte[] payloadData;
            if ((takeOwnership || isOwned)
                && MemoryMarshal.TryGetArray(data, out var segment)
                && segment.Offset == 0
                && segment.Count == segment.Array!.Length)
            {
                payloadData = segment.Array;
            }
            else
            {
                payloadData = data.ToArray();
            }

            var writeOp = new WriteOperation
            {
                BlockName = blockName,
                Data = payloadData,
                Checksum = checksumArray,
                Offset = offset,
                Entry = SetChecksum(entry, checksumArray)
            };

            // Queue the operation (non-blocking - returns immediately). Issue #1286: a concurrent DisposeAsync completes
            // the channel while a writer is between its disposed check and this enqueue; surface the documented
            // ObjectDisposedException contract instead of leaking the internal ChannelClosedException to the writer.
            try
            {
                await _writeQueue.Writer.WriteAsync(writeOp, cancellationToken).ConfigureAwait(false);
            }
            catch (ChannelClosedException)
            {
                throw new ObjectDisposedException(nameof(SingleFileStorageProvider), "The single-file database is closing or has been disposed.");
            }

            // ✅ Update cache immediately (allows reads to see written data)
            _blockCache[blockName] = new BlockMetadata
            {
                Name = blockName,
                BlockType = entry.BlockType,
                Size = (long)entry.Length,
                Offset = (long)entry.Offset,
                Checksum = checksumArray,
                IsEncrypted = _options.EnableEncryption,
                IsDirty = true,
                LastModified = DateTime.UtcNow
            };

            // ✅ Phase 3.2: Update metadata cache for fast reads
            _metadataCache.Add(blockName, writeOp.Entry);
            
            // Issue #906: visible to readers immediately, but only as a PENDING entry — a registry snapshot keeps
            // serializing the block's last committed entry until the write worker has put the bytes on disk
            // (WriteBatchToDiskCoreLocked commits the entry after the physical write).
            _blockRegistry.AddPendingBlock(blockName, writeOp.Entry);

            // Issue #921: the pending flag is raised *after* the operation is queued and the registry/cache know about
            // it. Raised before the queue, a flush that ran between the two saw an empty queue, cleared the flag, and
            // the operation that landed right after it was left in the queue with the flag down — the next
            // FlushAsync() early-returned on "nothing pending", the registry was never persisted with the new block
            // offset, and a reopen read the previous block (an UPDATE that set a column to '' came back as the old
            // value under the instrumented run). Issue #1287: also advances the durable-flush generation so a
            // statement's FullSync flush point cannot early-return after a read drained the queue without fsyncing.
            MarkLogicalWrite();
        }
        finally
        {
            _ioGate.Release();
        }
    }

    /// <summary>
    /// ✅ Phase 3.3: Delta-update optimization for in-place modifications.
    /// Updates only the specified region within an existing block without rewriting the entire block.
    /// Expected improvement: 95% faster UPDATE operations (344ms → 15ms).
    /// </summary>
    /// <param name="blockName">Block identifier</param>
    /// <param name="offset">Byte offset within the block (relative to block start)</param>
    /// <param name="data">Data to write at the specified offset</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <exception cref="InvalidOperationException">If block doesn't exist</exception>
    /// <exception cref="ArgumentOutOfRangeException">If update would exceed block bounds</exception>
    public async Task UpdateBlockAsync(
        string blockName, 
        long offset, 
        ReadOnlyMemory<byte> data, 
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(blockName);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);

        // A queued full write of this block would land on top of the delta (and replace its registry entry);
        // drain it first, as ReadBlockAsync does.
        if (Volatile.Read(ref _hasPendingWrites) != 0)
        {
            await FlushPendingWritesAsync(cancellationToken, flushToDisk: false).ConfigureAwait(false);
        }

        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // ✅ Verify block exists
            if (!_blockRegistry.TryGetBlock(blockName, out var entry))
            {
                throw new InvalidOperationException($"Cannot update non-existent block '{blockName}'. Use WriteBlockAsync to create new blocks.");
            }

            // ✅ Issue #341: in-place delta writes are incompatible with block-level
            // AES-GCM (ciphertext regions are not positionally independent). Encrypted
            // databases must rewrite full blocks via WriteBlockAsync.
            if (_encryption is not null)
            {
                throw new NotSupportedException(
                    "In-place block updates (UpdateBlockAsync) are not supported on encrypted databases; use WriteBlockAsync to rewrite the full block.");
            }

            // ✅ Validate bounds
            if (offset + data.Length > (long)entry.Length)
            {
                throw new ArgumentOutOfRangeException(nameof(offset), 
                    $"Update would exceed block bounds: offset={offset}, updateLength={data.Length}, blockLength={entry.Length}");
            }
            
            // ✅ Calculate absolute file offset
            var absoluteOffset = entry.Offset + (ulong)offset;
            
            // ✅ Track dirty pages for this modification
            _dirtyTracker.MarkDirty(blockName, offset, data.Length);
            
            // ✅ Write only the modified region (delta write - NOT the entire block!), then record the checksum of
            // the block as it now stands, so the next read validates instead of reporting corruption.
            lock (_writeBatchLock)
            {
                DrainWriteQueueLocked();

                WriteRangeLocked((long)absoluteOffset, data.Span);

                // Issue #899: the delta is written as raw bytes, so the Compressed flag must go with it — left set,
                // the next read would try to decompress plain bytes.
                RecordStoredChecksumLocked(blockName, entry with
                {
                    Flags = (entry.Flags & ~(uint)BlockFlags.Compressed) | (uint)BlockFlags.Dirty
                });
            }
            
            MarkLogicalWrite();
            
            // ✅ WAL logging for crash recovery
            if (_isInTransaction)
            {
                await _walManager.LogWriteAsync(blockName, absoluteOffset, data, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _ioGate.Release();
        }
    }

    /// <summary>
    /// ✅ Phase 2: Batch delta-update optimization using DirtyPageTracker.
    /// Updates only the dirty page ranges within a block, dramatically reducing I/O.
    /// Expected improvement: 95% faster UPDATE operations (330ms → 15ms).
    /// </summary>
    /// <param name="blockName">Block identifier</param>
    /// <param name="fullData">Complete new block data (used as source for dirty ranges)</param>
    /// <param name="dirtyRanges">List of (Offset, Length) tuples representing modified regions</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Number of bytes actually written (sum of all dirty ranges)</returns>
    /// <exception cref="InvalidOperationException">If block doesn't exist</exception>
    /// <exception cref="ArgumentOutOfRangeException">If any range exceeds block bounds</exception>
    public async Task<long> UpdateBlockAsync(
        string blockName,
        ReadOnlyMemory<byte> fullData,
        IReadOnlyList<(long Offset, int Length)> dirtyRanges,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(blockName);
        ArgumentNullException.ThrowIfNull(dirtyRanges);
        
        // ✅ Short-circuit: No dirty pages = no-op
        if (dirtyRanges.Count == 0)
        {
            return 0;
        }

        // A queued full write of this block would land on top of the dirty ranges; drain it first.
        if (Volatile.Read(ref _hasPendingWrites) != 0)
        {
            await FlushPendingWritesAsync(cancellationToken, flushToDisk: false).ConfigureAwait(false);
        }

        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // ✅ Verify block exists
            if (!_blockRegistry.TryGetBlock(blockName, out var entry))
            {
                throw new InvalidOperationException($"Cannot update non-existent block '{blockName}'. Use WriteBlockAsync to create new blocks.");
            }

            // ✅ Issue #341: in-place delta writes are incompatible with block-level
            // AES-GCM (ciphertext regions are not positionally independent). Encrypted
            // databases must rewrite full blocks via WriteBlockAsync.
            if (_encryption is not null)
            {
                throw new NotSupportedException(
                    "In-place block updates (UpdateBlockAsync) are not supported on encrypted databases; use WriteBlockAsync to rewrite the full block.");
            }

            long totalBytesWritten = 0;

            lock (_writeBatchLock)
            {
                DrainWriteQueueLocked();
            }

            // ✅ Write each dirty range sequentially
            foreach (var (offset, length) in dirtyRanges)
            {
                // ✅ Validate bounds
                if (offset + length > fullData.Length)
                {
                    throw new ArgumentOutOfRangeException(nameof(dirtyRanges),
                        $"Dirty range exceeds fullData bounds: offset={offset}, length={length}, dataSize={fullData.Length}");
                }
                
                if (offset + length > (long)entry.Length)
                {
                    throw new ArgumentOutOfRangeException(nameof(dirtyRanges),
                        $"Dirty range exceeds block bounds: offset={offset}, length={length}, blockLength={entry.Length}");
                }
                
                // ✅ Extract dirty region from fullData
                var dirtyData = fullData.Slice((int)offset, length);
                
                // ✅ Calculate absolute file offset
                var absoluteOffset = entry.Offset + (ulong)offset;
                
                // ✅ Write only the dirty region (NOT the entire block!)
                lock (_writeBatchLock)
                {
                    WriteRangeLocked((long)absoluteOffset, dirtyData.Span);
                }
                
                totalBytesWritten += length;
                
                // ✅ WAL logging for crash recovery (per-range for granularity)
                if (_isInTransaction)
                {
                    await _walManager.LogWriteAsync(blockName, absoluteOffset, dirtyData, cancellationToken).ConfigureAwait(false);
                }
            }
            
            // ✅ Flush file stream to ensure data is written (Phase 1 fix for encryption)
            await _fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            
            // ✅ Mark block as dirty and record the checksum of the block as it now stands. Issue #899: the raw
            // dirty ranges replace stored bytes, so the Compressed flag is cleared with them.
            lock (_writeBatchLock)
            {
                RecordStoredChecksumLocked(blockName, entry with
                {
                    Flags = (entry.Flags & ~(uint)BlockFlags.Compressed) | (uint)BlockFlags.Dirty
                });
            }

            MarkLogicalWrite();
            
            return totalBytesWritten;
        }
        finally
        {
            _ioGate.Release();
        }
    }



    /// <inheritdoc/>
    /// <remarks>
    /// ✅ Phase 3.2: Uses metadata cache for fast lookups.
    /// ✅ Phase 3.3: Uses ArrayPool for buffer allocation to reduce GC pressure.
    /// </remarks>
    public async Task<byte[]?> ReadBlockAsync(string blockName, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Read-your-writes: WriteBlockAsync only queues the bytes (the write-behind worker persists them
        // later), so a read issued right after a write would otherwise read the zero fill of an unwritten
        // region, see a checksum mismatch and "self-heal" the registry to match the zeros — losing the
        // block. Draining the queue first (outside _ioGate, which this method takes below) makes a read
        // observe every write issued before it, which is what PageBasedAdapter and the storage tests rely on.
        if (Volatile.Read(ref _hasPendingWrites) != 0)
        {
            await FlushPendingWritesAsync(cancellationToken, flushToDisk: false).ConfigureAwait(false);
        }

        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // ✅ Phase 3.2: Try metadata cache first (fast path)
            BlockEntry entry;
            if (!_metadataCache.TryGet(blockName, out entry))
            {
                // Cache miss - fetch from registry and cache it
                if (!_blockRegistry.TryGetBlock(blockName, out entry))
                {
                    return null;
                }
                
                // Add to cache for future reads
                _metadataCache.Add(blockName, entry);
            }

            // ✅ Phase 3.3: Rent buffer from ArrayPool (zero allocation)
            var pooledBuffer = ArrayPool<byte>.Shared.Rent((int)entry.Length);
            try
            {
                var buffer = pooledBuffer.AsMemory(0, (int)entry.Length);
                lock (_writeBatchLock)
                {
                    // A write enqueued between the drain above and _ioGate has already put its entry in the
                    // registry while its bytes are still queued. Writes enqueue under _ioGate, which this read
                    // holds, so writing what is queued now makes the bytes read below match the entry.
                    DrainWriteQueueLocked();

                    _fileStream.Position = (long)entry.Offset;
                    _fileStream.ReadExactly(buffer.Span);
                }

                // A mismatch is corruption: every path that writes or moves a block's bytes records their checksum,
                // so the registry is never "repaired" from bytes that may be the damaged ones.
                if (!ValidateChecksum(entry, buffer.Span))
                {
                    throw new ScdbCorruptionException(
                        $"Checksum mismatch for block '{blockName}': the {entry.Length} bytes stored at offset {entry.Offset} do not match the SHA-256 recorded in the block registry.",
                        CorruptionSeverity.Severe,
                        (long)entry.Offset,
                        blockName);
                }

                // ✅ Phase 3.3: Copy to result array (caller owns this memory)
                var result = new byte[entry.Length];
                buffer.Span.CopyTo(result);

                // ✅ Issue #341: decrypt the block. A wrong key throws an AES-GCM
                // authentication exception instead of silently returning garbage.
                if (_encryption is not null)
                {
                    result = _encryption.Decrypt(result, "block"u8);
                }

                // ✅ Compression: decompress after decrypt. ValidateHeader has already proved the file's
                // recorded mode equals the configured one, so the option IS the block's mode here.
                if ((entry.Flags & (uint)BlockFlags.Compressed) != 0)
                {
                    result = BlockCompressor.Decompress(result, _compressionMode);
                }

                return result;
            }
            finally
            {
                // ✅ Phase 3.3: Return buffer to pool
                ArrayPool<byte>.Shared.Return(pooledBuffer);
            }
        }
        finally
        {
            _ioGate.Release();
        }
    }

    /// <summary>
    /// ✅ C# 15: Background task for write-behind cache processing.
    /// Batches write operations for optimal disk throughput.
    /// 
    /// Performance: Reduces disk I/O by ~50% through write batching.
    /// Phase 3 Fix: Responds to flush signals for immediate batch processing.
    /// </summary>
    private async Task ProcessWriteQueueAsync()
    {
        // ✅ C# 15: Collection expression for batch list
        List<WriteOperation> batch = [];

        try
        {
            while (!_writeCts.Token.IsCancellationRequested)
            {
                batch.Clear();

                // Create timeout for batch collection
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(_writeCts.Token);
                timeoutCts.CancelAfter(WRITE_BATCH_TIMEOUT_MS);

                try
                {
                    // ✅ Phase 3 Fix: Wait for first write OR flush signal
                    var waitTask = _writeQueue.Reader.WaitToReadAsync(_writeCts.Token).AsTask();
                    var flushTask = _flushSignal.WaitAsync(WRITE_BATCH_TIMEOUT_MS, _writeCts.Token);

                    var completedTask = await Task.WhenAny(waitTask, flushTask).ConfigureAwait(false);

                    if (completedTask == flushTask && await flushTask)
                    {
                        // ✅ Flush signal received - process immediately. Dequeue + write atomically
                        // under _writeBatchLock so a concurrent FlushPendingWritesAsync can never
                        // pass its own lock barrier while this worker holds dequeued-but-unwritten
                        // operations (Issue #400: the registry + fsync could be persisted before the
                        // newest block version reached the file, so a reopen observed the previous
                        // block version - 500 vs 499 rows on slow macOS/Linux/container runners).
                        lock (_writeBatchLock)
                        {
                            while (_writeQueue.Reader.TryRead(out var op))
                            {
                                batch.Add(op);
                                if (batch.Count >= WRITE_BATCH_SIZE) break;
                            }

                            if (batch.Count > 0)
                            {
                                WriteBatchDequeuedForTesting?.Invoke();
                                WriteBatchToDiskCoreLocked(batch);
                            }
                        }
                    }
                    else
                    {
                        var canRead = await waitTask.ConfigureAwait(false);
                        if (!canRead)
                        {
                            // Channel completed — no more data will arrive. Exit gracefully
                            // to prevent tight-loop spinning while awaiting CTS cancellation.
                            break;
                        }

                        // Normal batch collection + write (atomic under the lock, see above).
                        lock (_writeBatchLock)
                        {
                            while (batch.Count < WRITE_BATCH_SIZE && _writeQueue.Reader.TryRead(out var op))
                            {
                                batch.Add(op);
                            }

                            if (batch.Count > 0)
                            {
                                WriteBatchDequeuedForTesting?.Invoke();
                                WriteBatchToDiskCoreLocked(batch);
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (timeoutCts.Token.IsCancellationRequested)
                {
                    // Timeout reached - SemaphoreSlim.WaitAsync returns false on timeout rather
                    // than throwing, so this path only runs on real cancellation; loop re-checks.
                }

                // Hand buffered data to the OS (outside the lock for better concurrency).
                await _fileStream.FlushAsync(_writeCts.Token).ConfigureAwait(false);
                await Task.Yield(); // ✅ Allow other work between batches
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown
        }
        finally
        {
            // ✅ Flush remaining writes before shutdown (atomic dequeue + write).
            lock (_writeBatchLock)
            {
                while (_writeQueue.Reader.TryRead(out var op))
                {
                    batch.Add(op);
                }

                if (batch.Count > 0)
                {
                    WriteBatchToDiskCoreLocked(batch);
                }
            }
        }
    }

    /// <summary>
    /// Coalesces a batch of write operations and performs the physical data writes plus the
    /// in-memory registry/cache update.
    /// MUST be called while holding <see cref="_writeBatchLock"/>; performs only synchronous I/O
    /// so the caller can make (dequeue + write) atomic with respect to FlushPendingWritesAsync.
    /// Issue #400: keeping the dequeued operations and their disk write inside one lock scope
    /// closes the reopen race where the newest block version was dequeued by the worker but not
    /// yet written when a flush persisted the registry and fsynced (500 vs 499 rows on slow
    /// macOS/Linux/container runners).
    /// </summary>
    private static bool HasDuplicateBlockNames(List<WriteOperation> batch)
    {
        for (int i = 0; i < batch.Count; i++)
        {
            for (int j = i + 1; j < batch.Count; j++)
            {
                if (string.Equals(batch[i].BlockName, batch[j].BlockName, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private void WriteBatchToDiskCoreLocked(List<WriteOperation> batch)
    {
        if (batch.Count == 0) return;

        // 2026-12-17: every WriteOperation is already a complete block write carrying its own data and
        // pre-computed SHA-256 checksum. When no block appears twice in the batch, the coalescing buffer
        // only added copies (a pooled rent + a new byte[] per coalesced write) and a second SHA-256 over
        // the same bytes; write the queued array directly instead. Batches with a repeated block still
        // take the coalescing path below (last full-block write wins).
        if (!HasDuplicateBlockNames(batch))
        {
            batch.Sort(static (a, b) => a.Entry.Offset.CompareTo(b.Entry.Offset));
            foreach (var op in batch)
            {
                WriteRangeLocked((long)op.Entry.Offset, op.Data.AsSpan());
            }

            foreach (var op in batch)
            {
                _blockRegistry.AddOrUpdateBlock(op.BlockName, op.Entry);
                _blockCache[op.BlockName] = new BlockMetadata
                {
                    Name = op.BlockName,
                    BlockType = op.Entry.BlockType,
                    Size = (long)op.Entry.Length,
                    Offset = (long)op.Entry.Offset,
                    Checksum = op.Checksum,
                    IsEncrypted = _options.EnableEncryption,
                    IsDirty = (op.Entry.Flags & (uint)BlockFlags.Dirty) != 0,
                    LastModified = DateTime.UtcNow,
                };
            }

            return;
        }

        // ✅ Phase 2 Fix: Coalesce overlapping writes to same block
        using var coalescedBuffer = new CoalescedWriteBuffer(_header.PageSize);

        foreach (var op in batch)
        {
            // Add each write to the coalescing buffer
            coalescedBuffer.AddFullBlockWrite(op.BlockName, op.Data.AsSpan(), op.Entry);
        }

        var coalescedWrites = coalescedBuffer.GetCoalescedWrites();

        // ✅ Sort coalesced writes by offset for sequential I/O (reduces disk seeks)
        coalescedWrites.Sort((a, b) => a.Entry.Offset.CompareTo(b.Entry.Offset));

        // Write all coalesced operations sequentially, then update the registry + cache. Keeping
        // (data write + registry update) atomic under the caller-held lock guarantees consistency
        // even when the async flush is cancelled during Dispose (previously the registry update was
        // skipped -> block lost / data/registry mismatch on reopen). Issue #345.
        foreach (var coalesced in coalescedWrites)
        {
            if (coalesced.IsFullBlock)
            {
                // Full block write - write entire data
                WriteRangeLocked((long)coalesced.Entry.Offset, coalesced.Data.AsSpan());
            }
            else
            {
                // ✅ Delta update - write only dirty ranges (95% I/O reduction!)
                foreach (var (offset, length) in coalesced.DirtyRanges)
                {
                    var absoluteOffset = coalesced.Entry.Offset + (ulong)offset;
                    WriteRangeLocked((long)absoluteOffset, coalesced.Data.AsSpan((int)offset, length));
                }
            }
        }

        // Update registry + cache (fast, in-memory) so the on-disk data and the registry entry can
        // never diverge.
        foreach (var coalesced in coalescedWrites)
        {
            _blockRegistry.AddOrUpdateBlock(coalesced.BlockName, coalesced.Entry);

            // Compute checksum for cache
            var checksum = SHA256.HashData(coalesced.Data);

            _blockCache[coalesced.BlockName] = new BlockMetadata
            {
                Name = coalesced.BlockName,
                BlockType = coalesced.Entry.BlockType,
                Size = (long)coalesced.Entry.Length,
                Offset = (long)coalesced.Entry.Offset,
                Checksum = checksum,
                IsEncrypted = _options.EnableEncryption,
                IsDirty = (coalesced.Entry.Flags & (uint)BlockFlags.Dirty) != 0,
                LastModified = DateTime.UtcNow,
            };
        }
    }


    /// <inheritdoc/>
    public async Task DeleteBlockAsync(string blockName, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!_blockRegistry.TryGetBlock(blockName, out var entry))
        {
            return;
        }

        // Mark as deleted in WAL
        if (_isInTransaction)
        {
            await _walManager.LogDeleteAsync(blockName, cancellationToken);
        }

        // A write of this block that is still queued must reach the file before its pages are freed: written later,
        // it would put the deleted block back in the registry and overwrite whichever block is given those pages next.
        lock (_writeBatchLock)
        {
            DrainWriteQueueLocked();
        }

        // Free pages
        var pages = (entry.Length + (ulong)_header.PageSize - 1) / (ulong)_header.PageSize;
        _freeSpaceManager.FreePages(entry.Offset, (int)pages);

        // Remove from registry
        _blockRegistry.RemoveBlock(blockName);

        // Remove from cache (the metadata cache too: a read would otherwise follow the freed pages)
        _blockCache.TryRemove(blockName, out _);
        _metadataCache.Remove(blockName);

        // Issue #1287: mark the deletion for the durability boundary after the registry and caches agree with it.
        MarkLogicalWrite();
    }

    /// <summary>
    /// ✅ OPTIMIZED: Explicitly flush all pending writes to disk without recreating worker.
    /// Used for transactions and explicit synchronization points.
    /// 
    /// Performance: Drains queue immediately, avoiding batch timeout delays.
    /// Phase 3 Fix: Reduces flush time from ~2900ms to <300ms for 1000 operations.
    /// </summary>
    public async Task FlushPendingWritesAsync(CancellationToken cancellationToken = default, bool flushToDisk = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // ✅ Phase 3 Fix: Signal background worker to immediately process current batch
        try
        {
            _flushSignal.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already signaled - ignore
        }

        // ✅ Yield to allow background worker a chance to process current batch
        // (No fixed delay — the drain loop below handles any remaining items)
        await Task.Yield();

        // ✅ Drain the queue AND write under ONE _writeBatchLock scope. The write-behind worker
        // also dequeues + writes under the same lock, so acquiring it here guarantees that when we
        // release it every operation that was enqueued before this flush began has been physically
        // written and reflected in the in-memory registry. Issue #400: previously the flush drained
        // the queue, wrote it, and then re-acquired the lock as a barrier - but the worker could
        // dequeue the newest operations into its local batch in between, so the barrier passed
        // while the newest block version was still unwritten. The registry flush + fsync that
        // followed then persisted a stale view of the file, so a reopen could observe the previous
        // block version (500 vs 499 rows) on slow macOS/Linux/container filesystems.
        bool wroteBatch;
        lock (_writeBatchLock)
        {
            List<WriteOperation> pendingOps = [];
            while (_writeQueue.Reader.TryRead(out var op))
            {
                pendingOps.Add(op);
            }

            wroteBatch = pendingOps.Count > 0;
            if (wroteBatch)
            {
                WriteBatchToDiskCoreLocked(pendingOps);
            }

            Thread.MemoryBarrier(); // intentional: drain waits for the in-flight batch
        }

        // Hand buffered data to the OS before persisting the registry / fsyncing below.
        if (wroteBatch)
        {
            await _fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        if (flushToDisk)
        {
            // A registry flush clears its dirty count before writing its snapshot. Pass through the registry gate even
            // when the count is currently zero, so this durable flush cannot return before an in-flight write.
            await _blockRegistry.FlushAsync(cancellationToken).ConfigureAwait(false);

            // ✅ Ensure registry flushes all dirty entries (includes full disk sync)
            // ForceFlushAsync performs Flush(flushToDisk: true) when registry is dirty,
            // which covers both registry and data writes on the same file stream.
            if (_blockRegistry.HasDirtyEntries)
            {
                await _blockRegistry.ForceFlushAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                // Registry already clean (e.g. background flush processed it),
                // but we still need a full disk sync for any data written above.
                _fileStream.Flush(flushToDisk: true);
            }
        }

        // Clear the flag only when nothing is left in the queue. A write enqueued while this flush ran set the
        // flag after its own enqueue, and resetting it here would make HasPendingChanges report clean — a
        // following FlushAsync would then early-return and leave that write queued until the background
        // worker's next tick: a durability gap if the process closes the file in between.
        // Issue #993: the check takes _writeBatchLock — the worker may hold a dequeued batch that is not committed to
        // the registry yet (the queue looks empty, the work is not done).
        if (NothingPendingLocked())
        {
            Volatile.Write(ref _hasPendingWrites, 0);
        }
    }

    /// <inheritdoc/>
    public IEnumerable<string> EnumerateBlocks()
    {
        // ✅ Issue #345: hide system metadata blocks (e.g. "sys:fsm") from the public API.
        return _blockRegistry.EnumerateBlockNames().Where(n => !n.StartsWith("sys:", StringComparison.Ordinal));
    }

    /// <inheritdoc/>
    public BlockMetadata? GetBlockMetadata(string blockName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_blockCache.TryGetValue(blockName, out var cached))
        {
            return cached;
        }

        if (!_blockRegistry.TryGetBlock(blockName, out var entry))
        {
            return null;
        }

        var metadata = new BlockMetadata
        {
            Name = blockName,
            BlockType = entry.BlockType,
            Size = (long)entry.Length,
            Offset = (long)entry.Offset,
            Checksum = GetChecksum(entry),
            IsEncrypted = _options.EnableEncryption,
            IsDirty = (entry.Flags & (uint)BlockFlags.Dirty) != 0,
            LastModified = DateTime.UtcNow
        };

        _blockCache[blockName] = metadata;
        return metadata;
    }

    /// <inheritdoc/>
    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!HasPendingChanges)
        {
            return;
        }

        // ✅ CRITICAL FIX: macOS CI regression - use flushToDisk: true for durable persistence
        // FlushAsync() is called from Database.Flush() after INSERT operations.
        // On macOS, filesystem buffering is aggressive - data stays in OS cache without fsync.
        // With flushToDisk: false, data is lost on database reopen (test failure: expected 2 rows, got 1).
        // Solution: Always use FileStream.Flush(flushToDisk: true) for guaranteed durability.
        await FlushInternalAsync(cancellationToken, flushToDisk: true).ConfigureAwait(false);
    }

    /// <summary>
    /// Forces a fully durable flush to disk.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task ForceFlushAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!HasPendingChanges)
        {
            return;
        }

        await FlushInternalAsync(cancellationToken, flushToDisk: true).ConfigureAwait(false);
    }

    private async Task FlushInternalAsync(CancellationToken cancellationToken, bool flushToDisk)
    {
        // Issue #1287: every logical write that completed before this durable flush started is covered by the fsync
        // and registry snapshot below. The captured generation is only advanced once that flush has finished, so a
        // write racing the flush stays "needs durable flush" until its own bytes and registry entry are fsynced.
        long durableTarget = flushToDisk ? Interlocked.Read(ref _writeGeneration) : 0;

        // ✅ CRITICAL FIX: Flush write-behind queue FIRST
        // Without this, queued writes may not be persisted, causing:
        // 1. Data loss on crash
        // 2. Slow performance due to background batch timeouts (200ms each)
        // This fixes the Phase3 performance test failure (2922ms → <300ms)
        await FlushPendingWritesAsync(cancellationToken, flushToDisk: false).ConfigureAwait(false);

        // ✅ Issue #345: entries can be added to the registry while a flush is writing (the
        // background worker updates data + registry under _writeBatchLock). Loop a bounded
        // number of times so the final registry write is never missing trailing entries.
        await FlushRegistryAsync(cancellationToken, flushToDisk, passes: 4).ConfigureAwait(false);

        await FlushAuxiliaryMetadataAsync(cancellationToken).ConfigureAwait(false);

        await FlushPendingWritesAsync(cancellationToken, flushToDisk: false).ConfigureAwait(false);

        if (flushToDisk)
        {
            _fileStream.Flush(flushToDisk: true);

            _header.LastTransactionId++;
            _header.LastCheckpointLsn = _walManager.CurrentLsn;
            await WriteHeaderAsync().ConfigureAwait(false);

            _fileStream.Flush(flushToDisk: true);
        }
        else
        {
            await _fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        // Issue #921 test seam: awaited at the tail of a flush, after the write queue has been drained and the header
        // written, and before the pending decision (#993 moved it past the header write so a test can also place a
        // write into the window in which the write-behind worker holds a dequeued batch).
        if (FlushTailForTesting is { } flushTail)
        {
            await flushTail().ConfigureAwait(false);
        }

        // Issue #921: a write that is queued while this flush runs is not left behind it. The pending flag is cleared
        // only when the queue is empty and the registry holds nothing dirty — anything that arrived meanwhile is
        // flushed here (bounded), and while it is not, the flag stays up so the caller's next FlushAsync() does not
        // early-return on a pending write.
        // Issue #993: both the condition and the flag clear take _writeBatchLock (NothingPendingLocked) — read without
        // it they saw "queue empty, registry clean" while the write-behind worker held dequeued-but-uncommitted writes,
        // and the flush returned with the tail write missing from the registry on disk.
        for (var pass = 0; pass < 4 && !NothingPendingLocked(); pass++)
        {
            await FlushPendingWritesAsync(cancellationToken, flushToDisk: flushToDisk).ConfigureAwait(false);

            // Issue #921 follow-up: a write the tail drained can leave the registry dirty again (the tail's own
            // FlushPendingWritesAsync runs with flushToDisk: false, and a concurrent registry flush can clear the
            // dirty flag just before the entry lands). Persist it here, so a flush that returns has left both the
            // data AND the registry naming it on disk — the pin test caught this window under load.
            await FlushRegistryIfDirtyAsync(cancellationToken, flushToDisk).ConfigureAwait(false);
        }

        if (flushToDisk)
        {
            AdvanceDurableGeneration(durableTarget);
        }

        if (NothingPendingLocked())
        {
            Volatile.Write(ref _hasPendingWrites, 0);
        }

        // #1169: after a complete flush the on-disk data and registry agree, so the implicit undo log that protected
        // every write since the previous consistent point has nothing left to undo. An explicit transaction keeps
        // its log until Commit/Rollback. This is the very end of the flush: clearing earlier let a trailing write
        // re-arm the log and the next open then undid a state that was already consistent.
        ClearImplicitUndoIfIdle();

        if (flushToDisk)
        {
            await MaybeRunAutoMaintenanceAfterFlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Flushes the block registry while it holds dirty entries — bounded passes, because a concurrent writer can add entries while a flush runs (issue #345).</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="flushToDisk">Whether the registry flush must reach the disk (fsync) or only the OS.</param>
    /// <param name="passes">The upper bound on passes.</param>
    private async Task FlushRegistryAsync(CancellationToken cancellationToken, bool flushToDisk, int passes)
    {
        // Wait for an already-running timer/threshold flush even when it has reset the dirty count but has not written
        // its snapshot yet. This is essential before rollback can discard its undo image.
        await _blockRegistry.FlushAsync(cancellationToken).ConfigureAwait(false);

        for (var i = 0; i < passes && _blockRegistry.HasDirtyEntries; i++)
        {
            if (flushToDisk)
            {
                await _blockRegistry.ForceFlushAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _blockRegistry.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Flushes the block registry once when it holds dirty entries.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <param name="flushToDisk">Whether the registry flush must reach the disk (fsync) or only the OS.</param>
    private async Task FlushRegistryIfDirtyAsync(CancellationToken cancellationToken, bool flushToDisk)
    {
        if (!_blockRegistry.HasDirtyEntries)
        {
            return;
        }

        if (flushToDisk)
        {
            await _blockRegistry.ForceFlushAsync(cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _blockRegistry.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Flushes the free-space map, the table directory and the WAL when any of them holds pending state.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    private async Task FlushAuxiliaryMetadataAsync(CancellationToken cancellationToken)
    {
        if (_freeSpaceManager.IsDirty)
        {
            await _freeSpaceManager.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        if (_tableDirectoryManager.IsDirty)
        {
            _tableDirectoryManager.Flush();
        }

        if (_walManager.HasPendingEntries)
        {
            await _walManager.CheckpointAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Performs a WAL checkpoint, ensuring all committed transactions are durable.
    /// ✅ SCDB Phase 3: Explicit checkpoint coordination.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    public async Task CheckpointAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        
        // First flush all pending writes
        await FlushInternalAsync(cancellationToken, flushToDisk: true).ConfigureAwait(false);
        
        // Then checkpoint the WAL
        await _walManager.CheckpointAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async Task<VacuumResult> VacuumAsync(VacuumMode mode, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var result = await VacuumCoreAsync(mode, cancellationToken, timeBudget: null).ConfigureAwait(false);
        RecordMaintenanceResult(result, "ManualVacuum");
        return result;
    }

    private async Task<VacuumResult> VacuumCoreAsync(
        VacuumMode mode,
        CancellationToken cancellationToken,
        TimeSpan? timeBudget)
    {
        var sw = Stopwatch.StartNew();
        var stats = GetStatistics();
        var fileSizeBefore = stats.TotalSize;
        var fragmentationBefore = stats.FragmentationPercent;

        try
        {
            return mode switch
            {
                VacuumMode.Quick => await VacuumQuickAsync(stats, sw, cancellationToken),
                VacuumMode.Incremental => await VacuumIncrementalAsync(stats, sw, cancellationToken, timeBudget),
                VacuumMode.Full => await VacuumFullAsync(stats, sw, cancellationToken),
                _ => throw new ArgumentException($"Invalid vacuum mode: {mode}")
            };
        }
        catch (Exception ex)
        {
            return new VacuumResult
            {
                Mode = mode,
                DurationMs = sw.ElapsedMilliseconds,
                FileSizeBefore = fileSizeBefore,
                FileSizeAfter = GetFileSizeSafely(),
                FragmentationBefore = fragmentationBefore,
                FragmentationAfter = stats.FragmentationPercent,
                Success = false,
                ErrorMessage = ex.Message
            };
        }
    }

    /// <summary>
    /// Runs automatic maintenance after a completed durable flush, when <see cref="DatabaseOptions.AutoVacuum"/> is on.
    /// Never runs inside a transaction or while writes are pending, and only one automatic run may be active.
    /// </summary>
    private async Task MaybeRunAutoMaintenanceAfterFlushAsync(CancellationToken cancellationToken)
    {
        if (!_options.AutoVacuum || _disposed || _isDisposing)
        {
            return;
        }

        if (IsInTransaction || HasPendingChanges)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _autoMaintenanceRunning, 1, 0) != 0)
        {
            return;
        }

        try
        {
            if (!_options.AutoVacuum || _disposed || _isDisposing || IsInTransaction || HasPendingChanges)
            {
                return;
            }

            var stats = GetStatistics();
            var decision = AutoMaintenancePolicy.Evaluate(
                stats,
                _options,
                AutoMaintenancePolicy.GetFreeDiskBytes(_filePath));

            if (!decision.ShouldRun)
            {
                RecordMaintenanceSkip(decision.Reason);
                return;
            }

            var result = await VacuumCoreAsync(
                decision.Mode,
                cancellationToken,
                AutoMaintenancePolicy.DefaultTimeBudget).ConfigureAwait(false);
            RecordMaintenanceResult(result, decision.Reason);
        }
        catch (OperationCanceledException)
        {
            RecordMaintenanceOutcome(DateTime.UtcNow, 0, "Cancelled", "Automatic maintenance cancellation requested.");
        }
        catch (Exception ex)
        {
            RecordMaintenanceOutcome(DateTime.UtcNow, 0, "Failed", ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _autoMaintenanceRunning, 0);
        }
    }

    private void RecordMaintenanceResult(VacuumResult result, string reason)
    {
        var effectiveReason = result.Success
            ? reason
            : string.IsNullOrWhiteSpace(result.ErrorMessage) ? "Failed" : result.ErrorMessage;
        RecordMaintenanceOutcome(
            DateTime.UtcNow,
            result.Success ? result.BytesReclaimed : 0,
            effectiveReason,
            result.Success ? null : result.ErrorMessage);
    }

    private void RecordMaintenanceOutcome(
        DateTime timestamp,
        long reclaimedBytes,
        string? reason,
        string? error)
    {
        lock (_maintenanceStateLock)
        {
            _lastMaintenanceUtc = timestamp;
            _lastMaintenanceReclaimedBytes = reclaimedBytes;
            _lastMaintenanceReason = reason;
            _lastMaintenanceError = error;
        }
    }

    private void RecordMaintenanceSkip(string reason)
    {
        lock (_maintenanceStateLock)
        {
            _lastMaintenanceReason = reason;
            _lastMaintenanceError = null;
        }
    }

    internal void SetNextMaintenanceSchedule(DateTime? nextUtc)
    {
        lock (_maintenanceStateLock)
        {
            _nextMaintenanceUtc = nextUtc;
        }
    }

    /// <inheritdoc/>
    public void BeginTransaction()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_transactionLock)
        {
            if (_isInTransaction)
            {
                throw new InvalidOperationException("Transaction already in progress");
            }

            _ioGate.Wait(_writeCts.Token);
            try
            {
                _walManager.BeginTransaction();
                try
                {
                    StartTransactionUndoLog();
                    _isInTransaction = true;
                }
                catch
                {
                    _walManager.RollbackTransaction();
                    throw;
                }
            }
            finally
            {
                _ioGate.Release();
            }
        }
    }

    /// <summary>
    /// Opens the transaction's undo log (issue #930). Queued writes are drained first: they were made before the
    /// transaction and must be in the file before the first pre-image is taken, or the log would undo a write the
    /// caller had already been told about.
    /// </summary>
    private void StartTransactionUndoLog()
    {
        // #1169: bring any uncommitted autocommit writes to a durable, self-consistent baseline before the explicit
        // transaction resets the undo log. This also drains the queue and persists the registry + FSM + header.
        FlushInternalAsync(CancellationToken.None, flushToDisk: true).GetAwaiter().GetResult();

        lock (_writeBatchLock)
        {
            _fileStream.Flush();

            var pageSize = (int)(_header.PageSize > 0 ? _header.PageSize : ScdbFileHeader.DEFAULT_PAGE_SIZE);

            // The log file is opened once per database handle and reused: every transaction truncates it to its header
            // instead of creating a file and deleting it again (the fixed cost the reporter's 6 MB run measured).
            if (_undoLog is null)
            {
                _undoLog = TransactionUndoLog.Open(_filePath, _fileStream.Length, pageSize);
            }
            else
            {
                _undoLog.Begin(_fileStream.Length, pageSize);
            }
        }
    }

    /// <summary>
    /// Writes <paramref name="data"/> at <paramref name="position"/> under the write-batch lock, logging the pre-image
    /// of every page it changes first (issue #930).
    /// <para>
    /// This is the single place where the file is written: data blocks, in-place block updates, the block registry,
    /// the free-space map, the table directory, the WAL and the header all come through here, so a transaction's undo
    /// log cannot miss a write — and a page the transaction changes twice is logged once.
    /// </para>
    /// </summary>
    /// <param name="position">The file offset to write at.</param>
    /// <param name="data">The bytes to write.</param>
    private void WriteRangeLocked(long position, ReadOnlySpan<byte> data)
    {
        EnsureImplicitUndoCaptureLocked();
        _undoLog?.CaptureRange(_fileStream.SafeFileHandle, _fileStream.Length, position, data);
        _fileStream.Position = position;
        _fileStream.Write(data);
    }

    /// <summary>
    /// #1169: keeps an undo log capturing every write between two consistent flush points, so a process killed
    /// mid-write leaves a log whose pre-images put the database back to the previous consistent state (committed
    /// seed rows stay readable instead of hitting a checksum mismatch). An explicit transaction starts its own log
    /// through <see cref="StartTransactionUndoLog"/>.
    /// </summary>
    private void EnsureImplicitUndoCaptureLocked()
    {
        if (_options.IsReadOnly || _undoLog is { IsCapturing: true })
        {
            return;
        }

        var pageSize = (int)(_header.PageSize > 0 ? _header.PageSize : ScdbFileHeader.DEFAULT_PAGE_SIZE);
        if (_undoLog is null)
        {
            _undoLog = TransactionUndoLog.Open(_filePath, _fileStream.Length, pageSize);
        }
        else
        {
            _undoLog.Begin(_fileStream.Length, pageSize);
        }
    }

    /// <summary>Drops the implicit undo log after a complete flush, unless an explicit transaction owns it.</summary>
    private void ClearImplicitUndoIfIdle()
    {
        if (_isInTransaction)
        {
            return;
        }

        lock (_writeBatchLock)
        {
            if (!_isInTransaction)
            {
                _undoLog?.Clear();
            }
        }
    }

    /// <summary>
    /// Removes the transaction's undo log: the transaction committed (its data is flushed) or was fully rolled back
    /// (the file matches the restored state), so the log is no longer an undo (issues #928, #930).
    /// </summary>
    internal void DiscardTransactionUndoImage()
    {
        // Truncated, not deleted: the file handle is reused by the next transaction (the delete per transaction was the
        // cost), and a crash after this line finds an empty log, which the open removes without restoring anything.
        _undoLog?.Clear();
    }

    /// <summary>
    /// Puts the rolled-back state on disk before the undo log is dropped (issue #970): the writes the rollback queued
    /// (the restored rows) are drained, the block registry that describes them is persisted and the file is handed to
    /// the OS. Without it a <c>ROLLBACK</c> returned while the restore was still in the write-behind queue — and the
    /// next open, after a kill or after a connection closed inside the next transaction, found data pages and a
    /// registry that never belonged to one state ("Checksum mismatch for block 'table:t:data'", outside review E.11).
    /// A process kill is what this has to survive, so the OS handoff of <see cref="FlushInternalAsync"/> is enough; the
    /// undo log's own promise stops at a power loss too.
    /// </summary>
    internal void FlushRolledBackState()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        FlushInternalAsync(CancellationToken.None, flushToDisk: false).GetAwaiter().GetResult();
    }

    /// <inheritdoc/>
    public async Task CommitTransactionAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_transactionLock)
        {
            if (!_isInTransaction)
            {
                throw new InvalidOperationException("No active transaction");
            }
        }

        await _walManager.CommitTransactionAsync(cancellationToken);
        await FlushAsync(cancellationToken);

        lock (_transactionLock)
        {
            _isInTransaction = false;
        }

        // Issue #928/#930: committed and flushed — the log is no longer an undo. A kill before this line leaves the
        // log, and the next open replays it: the commit was never acknowledged, so losing it keeps atomicity.
        DiscardTransactionUndoImage();

        // The commit flush ran while the transaction was still open, so automatic maintenance is offered only now,
        // after the commit is complete and the transaction marker is down.
        await MaybeRunAutoMaintenanceAfterFlushAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public void RollbackTransaction() => RollbackTransactionCore(keepUndoCapture: false);

    /// <summary>
    /// Ends the transaction on the WAL but leaves the undo log capturing (issue #970). The callers that write the
    /// restored state right after the rollback (the database's <c>CancelBatchUpdate</c>, the failed-commit path, a
    /// connection closed inside a transaction) and then clear the log or leave it for the next open need every page of
    /// that window in the log: with capture stopped, a kill or a close before the clear left pre-images of the data
    /// pages beside a registry the restore had already rewritten, and the next open reported
    /// <c>Checksum mismatch for block 'table:t:data'</c> (outside review E.11).
    /// </summary>
    internal void RollbackTransactionKeepingUndoCapture() => RollbackTransactionCore(keepUndoCapture: true);

    private void RollbackTransactionCore(bool keepUndoCapture)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_transactionLock)
        {
            if (!_isInTransaction)
            {
                throw new InvalidOperationException("No active transaction");
            }

            _walManager.RollbackTransaction();
            _isInTransaction = false;

            // Capture stops with the transaction — unless the caller still has to write (and flush) the restored state:
            // pages written after the capture stopped cannot be undone by the log's pre-images, which is what made the
            // next open see a registry and data pages that never belonged to one state (issue #970). Those callers drop
            // the log with DiscardTransactionUndoImage once the restored state is on disk.
            if (!keepUndoCapture)
            {
                _undoLog?.StopCapture();
            }
        }
    }

    /// <inheritdoc/>
    public bool IsInTransaction
    {
        get
        {
            lock (_transactionLock)
            {
                return _isInTransaction;
            }
        }
    }

    /// <inheritdoc/>
    public StorageStatistics GetStatistics()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var fsmStats = _freeSpaceManager.GetDetailedStatistics();
        var walStats = _walManager.GetStatistics();
        var fragmentationPercent = fsmStats.FragmentationPercent;
        _header.FragmentationPercent = (ulong)Math.Clamp((long)Math.Round(fragmentationPercent * 100.0), 0, 10000);

        DateTime? lastMaintenance;
        long lastReclaimed;
        string? lastReason;
        string? lastError;
        DateTime? nextMaintenance;
        lock (_maintenanceStateLock)
        {
            lastMaintenance = _lastMaintenanceUtc;
            lastReclaimed = _lastMaintenanceReclaimedBytes;
            lastReason = _lastMaintenanceReason;
            lastError = _lastMaintenanceError;
            nextMaintenance = _nextMaintenanceUtc;
        }

        return new StorageStatistics
        {
            TotalSize = _fileStream.Length,
            UsedSpace = _fileStream.Length - fsmStats.FreeSpace,
            FreeSpace = fsmStats.FreeSpace,
            FragmentationPercent = fragmentationPercent,
            BlockCount = _blockRegistry.Count,
            DirtyBlocks = _blockCache.Values.Count(b => b.IsDirty),
            PageCount = (long)_header.AllocatedPages,
            FreePages = fsmStats.FreePages,
            WalSize = walStats.Size,
            LastVacuum = _header.LastVacuumTime > 0 
                ? DateTimeOffset.FromUnixTimeMilliseconds((long)_header.LastVacuumTime).UtcDateTime
                : null,
            LastMaintenance = lastMaintenance,
            LastMaintenanceReclaimedBytes = lastReclaimed,
            LastMaintenanceReason = lastReason,
            LastMaintenanceError = lastError,
            NextMaintenance = nextMaintenance
        };
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed) return;
        // Delegate to DisposeAsync via Task.Run to escape any SynchronizationContext
        // and prevent sync-over-async deadlocks in ASP.NET / UI thread shutdown paths.
        Task.Run(() => DisposeAsync().AsTask()).GetAwaiter().GetResult();
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;

        _isDisposing = true;
        try
        {
            if (_isInTransaction)
            {
                // Issue #970: the forced flush below writes this unfinished transaction's pages (data, registry,
                // header). The undo log has to capture them, or the next open restores the data pages from its
                // pre-images and keeps the registry of the transaction — the checksum mismatch of the outside review
                // (E.11, "connection closed inside the next transaction"). The log is left behind on purpose here.
                RollbackTransactionKeepingUndoCapture();
            }

            // Cancel the write worker FIRST to prevent tight-loop spinning.
            // If TryComplete() is called before CancelAsync(), the worker enters a
            // hot loop because WaitToReadAsync returns false immediately on a completed
            // channel but the CTS is not yet canceled, creating thousands of pending
            // semaphore wait tasks that overwhelm CancelAsync callback processing.
            await _writeCts.CancelAsync().ConfigureAwait(false);

            // Signal queue completion so the worker's finally block drains remaining items
            _writeQueue.Writer.TryComplete();

            try
            {
                // Safety timeout prevents indefinite hang if the worker is stuck.
                // Deliberately uses CancellationToken.None: the CTS is already canceled above,
                // so passing _writeCts.Token would return immediately; the timeout is the
                // intended cancellation here.
                await _writeWorkerTask.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected on shutdown
            }
            catch (TimeoutException)
            {
                // Worker didn't exit in time — proceed with best-effort disposal
            }
            catch
            {
                // Worker may fail during shutdown — best effort
            }

            // Force flush any remaining pending changes
            try
            {
                await ForceFlushAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Best effort — subsystems may already be partially torn down
            }

            // ✅ CRITICAL (issue #345): always close the file stream, even if a subsystem
            // Dispose() throws. If the stream is not closed the file handle leaks and a
            // subsequent Open()/reopen on Windows fails with IOException "file in use".
            try
            {
                _blockRegistry?.Dispose();
                _freeSpaceManager?.Dispose();
                _walManager?.Dispose();
                _tableDirectoryManager?.Dispose();
                // The undo log's handle is released here; an empty log (the last transaction committed or rolled back)
                // is removed too, so a cleanly closed database leaves no log behind. A log that still holds entries is
                // kept: an open transaction died with this handle and the next open has to undo it. A clean close has
                // already flushed the final state, so its implicit undo log has nothing left to undo (#1169).
                if (!_isInTransaction)
                {
                    _undoLog?.Clear();
                }

                var undoLog = _undoLog;
                _undoLog = null;
                if (undoLog is not null)
                {
                    var logIsEmpty = undoLog.IsEmpty;
                    undoLog.Dispose();
                    if (logIsEmpty)
                    {
                        var logPath = _filePath + TransactionUndoLog.Suffix;
                        if (DatabaseFileLock.LockFileExists(logPath))
                        {
                            try
                            {
                                File.Delete(logPath);
                            }
                            catch (IOException)
                            {
                                // Left behind, the empty log is removed by the next open without restoring anything.
                            }
                        }
                    }
                }
                _memoryMappedFile?.Dispose();
            }
            finally
            {
                try
                {
                    if (_fileStream is not null)
                        await _fileStream.DisposeAsync().ConfigureAwait(false);
                }
                catch { /* best effort */ }
            }

            // Dispose the cipher to zeroize the in-memory key, then zeroize the stored DEK.
            try { _encryption?.Dispose(); } catch { /* best effort */ }
            if (_dek is not null)
            {
                CryptographicOperations.ZeroMemory(_dek);
                _dek = null;
            }

            try { _writeCts?.Dispose(); } catch { /* best effort */ }
            try { _flushSignal?.Dispose(); } catch { /* best effort */ }
        }
        catch
        {
            // Best effort cleanup
        }
        finally
        {
            // Issue #675: release the cross-process lock last, once no handle to the file is left. The lock file stays on
            // disk on purpose (see DatabaseFileLock) — a stale one blocks nobody. It lives in the finally block so a
            // subsystem Dispose that throws cannot skip it and leave the database locked for the next Open
            // (observed as a DatabaseInUseException on an immediate reopen in a parallel test run, 2026-12-17).
            try { _fileLock?.Dispose(); } catch { /* best effort */ }
            if (_writerReservationKey is { } reservationKey)
            {
                _writerReservationKey = null;
                ReleaseInProcessWriter(reservationKey);
            }
            _disposed = true;
        }

        GC.SuppressFinalize(this);
    }

    // ==================== PRIVATE HELPER METHODS ====================

    /// <summary>
    /// Writes the root block-registry chunk containing the sys:fsm entry so the FSM block can be
    /// located on reopen. Format: [RegistryChunkHeader(64)][BlockEntry(96)].
    /// </summary>
    private static void WriteRootRegistryChunk(
        FileStream fs, ulong registryRootOffset, ulong registryRootLength,
        ulong fsmBlockOffset, ulong fsmBlockLength, IScdbContentCipher? cipher)
    {
        var regionSize = checked((int)registryRootLength);
        var region = ArrayPool<byte>.Shared.Rent(regionSize);
        try
        {
            var regionSpan = region.AsSpan(0, regionSize);
            regionSpan.Clear();

            var fsmEntry = new BlockEntry
            {
                BlockType = (uint)Scdb.BlockType.FreeSpaceMap,
                Offset = fsmBlockOffset,
                Length = fsmBlockLength,
                Flags = 0
            };
            var namedFsmEntry = BlockEntry.WithName(ScdbFileHeader.FSM_BLOCK_NAME, fsmEntry);

            var chunkHeader = new RegistryChunkHeader
            {
                Magic = RegistryChunkHeader.MAGIC,
                Version = RegistryChunkHeader.CURRENT_VERSION,
                EntryCount = 1,
                NextChunkOffset = 0,
                NextChunkLength = 0
            };
            MemoryMarshal.Write(regionSpan[..RegistryChunkHeader.SIZE], in chunkHeader);
            MemoryMarshal.Write(regionSpan.Slice(RegistryChunkHeader.SIZE, BlockEntry.SIZE), in namedFsmEntry);

            if (cipher is not null)
            {
                cipher.EncryptPage(regionSpan, "region"u8);
            }

            fs.Position = (long)registryRootOffset;
            fs.Write(regionSpan);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(region, clearArray: cipher is not null);
        }
    }

    /// <summary>
    /// Writes the free-space-map block marking all metadata pages as allocated.
    /// </summary>
    private static void WriteFsmBlock(
        FileStream fs, ulong fsmBlockOffset, ulong fsmBlockLength,
        FreeSpaceMapHeader fsmHeader, ulong reservedPages, IScdbContentCipher? cipher)
    {
        var fsmRegionSize = checked((int)fsmBlockLength);
        var fsmRegion = ArrayPool<byte>.Shared.Rent(fsmRegionSize);
        try
        {
            var fsmSpan = fsmRegion.AsSpan(0, fsmRegionSize);
            fsmSpan.Clear();

            MemoryMarshal.Write(fsmSpan[..FreeSpaceMapHeader.SIZE], in fsmHeader);

            // Write L1 bitmap — mark all reserved pages as allocated (bit = 1)
            var bitmapSizeBytes = (int)((reservedPages + 7) / 8);
            var bitmapSlice = fsmSpan.Slice(FreeSpaceMapHeader.SIZE, bitmapSizeBytes);
            bitmapSlice.Fill(0xFF);
            var trailingBits = bitmapSizeBytes * 8 - (int)reservedPages;
            if (trailingBits > 0 && bitmapSizeBytes > 0)
            {
                bitmapSlice[^1] = (byte)(0xFF >> trailingBits);
            }

            // Write L2 extent count (0 extents)
            MemoryMarshal.Write(fsmSpan.Slice(FreeSpaceMapHeader.SIZE + bitmapSizeBytes), 0);

            if (cipher is not null)
            {
                cipher.EncryptPage(fsmSpan, "region"u8);
            }

            fs.Position = (long)fsmBlockOffset;
            fs.Write(fsmSpan);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(fsmRegion, clearArray: cipher is not null);
        }
    }

    /// <summary>
    /// Reads the legacy format-v1 registry from the source stream and appends every named data-block
    /// entry to <paramref name="entries"/> (decrypting the region when a DEK is present).
    /// </summary>
    private static void ReadLegacyRegistry(
        FileStream src, ulong oldRegistryOffset, ulong oldRegistryLength,
        byte[]? dek, List<(string Name, BlockEntry Entry)> entries)
    {
        var regBuffer = new byte[oldRegistryLength];
        src.Position = (long)oldRegistryOffset;
        src.ReadExactly(regBuffer);
        if (dek is not null)
        {
            using var cipher = new AesGcmEncryption(dek);
            cipher.DecryptPage(regBuffer);
        }

        var regSpan = regBuffer.AsSpan();
        if (regSpan.Length >= BlockRegistryHeader.SIZE)
        {
            var regHeader = BlockRegistryHeader.Parse(regSpan[..BlockRegistryHeader.SIZE]);
            if (regHeader.IsValid && regHeader.BlockCount > 0)
            {
                var count = Math.Min((int)regHeader.BlockCount, (regSpan.Length - BlockRegistryHeader.SIZE) / BlockEntry.SIZE);
                for (var i = 0; i < count; i++)
                {
                    var entry = BlockEntry.Parse(regSpan.Slice(BlockRegistryHeader.SIZE + (i * BlockEntry.SIZE), BlockEntry.SIZE));
                    var name = entry.GetName();
                    if (!string.IsNullOrEmpty(name))
                    {
                        entries.Add((name, entry));
                    }
                }
            }
        }
    }

    private static void InitializeNewFile(
        FileStream fs,
        DatabaseOptions options,
        ref ScdbFileHeader header,
        byte[]? dek,
        CryptoBootstrap? bootstrap,
        byte[]? cryptoBootstrap)
    {
        // Note: header bootstrap (ULID marker, encryption mode/nonce, wrapped-DEK key bundle)
        // is prepared by Open() BEFORE this method so the initial metadata can be encrypted
        // from the very first byte.

        // ✅ 1.9.5: New files store ULIDs in the ULID-spec-compliant encoding from birth.
        header.FeatureFlags |= ScdbFileHeader.FEATURE_ULID_SPEC;
        header.FeatureFlags |= ScdbFileHeader.FEATURE_DYNAMIC_METADATA;

        // ✅ Compression: set compression mode in header
        header.CompressionMode = (byte)options.BlockCompression;
        static ulong AlignToPage(ulong value, int pageSize)
        {
            var pageSizeUlong = (ulong)pageSize;
            return (value + pageSizeUlong - 1) / pageSizeUlong * pageSizeUlong;
        }

        // ✅ Dynamic metadata layout (issue #345): WAL + TableDir remain fixed regions; the
        // BlockRegistry is a single growable block and the FSM is a named block (sys:fsm).
        // Layout: [Header][CryptoBootstrap (v3)][WAL][TableDir][RegistryRootChunk][FSM block (sys:fsm)][data...]
        header.WalOffset = AlignToPage(
            ScdbFileHeader.HEADER_SIZE + (ulong)(cryptoBootstrap?.Length ?? 0), options.PageSize);
        header.WalLength = (ulong)options.PageSize * (ulong)options.WalBufferSizePages;

        header.TableDirOffset = header.WalOffset + header.WalLength;
        header.TableDirLength = (ulong)options.PageSize * (ulong)options.TableDirectorySizePages;

        // Initial registry block size (issue #345): BlockRegistrySizePages pages. The registry
        // still grows (relocates) automatically when it outgrows this initial capacity.
        var registryRootLength = (ulong)options.PageSize * (ulong)options.BlockRegistrySizePages;
        header.RegistryRootOffset = AlignToPage(header.TableDirOffset + header.TableDirLength, options.PageSize);
        header.RegistryRootLength = registryRootLength;

        var fsmBlockOffset = header.RegistryRootOffset + registryRootLength;
        var fsmBlockLength = (ulong)options.PageSize * (ulong)options.FsmSizePages;

        // Allocate space for all metadata structures
        var totalMetadataSize = fsmBlockOffset + fsmBlockLength;

        var remainder = totalMetadataSize % (ulong)options.PageSize;
        if (remainder != 0)
        {
            totalMetadataSize += ((ulong)options.PageSize - remainder);
        }

        fs.SetLength((long)totalMetadataSize);

        // ✅ CRITICAL FIX 1: Write SCDB file header immediately to disk
        fs.Position = 0;
        var headerBuffer = new byte[ScdbFileHeader.HEADER_SIZE];
        header.WriteTo(headerBuffer);
        fs.Write(headerBuffer);

        if (cryptoBootstrap is { Length: > 0 })
        {
            fs.Position = ScdbFileHeader.CRYPTO_BOOTSTRAP_OFFSET;
            fs.Write(cryptoBootstrap);
        }

        // ✅ Write the root block-registry chunk with the sys:fsm entry so the FSM block can be
        // located on reopen. Format: [RegistryChunkHeader(64)][BlockEntry(96)].
        using var initCipher = CreateContentCipher(header, dek, bootstrap);
        WriteRootRegistryChunk(fs, header.RegistryRootOffset, registryRootLength, fsmBlockOffset, fsmBlockLength, initCipher);

        // ✅ Write the FSM block marking all metadata pages as allocated.
        var reservedPages = totalMetadataSize / (ulong)options.PageSize;
        header.AllocatedPages = reservedPages;

        var fsmHeader = new FreeSpaceMapHeader
        {
            Magic = FreeSpaceMapHeader.MAGIC,
            Version = FreeSpaceMapHeader.CURRENT_VERSION,
            TotalPages = reservedPages,
            FreePages = 0,     // All reserved pages are allocated (metadata)
            LargestExtent = 0,
            BitmapOffset = (uint)FreeSpaceMapHeader.SIZE,
            ExtentMapOffset = (uint)(FreeSpaceMapHeader.SIZE + 128)
        };

        WriteFsmBlock(fs, fsmBlockOffset, fsmBlockLength, fsmHeader, reservedPages, initCipher);

        // Re-write header with updated AllocatedPages
        fs.Position = 0;
        header.WriteTo(headerBuffer);
        fs.Write(headerBuffer);

        fs.Flush(flushToDisk: true);  // Ensure all metadata is durable
    }

    /// <summary>
    /// Migrates a legacy format-v1 file (fixed-offset metadata regions) to the dynamic-metadata
    /// layout (format v2, issue #345). Uses the temp-file/backup swap pattern: builds
    /// <c>&lt;path&gt;.migrate.tmp</c>, then atomically promotes it with the original preserved
    /// as <c>&lt;path&gt;.backup</c>. Data blocks are never moved — only the metadata regions are
    /// re-laid-out — so block checksums and (self-contained) ciphertexts remain valid.
    /// </summary>
    private static void MigrateV1ToV2(string filePath, DatabaseOptions options, ref ScdbFileHeader header, byte[]? dek)
    {
        var tempPath = filePath + ".migrate.tmp";
        var backupPath = filePath + ".backup";
        var pageSize = header.PageSize;

        // Legacy (v1) metadata locations are still readable through the same byte offsets.
        var oldRegistryOffset = header.RegistryRootOffset;   // 0x20 = v1 BlockRegistryOffset
        var oldRegistryLength = header.RegistryRootLength;   // 0x28 = v1 BlockRegistryLength
        var oldFsmLength = header.ReservedRegion1;           // 0x38 = v1 FsmLength
        var oldWalOffset = header.WalOffset;
        var oldWalLength = header.WalLength;
        var oldTableDirOffset = header.TableDirOffset;
        var oldTableDirLength = header.TableDirLength;

        static ulong AlignToPage(ulong value, int ps)
        {
            var psu = (ulong)ps;
            return (value + psu - 1) / psu * psu;
        }

        var src = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 0, FileOptions.RandomAccess);
        var dst = new FileStream(tempPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 0, FileOptions.RandomAccess);

        var fileSize = src.Length;
        var totalPages = (ulong)((fileSize + pageSize - 1) / pageSize);

        // Read the legacy registry to collect all data-block entries (decrypt when needed).
        var entries = new List<(string Name, BlockEntry Entry)>();
        ReadLegacyRegistry(src, oldRegistryOffset, oldRegistryLength, dek, entries);

        // New dynamic layout (v2): [Header][WAL][TableDir][RegistryRoot][FSM block][data].
        var newWalOffset = AlignToPage(ScdbFileHeader.HEADER_SIZE, pageSize);
        var newTableDirOffset = newWalOffset + oldWalLength;
        var registryNeeded = (ulong)(RegistryChunkHeader.SIZE + ((entries.Count + 1L) * BlockEntry.SIZE));
        var configuredRoot = (ulong)options.PageSize * (ulong)options.BlockRegistrySizePages;
        var newRegistryOffset = AlignToPage(newTableDirOffset + oldTableDirLength, pageSize);
        var newRegistryLength = AlignToPage(Math.Max(configuredRoot, registryNeeded), pageSize);
        var newFsmOffset = newRegistryOffset + newRegistryLength;

        var bitmapBytes = (int)((totalPages + 7) / 8);
        var requiredFsm = (ulong)(FreeSpaceMapHeader.SIZE + bitmapBytes + sizeof(int));
        var newFsmLength = AlignToPage(Math.Max(requiredFsm, oldFsmLength), pageSize);
        if (dek is not null)
        {
            newFsmLength = AlignToPage(newFsmLength + AesGcmEncryption.OverheadSize, pageSize);
        }

        var newMetadataEnd = newFsmOffset + newFsmLength;

        // Build the new header.
        var newHeader = header;
        newHeader.FormatVersion = ScdbFileHeader.CURRENT_VERSION;
        newHeader.FeatureFlags |= ScdbFileHeader.FEATURE_DYNAMIC_METADATA;
        newHeader.RegistryRootOffset = newRegistryOffset;
        newHeader.RegistryRootLength = newRegistryLength;
        newHeader.ReservedRegion0 = 0;
        newHeader.ReservedRegion1 = 0;
        newHeader.WalOffset = newWalOffset;
        newHeader.TableDirOffset = newTableDirOffset;
        newHeader.FileSize = (ulong)fileSize;
        newHeader.AllocatedPages = totalPages;

        var headerBuffer = new byte[ScdbFileHeader.HEADER_SIZE];
        newHeader.WriteTo(headerBuffer);
        dst.Write(headerBuffer);

        // Copy WAL + TableDir regions verbatim (the GCM nonce/tag live in the region, no offset AAD).
        CopyRegion(src, dst, oldWalOffset, newWalOffset, oldWalLength);
        CopyRegion(src, dst, oldTableDirOffset, newTableDirOffset, oldTableDirLength);

        // Write the root registry chunk: [RegistryChunkHeader][sys:fsm][data entries...].
        WriteNewRegistryChunk(dst, newRegistryOffset, (int)newRegistryLength, entries, newFsmOffset, newFsmLength, dek);

        // Write the rebuilt FSM block (all new metadata pages + data-block pages allocated).
        WriteRebuiltFsm(dst, new RebuildFsmArgs(newFsmOffset, newFsmLength, newMetadataEnd, totalPages, dek, pageSize), entries);

        // Copy the data region verbatim (blocks keep their old offsets → checksums stay valid).
        var oldDataStart = oldTableDirOffset + oldTableDirLength;
        CopyRegion(src, dst, oldDataStart, oldDataStart, (ulong)(fileSize - (long)oldDataStart));

        dst.Flush(flushToDisk: true);
        src.Dispose();
        dst.Dispose();

        // Atomic swap with backup preservation.
        if (File.Exists(backupPath))
        {
            File.Delete(backupPath);
        }
        File.Move(filePath, backupPath);
        File.Move(tempPath, filePath);

        // Update the in-memory header for the caller.
        header = newHeader;
    }



    /// <summary>
    /// Scalar parameters for <see cref="WriteRebuiltFsm"/> (kept under the 7-parameter Sonar limit).
    /// </summary>
    private readonly record struct RebuildFsmArgs(
        ulong FsmOffset, ulong FsmLength, ulong NewMetadataEnd,
        ulong TotalPages, byte[]? Dek, int PageSize);

    /// <summary>
    /// Writes the rebuilt v2 FSM block: all new metadata pages plus every data-block page are
    /// marked allocated; everything else is free.
    /// </summary>
    private static void WriteRebuiltFsm(FileStream dst, RebuildFsmArgs args, List<(string Name, BlockEntry Entry)> entries)
    {
        var buffer = ArrayPool<byte>.Shared.Rent((int)args.FsmLength);
        try
        {
            var span = buffer.AsSpan(0, (int)args.FsmLength);
            span.Clear();

            var bitmapSizeBytes = (int)((args.TotalPages + 7) / 8);
            var bitmap = new byte[bitmapSizeBytes];

            void SetPageAllocated(ulong page)
            {
                if (page >= args.TotalPages)
                {
                    return;
                }

                bitmap[(int)(page / 8)] |= (byte)(1 << (int)(page % 8));
            }

            // All new metadata pages.
            var metadataPages = args.NewMetadataEnd / (ulong)args.PageSize;
            for (ulong p = 0; p < metadataPages; p++)
            {
                SetPageAllocated(p);
            }

            // Every data-block page (blocks keep their old offsets).
            ulong allocatedCount = metadataPages;
            foreach (var (_, entry) in entries)
            {
                var startPage = entry.Offset / (ulong)args.PageSize;
                var pageCount = (entry.Length + (ulong)args.PageSize - 1) / (ulong)args.PageSize;
                for (ulong p = 0; p < pageCount; p++)
                {
                    if (startPage + p >= metadataPages)
                    {
                        SetPageAllocated(startPage + p);
                        allocatedCount++;
                    }
                }
            }

            var header = new FreeSpaceMapHeader
            {
                Magic = FreeSpaceMapHeader.MAGIC,
                Version = FreeSpaceMapHeader.CURRENT_VERSION,
                TotalPages = args.TotalPages,
                FreePages = args.TotalPages > allocatedCount ? args.TotalPages - allocatedCount : 0,
                LargestExtent = 0,
                BitmapOffset = (uint)FreeSpaceMapHeader.SIZE,
                ExtentMapOffset = (uint)(FreeSpaceMapHeader.SIZE + bitmapSizeBytes + sizeof(int))
            };
            MemoryMarshal.Write(span[..FreeSpaceMapHeader.SIZE], in header);
            bitmap.CopyTo(span.Slice(FreeSpaceMapHeader.SIZE, bitmapSizeBytes));
            MemoryMarshal.Write(span.Slice(FreeSpaceMapHeader.SIZE + bitmapSizeBytes, sizeof(int)), 0);

            if (args.Dek is not null)
            {
                using var cipher = new AesGcmEncryption(args.Dek);
                cipher.EncryptPage(span);
            }

            dst.Position = (long)args.FsmOffset;
            dst.Write(span);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: args.Dek is not null);
        }
    }

    /// <summary>
    /// Copies a byte range verbatim from source to destination at explicit offsets.
    /// </summary>
    private static void CopyRegion(FileStream src, FileStream dst, ulong srcOffset, ulong dstOffset, ulong length)
    {
        if (length == 0)
        {
            return;
        }

        const int chunkSize = 1 << 20;
        var remaining = (long)length;
        var buffer = ArrayPool<byte>.Shared.Rent(chunkSize);
        try
        {
            src.Position = (long)srcOffset;
            dst.Position = (long)dstOffset;
            while (remaining > 0)
            {
                var read = (int)Math.Min(remaining, chunkSize);
                src.ReadExactly(buffer, 0, read);
                dst.Write(buffer, 0, read);
                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Writes the v2 root registry chunk: [RegistryChunkHeader][sys:fsm][legacy entries].
    /// </summary>
    private static void WriteNewRegistryChunk(
        FileStream dst, ulong chunkOffset, int chunkLength,
        List<(string Name, BlockEntry Entry)> entries,
        ulong fsmOffset, ulong fsmLength, byte[]? dek)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(chunkLength);
        try
        {
            var span = buffer.AsSpan(0, chunkLength);
            span.Clear();

            var fsmEntry = BlockEntry.WithName(ScdbFileHeader.FSM_BLOCK_NAME, new BlockEntry
            {
                BlockType = (uint)Scdb.BlockType.FreeSpaceMap,
                Offset = fsmOffset,
                Length = fsmLength,
                Flags = 0
            });

            var chunkHeader = new RegistryChunkHeader
            {
                Magic = RegistryChunkHeader.MAGIC,
                Version = RegistryChunkHeader.CURRENT_VERSION,
                EntryCount = (ulong)(entries.Count + 1),
                NextChunkOffset = 0,
                NextChunkLength = 0
            };
            MemoryMarshal.Write(span[..RegistryChunkHeader.SIZE], in chunkHeader);
            MemoryMarshal.Write(span.Slice(RegistryChunkHeader.SIZE, BlockEntry.SIZE), in fsmEntry);

            var offset = RegistryChunkHeader.SIZE + BlockEntry.SIZE;
            foreach (var (name, entry) in entries)
            {
                if (offset + BlockEntry.SIZE > span.Length)
                {
                    break;
                }

                var named = BlockEntry.WithName(name, entry);
                MemoryMarshal.Write(span.Slice(offset, BlockEntry.SIZE), in named);
                offset += BlockEntry.SIZE;
            }

            if (dek is not null)
            {
                using var cipher = new AesGcmEncryption(dek);
                cipher.EncryptPage(span);
            }

            dst.Position = (long)chunkOffset;
            dst.Write(span);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: dek is not null);
        }
    }
    private static ScdbFileHeader LoadHeader(FileStream fs)
    {
        Span<byte> buffer = stackalloc byte[(int)ScdbFileHeader.HEADER_SIZE];
        fs.Position = 0;
        fs.ReadExactly(buffer);  // ✅ Use ReadExactly
        return ScdbFileHeader.Parse(buffer);
    }

    private static void ValidateHeader(ScdbFileHeader header, DatabaseOptions options)
    {
        if (!header.IsValid)
        {
            throw new InvalidDataException(
                $"Invalid SCDB file: magic=0x{header.Magic:X16}, version={header.FormatVersion}");
        }

        if (header.PageSize != options.PageSize)
        {
            throw new InvalidOperationException(
                $"Page size mismatch: file has {header.PageSize}, options specify {options.PageSize}");
        }

        // ✅ Issue #341: enforce encryption-mode consistency. A file that was created
        // encrypted must be reopened with EnableEncryption + the correct key; a plaintext
        // file must not be opened with EnableEncryption = true.
        bool fileEncrypted = header.EncryptionMode != 0;
        if (fileEncrypted != options.EnableEncryption)
        {
            throw new InvalidOperationException(
                fileEncrypted
                    ? "This SCDB file is encrypted; open it with EnableEncryption = true and the correct EncryptionKey."
                    : "This SCDB file is not encrypted; open it with EnableEncryption = false.");
        }

        // ✅ Compression: enforce compression-mode consistency. A file created with compression
        // must be reopened with the same mode (decompression requires the matching algorithm).
        if (header.CompressionMode != (byte)options.BlockCompression)
        {
            throw new InvalidOperationException(
                header.CompressionMode != 0
                    ? $"This SCDB file uses {(BlockCompressionMode)header.CompressionMode} compression; open it with BlockCompression = {(BlockCompressionMode)header.CompressionMode}."
                    : "This SCDB file is not compressed; open it with BlockCompression = None.");
        }
    }

    private async Task WriteHeaderAsync()
    {
        lock (_writeBatchLock)
        {
            var buffer = new byte[ScdbFileHeader.HEADER_SIZE];
            _header.WriteTo(buffer);
            WriteRangeLocked(0, buffer);
        }
    }

    private async Task<VacuumResult> VacuumQuickAsync(StorageStatistics stats, Stopwatch sw, CancellationToken cancellationToken)
    {
        // Quick: Just checkpoint WAL and update stats
        await _walManager.CheckpointAsync(cancellationToken);
        _header.LastVacuumTime = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await WriteHeaderAsync();
        await _fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);

        return new VacuumResult
        {
            Mode = VacuumMode.Quick,
            DurationMs = sw.ElapsedMilliseconds,
            FileSizeBefore = stats.TotalSize,
            FileSizeAfter = _fileStream.Length,
            BytesReclaimed = 0,
            FragmentationBefore = stats.FragmentationPercent,
            FragmentationAfter = stats.FragmentationPercent,
            BlocksMoved = 0,
            BlocksDeleted = 0,
            Success = true
        };
    }

    private async Task<VacuumResult> VacuumIncrementalAsync(
        StorageStatistics stats,
        Stopwatch sw,
        CancellationToken cancellationToken,
        TimeSpan? timeBudget)
    {
        // Incremental: Compact dirty blocks by moving them to free space. Queued writes go to the file first: a block
        // is moved by copying its bytes, and a write still queued for the old offset would land on freed pages.
        await FlushPendingWritesAsync(cancellationToken, flushToDisk: false).ConfigureAwait(false);

        var dirtyBlocks = _blockCache.Values.Where(b => b.IsDirty).ToList();
        var blocksMoved = 0;
        var bytesReclaimed = 0L;

        foreach (var blockName in dirtyBlocks.Select(b => b.Name))
        {
            if (timeBudget is { } budget && sw.Elapsed >= budget)
            {
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (_blockCache.TryGetValue(blockName, out var cached))
            {
                if (_blockRegistry.TryGetBlock(blockName, out var entry))
                {
                    // Check if block is fragmented (not at optimal position)
                    var pageCount = (int)((entry.Length + (ulong)_header.PageSize - 1) / (ulong)_header.PageSize);
                    var optimalPage = _freeSpaceManager.AllocatePages(pageCount);
                    
                    if (optimalPage < entry.Offset && optimalPage != entry.Offset)
                    {
                        // Move block to better position
                        var blockData = new byte[entry.Length];
                        lock (_writeBatchLock)
                        {
                            _fileStream.Position = (long)entry.Offset;
                            _fileStream.ReadExactly(blockData);

                            // Write to new location
                            _fileStream.Position = (long)optimalPage;
                            _fileStream.Write(blockData);
                        }
                        
                        // Free old location
                        _freeSpaceManager.FreePages(entry.Offset, pageCount);
                        
                        // Update registry
                        var newEntry = entry with { Offset = optimalPage, Flags = entry.Flags & ~(uint)BlockFlags.Dirty };
                        _blockRegistry.AddOrUpdateBlock(blockName, newEntry);
                        _metadataCache.Add(blockName, newEntry);
                        
                        blocksMoved++;
                        bytesReclaimed += (long)entry.Length;
                    }
                    else if (optimalPage != entry.Offset)
                    {
                        // Issue #904: nothing moved, so hand the allocation straight back — an incremental vacuum
                        // that moves nothing used to leak one allocation per run.
                        _freeSpaceManager.FreePages(optimalPage, pageCount);
                    }
                }

                // Mark as clean in cache
                _blockCache[blockName] = new BlockMetadata
                {
                    Name = cached.Name,
                    BlockType = cached.BlockType,
                    Size = cached.Size,
                    Offset = cached.Offset,
                    Checksum = cached.Checksum,
                    IsEncrypted = cached.IsEncrypted,
                    IsDirty = false,
                    LastModified = DateTime.UtcNow
                };
            }
        }

        // Flush registry and FSM
        await _blockRegistry.FlushAsync(cancellationToken);
        await _freeSpaceManager.FlushAsync(cancellationToken);

        _header.LastVacuumTime = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        await WriteHeaderAsync();

        var statsAfter = GetStatistics();

        return new VacuumResult
        {
            Mode = VacuumMode.Incremental,
            DurationMs = sw.ElapsedMilliseconds,
            FileSizeBefore = stats.TotalSize,
            FileSizeAfter = _fileStream.Length,
            BytesReclaimed = bytesReclaimed,
            FragmentationBefore = stats.FragmentationPercent,
            FragmentationAfter = statsAfter.FragmentationPercent,
            BlocksMoved = blocksMoved,
            BlocksDeleted = 0,
            Success = true
        };
    }

    private async Task<VacuumResult> VacuumFullAsync(StorageStatistics stats, Stopwatch sw, CancellationToken cancellationToken)
    {
        // Full: Rewrite entire file compactly to temporary file, then swap
        // Issue #343: temp file must end in ".scdb" — SingleFileStorageProvider.Open appends the
        // extension to paths without it, which previously created "<file>.vacuum.tmp.scdb" while
        // the later File.Move tried to move "<file>.vacuum.tmp" (FileNotFoundException).
        var tempPath = _filePath + ".vacuum.tmp.scdb";
        var backupPath = _filePath + ".backup";
        var blocksMoved = 0;
        var originalMoved = false;
        byte[]? newDek = null;
        
        try
        {
            // Create temporary file with same options (including password-mode key material)
            var tempOptions = new DatabaseOptions
            {
                StorageMode = StorageMode.SingleFile,
                PageSize = _options.PageSize,
                EnableEncryption = _options.EnableEncryption,
                EncryptionKey = _options.EncryptionKey,
                EncryptionPassword = _options.EncryptionPassword,
                EncryptionKeyDerivationIterations = _options.EncryptionKeyDerivationIterations,
                EnableMemoryMapping = false, // Don't use mmap for temp file
                CreateImmediately = true,
                BlockCompression = _options.BlockCompression,
                CompressionThreshold = _options.CompressionThreshold,
                BlockCompressionLevel = _options.BlockCompressionLevel
            };

            using (var tempProvider = SingleFileStorageProvider.Open(tempPath, tempOptions))
            {
                // Copy all blocks to new file in optimal order
                foreach (var blockName in _blockRegistry.EnumerateBlockNames()
                    .Where(n => n != ScdbFileHeader.FSM_BLOCK_NAME).OrderBy(n => n))
                {
                    var blockData = await ReadBlockAsync(blockName, cancellationToken);
                    if (blockData != null)
                    {
                        await tempProvider.WriteBlockAsync(blockName, blockData, cancellationToken);
                        blocksMoved++;
                    }
                }

                // Flush temp file
                await tempProvider.FlushAsync(cancellationToken);

                // Capture the temp file's DEK (password-mode files generate a fresh DEK per file).
                newDek = tempProvider.GetEncryptionKey();
            }

            // Close current file
            _memoryMappedFile?.Dispose();
            await _fileStream.FlushAsync(cancellationToken);
            _fileStream.Close();

            // Replace old file with new file
            if (File.Exists(backupPath))
            {
                File.Delete(backupPath);
            }

            File.Move(_filePath, backupPath);
            originalMoved = true;
            VacuumPhaseObserver?.Invoke("AfterOriginalMovedToBackup");
            File.Move(tempPath, _filePath);
            VacuumPhaseObserver?.Invoke("AfterTempPromoted");

            // Reopen file
            var newFileStream = new FileStream(
                _filePath,
                FileMode.Open,
                FileAccess.ReadWrite,
                _options.FileShareMode,
                bufferSize: 0,
                FileOptions.RandomAccess);

            // Update internal state (Issue #343: direct assignment — reflection-based field
            // mutation breaks under .NET trimming / Native AOT where GetField returns null)
            MemoryMappedFile? newMmf = null;
            if (_options.EnableMemoryMapping)
            {
                newMmf = MemoryMappedFile.CreateFromFile(
                    newFileStream,
                    mapName: null,
                    capacity: 0,
                    MemoryMappedFileAccess.Read,
                    HandleInheritability.None,
                    leaveOpen: true);
            }

            SwapFileStream(newFileStream, newMmf);

            // Reload header + metadata subsystems so in-memory offsets match the compacted file.
            _header = LoadHeader(newFileStream);

            // Password-mode files carry a fresh per-file DEK: adopt the temp file's DEK so the
            // running provider can read/write the new file's ciphertext.
            if (newDek is not null)
            {
                _encryption?.Dispose();
                _encryption = CreateContentCipher(_header, newDek, _cryptoBootstrap);
                _dek = newDek;
            }

            _blockCache.Clear();
            ReloadSubsystems();

            // Delete backup
            File.Delete(backupPath);

            var statsAfter = GetStatistics();
            var bytesReclaimed = stats.TotalSize - statsAfter.TotalSize;

            return new VacuumResult
            {
                Mode = VacuumMode.Full,
                DurationMs = sw.ElapsedMilliseconds,
                FileSizeBefore = stats.TotalSize,
                FileSizeAfter = statsAfter.TotalSize,
                BytesReclaimed = bytesReclaimed,
                FragmentationBefore = stats.FragmentationPercent,
                FragmentationAfter = 0, // Perfectly compacted
                BlocksMoved = blocksMoved,
                BlocksDeleted = 0,
                Success = true
            };
        }
        catch (Exception ex)
        {
            // Cleanup temp file on error
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* Ignore */ }
            }

            // A failure during or after the swap must leave a usable handle: restore the pre-VACUUM image when the
            // original was displaced and the promoted file did not land, then reopen the stream/subsystems.
            if (originalMoved && !File.Exists(_filePath) && File.Exists(backupPath))
            {
                try
                {
                    File.Move(backupPath, _filePath);
                }
                catch
                {
                    // Best effort; the next open performs RecoverInterruptedVacuum.
                }
            }

            ReopenAfterFailedFullVacuum();

            return new VacuumResult
            {
                Mode = VacuumMode.Full,
                DurationMs = sw.ElapsedMilliseconds,
                FileSizeBefore = stats.TotalSize,
                FileSizeAfter = GetFileSizeSafely(),
                BytesReclaimed = 0,
                FragmentationBefore = stats.FragmentationPercent,
                FragmentationAfter = stats.FragmentationPercent,
                BlocksMoved = 0,
                BlocksDeleted = 0,
                Success = false,
                ErrorMessage = ex.Message
            };
        }
    }

    private void ReopenAfterFailedFullVacuum()
    {
        if (_disposed || _isDisposing || !File.Exists(_filePath))
        {
            return;
        }

        try
        {
            try { _fileStream?.Dispose(); } catch { /* may already be closed */ }
            _memoryMappedFile?.Dispose();
            _memoryMappedFile = null;
            var newFileStream = new FileStream(
                _filePath,
                FileMode.Open,
                FileAccess.ReadWrite,
                _options.FileShareMode,
                bufferSize: 0,
                FileOptions.RandomAccess);
            MemoryMappedFile? newMmf = null;
            if (_options.EnableMemoryMapping)
            {
                newMmf = MemoryMappedFile.CreateFromFile(
                    newFileStream,
                    mapName: null,
                    capacity: 0,
                    MemoryMappedFileAccess.Read,
                    HandleInheritability.None,
                    leaveOpen: true);
            }

            SwapFileStream(newFileStream, newMmf);
            _header = LoadHeader(newFileStream);
            _blockCache.Clear();
            ReloadSubsystems();
        }
        catch
        {
            // The next open runs the same recovery and reopens the database.
        }
    }

    private static unsafe BlockEntry SetChecksum(BlockEntry entry, ReadOnlySpan<byte> checksum)
    {
        var result = entry;
        // ✅ Fix: Use Span instead of fixed for already-fixed buffer
        var checksumSpan = new Span<byte>(result.Checksum, 32);
        checksum.CopyTo(checksumSpan);
        return result;
    }

    private static unsafe byte[] GetChecksum(BlockEntry entry)
    {
        var checksum = new byte[32];
        // ✅ Fix: Use Span instead of fixed
        var checksumSpan = new ReadOnlySpan<byte>(entry.Checksum, 32);
        checksumSpan.CopyTo(checksum);
        return checksum;
    }

    private static unsafe bool ValidateChecksum(BlockEntry entry, ReadOnlySpan<byte> data)
    {
        var computedHash = SHA256.HashData(data);
        // ✅ Fix: Use Span instead of fixed
        var storedHash = new ReadOnlySpan<byte>(entry.Checksum, 32);
        return storedHash.SequenceEqual(computedHash);
    }

    /// <summary>
    /// Writes every queued block write to the file and the in-memory registry.
    /// MUST be called while holding <see cref="_writeBatchLock"/>, like <see cref="WriteBatchToDiskCoreLocked"/>.
    /// </summary>
    private void DrainWriteQueueLocked()
    {
        if (_writeQueue.Reader.Count == 0)
        {
            return;
        }

        List<WriteOperation> pendingOps = [];
        while (_writeQueue.Reader.TryRead(out var op))
        {
            pendingOps.Add(op);
        }

        WriteBatchToDiskCoreLocked(pendingOps);
    }

    /// <summary>
    /// Records, in the registry and both caches, the SHA-256 of the bytes <paramref name="entry"/> describes as they
    /// are now stored. For the paths that change a block's bytes in place instead of writing the whole block through
    /// the queue (<see cref="UpdateBlockAsync(string, long, ReadOnlyMemory{byte}, CancellationToken)"/>,
    /// <see cref="GetWriteStream"/>). MUST be called while holding <see cref="_writeBatchLock"/>.
    /// </summary>
    private void RecordStoredChecksumLocked(string blockName, BlockEntry entry)
    {
        var length = checked((int)entry.Length);
        var pooledBuffer = ArrayPool<byte>.Shared.Rent(length);
        byte[] checksum;
        try
        {
            var stored = pooledBuffer.AsSpan(0, length);
            _fileStream.Position = (long)entry.Offset;
            _fileStream.ReadExactly(stored);
            checksum = SHA256.HashData(stored);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(pooledBuffer);
        }

        var updatedEntry = SetChecksum(entry, checksum);
        _blockRegistry.AddOrUpdateBlock(blockName, updatedEntry);
        _metadataCache.Add(blockName, updatedEntry);
        _blockCache[blockName] = new BlockMetadata
        {
            Name = blockName,
            BlockType = updatedEntry.BlockType,
            Size = (long)updatedEntry.Length,
            Offset = (long)updatedEntry.Offset,
            Checksum = checksum,
            IsEncrypted = _options.EnableEncryption,
            IsDirty = (updatedEntry.Flags & (uint)BlockFlags.Dirty) != 0,
            LastModified = DateTime.UtcNow
        };
    }

    /// <summary>Records the checksum of a block a raw <see cref="GetWriteStream"/> stream has just written.</summary>
    private void RecordStoredChecksum(string blockName)
    {
        if (_disposed)
        {
            return;
        }

        lock (_writeBatchLock)
        {
            if (_blockRegistry.TryGetBlock(blockName, out var entry))
            {
                // Issue #899: the stream wrote raw bytes over the block, so the Compressed flag goes with the
                // recorded checksum — left set, the next read would try to decompress plain bytes.
                RecordStoredChecksumLocked(blockName, entry with
                {
                    Flags = (entry.Flags & ~(uint)BlockFlags.Compressed) | (uint)BlockFlags.Dirty
                });
                MarkLogicalWrite();
            }
        }
    }

    /// <summary>
    /// Gets the lock that serializes the write queue's data writes and registry commits; the block registry's
    /// snapshot takes it too, so a persisted snapshot can never contain an entry whose bytes are still queued
    /// (issue #906).
    /// </summary>
    internal Lock WriteBatchLock => _writeBatchLock;

    /// <summary>
    /// Reads a block's bytes exactly as they are stored — encrypted and/or compressed, which is what the block
    /// registry's SHA-256 checksum describes (issue #903). Unlike <see cref="ReadBlockAsync"/> this does not decrypt
    /// or decompress, so a checksum validation compares the checksum with the bytes it was defined over.
    /// </summary>
    /// <param name="blockName">The block name.</param>
    /// <returns>The stored bytes, or <see langword="null"/> when the block does not exist.</returns>
    internal byte[]? ReadStoredBlockBytes(string blockName)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // A queued write of this block has its entry in the registry but not its bytes on disk yet; drain first so
        // the checksum is computed over the bytes that were written, not over the previous version or zeros.
        if (Volatile.Read(ref _hasPendingWrites) != 0)
        {
            FlushPendingWritesAsync(CancellationToken.None, flushToDisk: false).GetAwaiter().GetResult();
        }

        if (!_blockRegistry.TryGetBlock(blockName, out var entry))
        {
            return null;
        }

        // A zero-length block (the single-file overflow block of a table whose values all fit inline) hashes to an
        // empty array; ReadExactly on the empty span is a no-op, so there is no separate branch for it.
        var buffer = new byte[checked((int)entry.Length)];
        lock (_writeBatchLock)
        {
            _fileStream.Position = (long)entry.Offset;
            _fileStream.ReadExactly(buffer);
        }

        return buffer;
    }

    /// <summary>
    /// Gets the underlying FileStream for internal use by subsystems.
    /// </summary>
    internal FileStream GetInternalFileStream() => _fileStream;

    /// <summary>
    /// Issue #343: swaps the underlying file stream (and optional memory-mapped file) after a
    /// full VACUUM file move. Direct field assignment instead of reflection, which is trimmed
    /// under .NET Native AOT / PublishTrimmed (GetField returns null for private fields).
    /// </summary>
    private void SwapFileStream(FileStream newStream, MemoryMappedFile? newMmf)
    {
        _fileStream = newStream;
        _memoryMappedFile = newMmf;
    }

    /// <summary>
    /// Issue #343: returns the current file size, or -1 when the stream is unavailable or
    /// already closed (e.g. from an error path after the old stream was disposed mid-vacuum).
    /// </summary>
    private long GetFileSizeSafely()
    {
        try
        {
            return _fileStream.Length;
        }
        catch
        {
            return -1L;
        }
    }

    /// <summary>
    /// Changes the encryption password (envelope-encryption mode only). The data-encryption-key
    /// is unchanged: only the wrapped-DEK key bundle is re-wrapped with a KEK derived from the
    /// new password + a fresh salt. O(1) — no data re-encryption. The rotation counter in the
    /// header (<c>EncryptionKeyId</c>) is incremented.
    /// </summary>
    internal async Task<EncryptionRotationResult> ChangeEncryptionPasswordAsync(
        string newPassword, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newPassword);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!_options.EnableEncryption || _encryption is null || _dek is null)
        {
            return EncryptionRotationResult.Failed(
                EncryptionRotationOperation.PasswordChanged,
                "ChangeEncryptionPasswordAsync requires an encrypted database.");
        }

        if (_header.KeyMaterialPresent != ScdbFileHeader.KEY_MATERIAL_WRAPPED_DEK)
        {
            return EncryptionRotationResult.Failed(
                EncryptionRotationOperation.PasswordChanged,
                "This database uses a raw encryption key; use RotateEncryptionKeyAsync with a new key instead.");
        }

        await _ioGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Make sure buffered writes are durable before touching the key bundle.
            await FlushAsync(cancellationToken).ConfigureAwait(false);

            if (_header.IsAgileFormat)
            {
                return RewrapAgilePassword(newPassword);
            }

            var salt = RandomNumberGenerator.GetBytes(ScdbFileHeader.KDF_SALT_SIZE);
            var kek = AesGcmEncryption.DeriveKeyFromPassword(
                newPassword, salt, _options.EncryptionKeyDerivationIterations);
            byte[]? wrapped = null;
            try
            {
                wrapped = AesGcmEncryption.WrapKey(kek, _dek);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(kek);
            }

            SetHeaderBytes(ref _header, ScdbFileHeader.KDF_SALT_OFFSET, salt);
            SetHeaderBytes(ref _header, ScdbFileHeader.WRAPPED_DEK_OFFSET, wrapped);
            _header.KdfIterations = (uint)_options.EncryptionKeyDerivationIterations;
            _header.KdfAlgorithm = ScdbFileHeader.KDF_ALGORITHM_PBKDF2_SHA256;
            _header.KeyMaterialPresent = ScdbFileHeader.KEY_MATERIAL_WRAPPED_DEK;
            _header.EncryptionMode = ScdbFileHeader.ENCRYPTION_MODE_FULL;
            _header.EncryptionKeyId = checked((ushort)(_header.EncryptionKeyId + 1));
            PersistHeader(_fileStream, ref _header);

            _options.EncryptionPassword = newPassword;

            return new EncryptionRotationResult
            {
                Operation = EncryptionRotationOperation.PasswordChanged,
                KeyId = _header.EncryptionKeyId,
                BlocksReEncrypted = 0,
                Success = true
            };
        }
        catch (Exception ex)
        {
            return EncryptionRotationResult.Failed(EncryptionRotationOperation.PasswordChanged, ex.Message);
        }
        finally
        {
            _ioGate.Release();
        }
    }

    /// <summary>
    /// Re-wraps the data key of a v3 file under a new password (O(1): blocks are untouched; only the bootstrap
    /// password wrap and its AAD-covered metadata change, the data-key id stays stable for the frame AAD).
    /// </summary>
    private EncryptionRotationResult RewrapAgilePassword(string newPassword)
    {
        if (_cryptoBootstrap is null || _dek is null)
        {
            return EncryptionRotationResult.Failed(
                EncryptionRotationOperation.PasswordChanged, "The agile crypto bootstrap is not loaded.");
        }

        var wraps = _cryptoBootstrap.Wraps.ToList();
        var index = wraps.FindIndex(static wrap => wrap.Salt.Length > 0 && wrap.WrappedKey.Length > 0);
        if (index < 0)
        {
            return EncryptionRotationResult.Failed(
                EncryptionRotationOperation.PasswordChanged, "The crypto bootstrap has no password wrap to replace.");
        }

        var kdfSuite = _options.CryptoPolicy?.WriteKdfSuite ?? KdfSuiteId.Pbkdf2Sha256V1;
        var replacement = CryptoEnvelope.CreatePasswordWrap(
            _cryptoBootstrap,
            newPassword,
            kdfSuite,
            _options.EncryptionKeyDerivationIterations,
            _dek,
            wraps[index].Recipient);
        wraps[index] = replacement;
        var updated = _cryptoBootstrap with { Wraps = wraps };
        var bytes = updated.Serialize();
        var previousLength = BinaryPrimitives.ReadUInt32LittleEndian(
            ReadHeaderBytes(_header, ScdbFileHeader.CRYPTO_BOOTSTRAP_LENGTH_FIELD, 4));
        if ((uint)bytes.Length > previousLength)
        {
            return EncryptionRotationResult.Failed(
                EncryptionRotationOperation.PasswordChanged,
                "The new crypto bootstrap no longer fits its reserved area; rotate the key instead.");
        }

        _fileStream.Position = ScdbFileHeader.CRYPTO_BOOTSTRAP_OFFSET;
        _fileStream.Write(bytes);
        if (bytes.Length < previousLength)
        {
            _fileStream.Write(new byte[previousLength - bytes.Length]);
        }

        Span<byte> field = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(field, (uint)bytes.Length);
        SetHeaderBytes(ref _header, ScdbFileHeader.CRYPTO_BOOTSTRAP_LENGTH_FIELD, field);
        Span<byte> checksum = stackalloc byte[CryptoBootstrap.ChecksumSize];
        SHA256.HashData(bytes, checksum);
        SetHeaderBytes(ref _header, ScdbFileHeader.CRYPTO_BOOTSTRAP_CHECKSUM_FIELD, checksum);
        _header.EncryptionKeyId = checked((ushort)(_header.EncryptionKeyId + 1));
        PersistHeader(_fileStream, ref _header);
        _cryptoBootstrap = updated;
        _options.EncryptionPassword = newPassword;
        return new EncryptionRotationResult
        {
            Operation = EncryptionRotationOperation.PasswordChanged,
            KeyId = _header.EncryptionKeyId,
            BlocksReEncrypted = 0,
            Success = true,
        };
    }

    /// <summary>
    /// Rotates the data-encryption-key (full re-key). Re-encrypts every block plus the block
    /// registry, free-space map and WAL under a new DEK by rewriting the whole file to a temp
    /// file and swapping it in (same crash-safe pattern as <see cref="VacuumFullAsync"/>).
    /// Raw-key mode: pass <paramref name="newKey"/> (32 bytes) — open with that key afterwards.
    /// Password mode: pass <paramref name="newPassword"/> — a fresh DEK is generated and wrapped
    /// with the new password — open with that password afterwards.
    /// </summary>
    internal async Task<EncryptionRotationResult> RotateEncryptionKeyAsync(
        byte[]? newKey, string? newPassword, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (!_options.EnableEncryption || _encryption is null)
        {
            return EncryptionRotationResult.Failed(
                EncryptionRotationOperation.KeyRotated,
                "RotateEncryptionKeyAsync requires an encrypted database.");
        }

        var wantsRaw = newKey is not null;
        var wantsPassword = !string.IsNullOrWhiteSpace(newPassword);
        if (wantsRaw == wantsPassword)
        {
            return EncryptionRotationResult.Failed(
                EncryptionRotationOperation.KeyRotated,
                "Provide exactly one of newKey (raw-key mode) or newPassword (password mode).");
        }

        if (wantsRaw && newKey is { Length: not 32 })
        {
            return EncryptionRotationResult.Failed(
                EncryptionRotationOperation.KeyRotated,
                "newKey must be exactly 32 bytes (256 bits).");
        }

        var tempPath = _filePath + ".rekey.tmp.scdb";

        try
        {
            // Create the temp file under the NEW key material.
            var tempOptions = new DatabaseOptions
            {
                StorageMode = StorageMode.SingleFile,
                PageSize = _options.PageSize,
                EnableEncryption = true,
                EncryptionKey = wantsRaw ? newKey : null,
                EncryptionPassword = wantsPassword ? newPassword : null,
                EncryptionKeyDerivationIterations = _options.EncryptionKeyDerivationIterations,
                WalBufferSizePages = _options.WalBufferSizePages,
                EnableMemoryMapping = false,
                CreateImmediately = true,
                CryptoPolicy = _header.IsAgileFormat
                    ? (_options.CryptoPolicy ?? CryptoPolicy.Default)
                        .WithWrite(_cryptoBootstrap?.AeadSuite ?? AeadSuiteId.Aes256GcmV1)
                        .WithFormatV3()
                    : _options.CryptoPolicy,
            };

            var (newDek, blocksReEncrypted) = await ReEncryptToTempFileAsync(tempPath, tempOptions, cancellationToken).ConfigureAwait(false);

            if (newDek is null)
            {
                return EncryptionRotationResult.Failed(
                    EncryptionRotationOperation.KeyRotated,
                    "Failed to resolve the new data-encryption-key.");
            }

            var backupPath = _filePath + ".backup";
            await SwapInRotatedFileAsync(
                tempPath, backupPath, newDek, wantsRaw ? newKey : null, wantsPassword ? newPassword : null)
                .ConfigureAwait(false);

            return new EncryptionRotationResult
            {
                Operation = EncryptionRotationOperation.KeyRotated,
                KeyId = _header.EncryptionKeyId,
                BlocksReEncrypted = blocksReEncrypted,
                Success = true
            };
        }
        catch (Exception ex)
        {
            // Cleanup temp file on error.
            TryDeleteFile(tempPath);
            return EncryptionRotationResult.Failed(EncryptionRotationOperation.KeyRotated, ex.Message);
        }
    }

    /// <summary>
    /// Migrates this file to <paramref name="targetSuite"/> (issue #767, phase P3): every block is re-encrypted
    /// into a temp file under a fresh v3 CryptoBootstrap with the target suite, verified by reopening the temp
    /// file under a target-only policy, then swapped in with the original kept as <c>.backup</c>. The open handle
    /// is reloaded onto the new file, so callers can keep using the same database instance.
    /// </summary>
    internal async Task<CryptoMigrationResult> UpgradeCryptoSuiteAsync(
        AeadSuiteId targetSuite, CryptoMigrationOptions options, CancellationToken cancellationToken = default)
    {
        var currentPolicy = _options.CryptoPolicy ?? CryptoPolicy.Default;
        var targetPolicy = currentPolicy.WithWrite(targetSuite).WithFormatV3();
        try
        {
            targetPolicy.ValidateWrite(targetSuite, _filePath);
        }
        catch (CryptoAgilityException ex)
        {
            return CryptoMigrationResult.Fail(targetSuite, ex.Message);
        }

        if (!_options.EnableEncryption)
        {
            return CryptoMigrationResult.Fail(targetSuite, "Suite migration requires an encrypted database.");
        }

        var tempPath = _filePath + ".migrate.tmp.scdb";
        var backupPath = _filePath + ".backup.scdb";
        try
        {
            TryDeleteFile(tempPath);
            if (options.Backup)
            {
                if (File.Exists(backupPath))
                {
                    File.Delete(backupPath);
                }

                // Back up the on-disk file as opened (validated by the open itself) before touching it.
                File.Copy(_filePath, backupPath, overwrite: true);
            }

            await FlushAsync(cancellationToken).ConfigureAwait(false);
            options.OnCheckpoint?.Invoke("before-copy");
            var tempOptions = new DatabaseOptions
            {
                StorageMode = StorageMode.SingleFile,
                PageSize = _options.PageSize,
                EnableEncryption = true,
                EncryptionKey = _options.EncryptionKey,
                EncryptionPassword = _options.EncryptionPassword,
                EncryptionKeyDerivationIterations = _options.EncryptionKeyDerivationIterations,
                WalBufferSizePages = _options.WalBufferSizePages,
                EnableMemoryMapping = false,
                CreateImmediately = true,
                CryptoPolicy = targetPolicy,
            };
            var (newDek, blocksReEncrypted) = await ReEncryptToTempFileAsync(tempPath, tempOptions, cancellationToken)
                .ConfigureAwait(false);
            if (newDek is null)
            {
                return CryptoMigrationResult.Fail(targetSuite, "Failed to resolve the migrated data-encryption-key.");
            }

            options.OnCheckpoint?.Invoke("after-copy");
            if (options.Verify && !VerifyMigratedFile(tempPath, targetSuite))
            {
                TryDeleteFile(tempPath);
                return CryptoMigrationResult.Fail(targetSuite, "The migrated file did not verify under the target suite.");
            }

            options.OnCheckpoint?.Invoke("after-verify");
            options.OnCheckpoint?.Invoke("before-swap");
            await SwapInRotatedFileAsync(
                tempPath,
                backupPath,
                newDek,
                _options.EncryptionKey,
                _options.EncryptionPassword,
                keepBackup: false).ConfigureAwait(false);
            _options.CryptoPolicy = targetPolicy;
            options.OnCheckpoint?.Invoke("after-swap");
            _ = blocksReEncrypted;
            return CryptoMigrationResult.Ok(targetSuite, options.Backup ? backupPath : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException
            or InvalidOperationException or CryptoAgilityException)
        {
            TryDeleteFile(tempPath);
            return CryptoMigrationResult.Fail(targetSuite, ex.Message);
        }
    }

    private bool VerifyMigratedFile(string tempPath, AeadSuiteId targetSuite)
    {
        var verifyOptions = new DatabaseOptions
        {
            StorageMode = StorageMode.SingleFile,
            PageSize = _options.PageSize,
            EnableEncryption = true,
            EncryptionKey = _options.EncryptionKey is null ? null : [.. _options.EncryptionKey],
            EncryptionPassword = _options.EncryptionPassword,
            EncryptionKeyDerivationIterations = _options.EncryptionKeyDerivationIterations,
            EnableMemoryMapping = false,
            IsReadOnly = true,
            CryptoPolicy = CryptoPolicy.For(targetSuite).WithFormatV3(),
        };
        using var verify = SingleFileStorageProvider.Open(tempPath, verifyOptions);
        return verify.GetCryptoInfo().ActiveAead == targetSuite;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // Ignore - best-effort cleanup.
        }
    }

    private async Task<(byte[]? Key, int BlocksReEncrypted)> ReEncryptToTempFileAsync(
        string tempPath, DatabaseOptions tempOptions, CancellationToken cancellationToken)
    {
        int blocksReEncrypted = 0;
        using var tempProvider = SingleFileStorageProvider.Open(tempPath, tempOptions);

        // Re-encrypt every block under the new DEK.
        foreach (var blockName in _blockRegistry.EnumerateBlockNames()
            .Where(n => n != ScdbFileHeader.FSM_BLOCK_NAME)
            .OrderBy(n => n, StringComparer.Ordinal))
        {
            var blockData = await ReadBlockAsync(blockName, cancellationToken).ConfigureAwait(false);
            if (blockData is not null)
            {
                await tempProvider.WriteBlockAsync(blockName, blockData, cancellationToken).ConfigureAwait(false);
                blocksReEncrypted++;
            }
        }

        await tempProvider.FlushAsync(cancellationToken).ConfigureAwait(false);
        return (tempProvider.GetEncryptionKey(), blocksReEncrypted);
    }

    private async Task SwapInRotatedFileAsync(
        string tempPath, string backupPath, byte[] newDek, byte[]? newKey, string? newPassword, bool keepBackup = true)
    {
        // Swap files (Issue #343 pattern: direct field assignment, no reflection).
        _memoryMappedFile?.Dispose();
        await _fileStream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        _fileStream.Close();

        if (keepBackup)
        {
            if (File.Exists(backupPath))
            {
                File.Delete(backupPath);
            }

            File.Move(_filePath, backupPath);
            File.Move(tempPath, _filePath);
        }
        else
        {
            File.Move(tempPath, _filePath, overwrite: true);
        }

        var newFileStream = new FileStream(
            _filePath,
            FileMode.Open,
            FileAccess.ReadWrite,
            _options.FileShareMode,
            bufferSize: 0,
            FileOptions.RandomAccess);

        MemoryMappedFile? newMmf = null;
        if (_options.EnableMemoryMapping)
        {
            newMmf = MemoryMappedFile.CreateFromFile(
                newFileStream,
                mapName: null,
                capacity: 0,
                MemoryMappedFileAccess.Read,
                HandleInheritability.None,
                leaveOpen: true);
        }

        SwapFileStream(newFileStream, newMmf);
        _header = LoadHeader(newFileStream);
        _cryptoBootstrap = _header.IsAgileFormat ? LoadAgileBootstrap(newFileStream, _header) : null;

        _encryption?.Dispose();
        _encryption = CreateContentCipher(_header, newDek, _cryptoBootstrap);
        _dek = newDek;

        // Update options so later opens/vacuum use the new key material.
        _options.EncryptionKey = newKey;
        _options.EncryptionPassword = newPassword;

        // Drop cached ciphertext checksums; reload metadata subsystems from the new file.
        _blockCache.Clear();
        ReloadSubsystems();
    }

    /// <summary>
    /// Reloads the in-memory block registry, free-space map and WAL from the (new) file header
    /// after a full VACUUM or key-rotation file swap, so in-memory offsets match the new file.
    /// Both offset caches are cleared too, otherwise reads would use stale pre-swap offsets.
    /// </summary>
    private void ReloadSubsystems()
    {
        _blockCache.Clear();
        _metadataCache.Clear();
        _blockRegistry.Reload(_header.RegistryRootOffset, _header.RegistryRootLength);
        var reloadedFsmEntry = _blockRegistry.TryGetBlock(ScdbFileHeader.FSM_BLOCK_NAME, out var rfe)
            ? rfe
            : default;
        _freeSpaceManager.Reload(reloadedFsmEntry.Offset, reloadedFsmEntry.Length);
        _walManager.Reload(_header.WalOffset, _header.WalLength);
    }

}

/// <summary>
/// ✅ C# 15: Stream wrapper for block access with offset and length bounds.
/// Provides filesystem-like read/write operations for a specific block region.
/// </summary>
internal sealed class BlockStream : Stream
{
    /// <summary>Writes a byte range of the database file — the provider's <c>WriteRangeLocked</c>, so a transaction's
    /// undo log sees this stream's writes as well (issue #930).</summary>
    /// <param name="position">The file offset to write at.</param>
    /// <param name="data">The bytes to write.</param>
    internal delegate void RangeWriter(long position, ReadOnlySpan<byte> data);

    private readonly FileStream _baseStream;
    private readonly long _startOffset;
    private readonly long _length;
    private readonly FileAccess _access;
    private readonly Action? _onClosed;
    private readonly Lock? _sync;
    private readonly RangeWriter? _writeRange;
    private long _position;
    private bool _closed;

    public BlockStream(
        FileStream baseStream,
        ulong startOffset,
        ulong length,
        FileAccess access,
        Action? onClosed = null,
        Lock? sync = null,
        RangeWriter? writeRange = null)
    {
        _baseStream = baseStream;
        _startOffset = (long)startOffset;
        _length = (long)length;
        _access = access;
        _onClosed = onClosed;
        _sync = sync;
        _writeRange = writeRange;
        _position = 0;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_closed)
        {
            _closed = true;
            _onClosed?.Invoke();
        }

        base.Dispose(disposing);
    }

    public override bool CanRead => _access.HasFlag(FileAccess.Read);
    public override bool CanWrite => _access.HasFlag(FileAccess.Write);
    public override bool CanSeek => true;
    public override long Length => _length;

    public override long Position
    {
        get => _position;
        set => _position = Math.Max(0, Math.Min(value, _length));
    }

    public override void Flush()
    {
        if (_sync is not null)
        {
            lock (_sync)
            {
                _baseStream.Flush();
            }

            return;
        }

        _baseStream.Flush();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var remaining = _length - _position;
        var toRead = (int)Math.Min(count, remaining);

        // Issue #905: the base stream's position is shared, so the move + read takes the same lock every other
        // file-stream user takes; a concurrent write can no longer interleave into this read's range.
        int bytesRead;
        if (_sync is not null)
        {
            lock (_sync)
            {
                _baseStream.Position = _startOffset + _position;
                bytesRead = _baseStream.Read(buffer, offset, toRead);
            }
        }
        else
        {
            _baseStream.Position = _startOffset + _position;
            bytesRead = _baseStream.Read(buffer, offset, toRead);
        }

        _position += bytesRead;

        return bytesRead;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (_position + count > _length)
        {
            throw new InvalidOperationException("Write exceeds block boundary");
        }

        // Issue #905: the stream's writes take the write-batch lock, so a concurrent writer can no longer
        // interleave into — or move the stream position across — this stream's byte range.
        if (_sync is not null)
        {
            lock (_sync)
            {
                WriteRange(buffer, offset, count);
            }
        }
        else
        {
            WriteRange(buffer, offset, count);
        }

        _position += count;
    }

    /// <summary>Writes one range of the stream's bytes, through the transaction's range writer when there is one.</summary>
    /// <param name="buffer">The caller's buffer.</param>
    /// <param name="offset">Offset into <paramref name="buffer"/>.</param>
    /// <param name="count">Bytes to write.</param>
    private void WriteRange(byte[] buffer, int offset, int count)
    {
        long position = _startOffset + _position;
        if (_writeRange is not null)
        {
            _writeRange(position, buffer.AsSpan(offset, count));
            return;
        }

        _baseStream.Position = position;
        _baseStream.Write(buffer, offset, count);
    }

    public override void SetLength(long value)
    {
        throw new NotSupportedException("Cannot resize block stream");
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        var newPos = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };

        Position = newPos;
        return _position;
    }
}
