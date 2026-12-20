// <copyright file="ScdbStructures.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Storage.Scdb;

using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

/// <summary>
/// SCDB file header structure (512 bytes, fixed size).
/// Uses C# 15 struct for zero-allocation parsing.
/// All offsets are 64-bit for files greater than 4GB.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct ScdbFileHeader
{
    // === Core Identification (16 bytes) ===
    
    /// <summary>Magic number for SCDB format validation: "SCDB\x10\x00\x00\x00"</summary>
    public ulong Magic;           // 0x0000: Magic + version embedded
    
    /// <summary>Format version number (1 for this version)</summary>
    public ushort FormatVersion;  // 0x0008: Format version
    
    /// <summary>Page size in bytes (default: 4096)</summary>
    public ushort PageSize;       // 0x000A: Page size
    
    /// <summary>Header size in bytes (always 512)</summary>
    public uint HeaderSize;       // 0x000C: Header size

    // === Encryption & Compression (16 bytes) ===
    
    /// <summary>
    /// Encryption mode: 0=None, 1=AES-256-GCM block-data only (legacy #341),
    /// 2=AES-256-GCM full at-rest (block data + block registry + FSM + WAL).
    /// </summary>
    public byte EncryptionMode;   // 0x0010: Encryption mode
    
    /// <summary>Compression mode: 0=None (always 0 for .scdb)</summary>
    public byte CompressionMode;  // 0x0011: Compression (unused)
    
    /// <summary>Key id / rotation counter (incremented on every password/key rotation)</summary>
    public ushort EncryptionKeyId;// 0x0012: Key id / rotation counter
    
    /// <summary>AES-GCM nonce (12 bytes) if encrypted</summary>
    public unsafe fixed byte Nonce[12];  // 0x0014: Nonce

    // === Block Offsets (64 bytes) ===
    
    /// <summary>Offset to the root block-registry chunk (dynamic metadata layout, format v2).</summary>
    public ulong RegistryRootOffset;  // 0x0020: Root registry chunk offset
    
    /// <summary>Size of the root block-registry chunk in bytes.</summary>
    public ulong RegistryRootLength;  // 0x0028: Root registry chunk size
    
    /// <summary>Reserved (previously FsmOffset in format v1).</summary>
    public ulong ReservedRegion0;     // 0x0030: Reserved
    
    /// <summary>Reserved (previously FsmLength in format v1).</summary>
    public ulong ReservedRegion1;     // 0x0038: Reserved
    
    /// <summary>Offset to Write-Ahead Log (WAL)</summary>
    public ulong WalOffset;            // 0x0040: WAL offset
    
    /// <summary>Size of WAL in bytes</summary>
    public ulong WalLength;            // 0x0048: WAL size
    
    /// <summary>Offset to table directory</summary>
    public ulong TableDirOffset;       // 0x0050: Table directory offset
    
    /// <summary>Size of table directory in bytes</summary>
    public ulong TableDirLength;       // 0x0058: Table directory size

    // === Transaction State (32 bytes) ===
    
    /// <summary>Last committed transaction ID</summary>
    public ulong LastTransactionId;    // 0x0060: Last committed txn ID
    
    /// <summary>Last checkpoint Log Sequence Number</summary>
    public ulong LastCheckpointLsn;    // 0x0068: Last checkpoint LSN
    
    /// <summary>Total file size in bytes</summary>
    public ulong FileSize;             // 0x0070: Total file size
    
    /// <summary>Number of allocated pages</summary>
    public ulong AllocatedPages;       // 0x0078: Allocated page count

    // === Integrity (32 bytes) ===
    
    /// <summary>SHA-256 checksum of entire file (excluding this field)</summary>
    public unsafe fixed byte FileChecksum[32];// 0x0080: File checksum

    // === Statistics (32 bytes) ===
    
    /// <summary>Total number of records across all tables</summary>
    public ulong TotalRecords;         // 0x00A0: Total record count
    
    /// <summary>Total number of deleted records (candidates for VACUUM)</summary>
    public ulong TotalDeletes;         // 0x00A8: Deleted record count
    
    /// <summary>Unix timestamp (microseconds) of last VACUUM operation</summary>
    public ulong LastVacuumTime;       // 0x00B0: Last VACUUM timestamp
    
    /// <summary>Fragmentation percentage (0-10000 = 0.00% - 100.00%)</summary>
    public ulong FragmentationPercent; // 0x00B8: Fragmentation %

    // === Phase 3.3: Delta-Update Support (8 bytes) ===
    
    /// <summary>
    /// Feature flags: Bit 0 = Delta-updates supported (Phase 3.3)
    /// </summary>
    public ulong FeatureFlags;         // 0x00C0: Feature capability flags
    
    // === Reserved (232 bytes) ===
    
    // === Encryption Key Bundle (99 bytes, plaintext bootstrap) ===
    // Envelope-encryption key material for password-based databases. The wrapped DEK is
    // safe to store in plaintext: it can only be unwrapped with a key derived from the
    // user password + KdfSalt via KdfAlgorithm (PBKDF2-HMAC-SHA256).

    /// <summary>Per-file random salt (32 bytes) for password→KEK derivation.</summary>
    public unsafe fixed byte KdfSalt[32];       // 0x00C8: KDF salt

    /// <summary>Wrapped data-encryption-key: [nonce(12)][cipher(32)][tag(16)].</summary>
    public unsafe fixed byte WrappedDek[60];    // 0x00E8: Wrapped DEK

    /// <summary>PBKDF2 iteration count used for password→KEK derivation.</summary>
    public uint KdfIterations;                  // 0x0124: KDF iterations

    /// <summary>KDF algorithm: 0=None(raw key), 1=PBKDF2-HMAC-SHA256.</summary>
    public byte KdfAlgorithm;                   // 0x0128: KDF algorithm

    /// <summary>Key material mode: 0=raw EncryptionKey, 1=password-derived wrapped DEK.</summary>
    public byte KeyMaterialPresent;             // 0x0129: Key material mode

    // === Reserved (134 bytes) ===

    /// <summary>Reserved for future extensions</summary>
    public unsafe fixed byte Reserved[134];     // 0x012A: Reserved space

    // Total: 512 bytes (0x200)

    /// <summary>Magic number constant: "SCDB\x10\x00\x00\x00"</summary>
    public const ulong MAGIC = 0x0000_0010_4244_4353;
    
    /// <summary>Current format version (2 = dynamic metadata layout, issue #345)</summary>
    public const ushort CURRENT_VERSION = 2;

    /// <summary>Agile crypto format version (3, issue #767): encrypted files carry a CryptoBootstrap record.</summary>
    public const ushort FORMAT_VERSION_AGILE = 3;
    
    /// <summary>Header size in bytes</summary>
    public const uint HEADER_SIZE = 512;

    /// <summary>
    /// Size of the struct itself, which is smaller than the <see cref="HEADER_SIZE"/>-byte block on disk — the
    /// difference is padding. Kept next to the fields so a new field cannot silently make the struct larger than
    /// the block <see cref="WriteTo"/> writes.
    /// </summary>
    public static readonly int SIZE_IN_BYTES = Unsafe.SizeOf<ScdbFileHeader>();

    /// <summary>Reserved block name for the Free Space Map in the dynamic-metadata layout (issue #345).</summary>
    public const string FSM_BLOCK_NAME = "sys:fsm";
    
    /// <summary>Default page size (4KB)</summary>
    public const ushort DEFAULT_PAGE_SIZE = 4096;
    
    /// <summary>Feature flag: Delta-update support enabled (Phase 3.3)</summary>
    public const ulong FEATURE_DELTA_UPDATES = 0x0000_0000_0000_0001;

    /// <summary>Feature flag: the file carries an agile CryptoBootstrap record (format v3, issue #767).</summary>
    public const ulong FEATURE_CRYPTO_BOOTSTRAP = 0x0000_0000_0000_0008;

    /// <summary>Byte offset of the CryptoBootstrap record in a v3 file (immediately after the 512-byte header).</summary>
    public const uint CRYPTO_BOOTSTRAP_OFFSET = HEADER_SIZE;

    /// <summary>Header field offset: u32 offset of the CryptoBootstrap record (first reserved byte).</summary>
    public const int CRYPTO_BOOTSTRAP_OFFSET_FIELD = 0x012A;

    /// <summary>Header field offset: u32 length of the CryptoBootstrap record in bytes.</summary>
    public const int CRYPTO_BOOTSTRAP_LENGTH_FIELD = 0x012E;

    /// <summary>Header field offset: 32-byte SHA-256 checksum of the serialized CryptoBootstrap record.</summary>
    public const int CRYPTO_BOOTSTRAP_CHECKSUM_FIELD = 0x0132;

    /// <summary>
    /// Feature flag: the database stores ULIDs in the ULID-spec-compliant encoding (1.9.5).
    /// New files are created with this flag; files created before 1.9.5 lack it and may contain
    /// legacy-encoded ULIDs that should be migrated with <c>Database.MigrateLegacyUlids()</c>.
    /// </summary>
    public const ulong FEATURE_ULID_SPEC = 0x0000_0000_0000_0002;

    /// <summary>
    /// Dynamic-metadata feature flag (format v2): the Free Space Map and Block Registry are
    /// managed as growable named blocks instead of fixed-offset header regions (issue #345).
    /// </summary>
    public const ulong FEATURE_DYNAMIC_METADATA = 0x0000_0000_0000_0004;

    /// <summary>Encryption mode: no encryption.</summary>
    public const byte ENCRYPTION_MODE_NONE = 0;

    /// <summary>Encryption mode: AES-256-GCM over block data only (legacy issue #341).</summary>
    public const byte ENCRYPTION_MODE_BLOCK_DATA = 1;

    /// <summary>
    /// Encryption mode: AES-256-GCM over block data AND metadata regions
    /// (block registry, free-space map and WAL). Closes the metadata-leakage gap.
    /// </summary>
    public const byte ENCRYPTION_MODE_FULL = 2;

    /// <summary>
    /// Encryption mode: agile crypto bootstrap (issue #767, format v3). The active AEAD suite, key id and wraps
    /// live in the CryptoBootstrap record referenced from the header; frames are authenticated with AAD.
    /// </summary>
    public const byte ENCRYPTION_MODE_AGILE = 3;

    /// <summary>KDF algorithm: raw caller-supplied key (no derivation).</summary>
    public const byte KDF_ALGORITHM_NONE = 0;

    /// <summary>KDF algorithm: PBKDF2-HMAC-SHA256.</summary>
    public const byte KDF_ALGORITHM_PBKDF2_SHA256 = 1;

    /// <summary>Key material mode: caller supplies the raw 32-byte encryption key.</summary>
    public const byte KEY_MATERIAL_RAW = 0;

    /// <summary>Key material mode: a wrapped data-encryption-key stored in the header.</summary>
    public const byte KEY_MATERIAL_WRAPPED_DEK = 1;

    /// <summary>Default salt size in bytes for password → KEK derivation.</summary>
    public const int KDF_SALT_SIZE = 32;

    /// <summary>Size in bytes of a wrapped DEK: [nonce(12)][cipher(32)][tag(16)].</summary>
    public const int WRAPPED_DEK_SIZE = 60;

    /// <summary>Byte offset of <see cref="KdfSalt"/> within the 512-byte header.</summary>
    public const int KDF_SALT_OFFSET = 0x00C8;

    /// <summary>Byte offset of <see cref="WrappedDek"/> within the 512-byte header.</summary>
    public const int WRAPPED_DEK_OFFSET = 0x00E8;

    /// <summary>
    /// Validates the header magic and version. Accepts format v1 (legacy fixed-offset layout,
    /// migrated on open) and the current format v2 (dynamic metadata layout).
    /// </summary>
    public readonly bool IsValid => Magic == MAGIC && (FormatVersion == 1 || FormatVersion == CURRENT_VERSION ||
        FormatVersion == FORMAT_VERSION_AGILE);

    /// <summary>True when the file uses the agile crypto format (v3, issue #767).</summary>
    public readonly bool IsAgileFormat => FormatVersion == FORMAT_VERSION_AGILE;

    /// <summary>True when the file carries an agile CryptoBootstrap record.</summary>
    public readonly bool SupportsCryptoBootstrap =>
        IsAgileFormat && (FeatureFlags & FEATURE_CRYPTO_BOOTSTRAP) != 0;

    /// <summary>
    /// True when the file uses the dynamic-metadata layout (format v2): FSM + Block Registry
    /// are growable named blocks instead of fixed-offset header regions (issue #345).
    /// </summary>
    public readonly bool IsDynamicMetadataFormat => FormatVersion >= 2;

    /// <summary>
    /// Checks if delta-update feature is enabled (Phase 3.3 optimization).
    /// </summary>
    public readonly bool SupportsDeltaUpdates => (FeatureFlags & FEATURE_DELTA_UPDATES) != 0;

    /// <summary>
    /// Checks if the database stores ULIDs in the ULID-spec-compliant encoding (1.9.5+).
    /// </summary>
    public readonly bool SupportsSpecUlids => (FeatureFlags & FEATURE_ULID_SPEC) != 0;

    /// <summary>
    /// Zero-allocation parser from ReadOnlySpan using MemoryMarshal.
    /// </summary>
    /// <param name="data">Input data span</param>
    /// <returns>Parsed header structure</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe ScdbFileHeader Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < HEADER_SIZE)
            throw new InvalidDataException($"Header too small: {data.Length} < {HEADER_SIZE}");

        fixed (byte* ptr = data)
        {
            return *(ScdbFileHeader*)ptr;
        }
    }

    /// <summary>
    /// Creates a new default header for file initialization.
    /// </summary>
    /// <param name="pageSize">Page size in bytes</param>
    /// <returns>Initialized header</returns>
    public static ScdbFileHeader CreateDefault(ushort pageSize = DEFAULT_PAGE_SIZE)
    {
        return new ScdbFileHeader
        {
            Magic = MAGIC,
            FormatVersion = CURRENT_VERSION,
            PageSize = pageSize,
            HeaderSize = HEADER_SIZE,
            EncryptionMode = 0,
            CompressionMode = 0,
            EncryptionKeyId = 0,
            RegistryRootOffset = 0,
            RegistryRootLength = 0,
            ReservedRegion0 = 0,
            ReservedRegion1 = 0,
            WalOffset = 0,
            WalLength = 0,
            TableDirOffset = 0,
            TableDirLength = 0,
            LastTransactionId = 0,
            LastCheckpointLsn = 0,
            FileSize = HEADER_SIZE,
            AllocatedPages = 1,
            TotalRecords = 0,
            TotalDeletes = 0,
            LastVacuumTime = 0,
            FragmentationPercent = 0
        };
    }

    /// <summary>
    /// Serializes header to byte buffer for writing.
    /// </summary>
    /// <param name="destination">Destination buffer</param>
    /// <remarks>
    /// The struct is <see cref="SIZE_IN_BYTES"/> bytes while the header block on disk is
    /// <see cref="HEADER_SIZE"/> bytes, so the tail is padding. Copying <c>HEADER_SIZE</c> bytes out of the
    /// struct — which is what this did — read <see cref="HEADER_SIZE"/> − <see cref="SIZE_IN_BYTES"/> bytes past
    /// its end: whatever was on the stack landed in the file, and on a thread-pool continuation the read could
    /// cross an unmapped page and abort the process with <c>AccessViolationException</c> (seen in the coverage
    /// job, 2026-12-09). The struct is copied and the padding is zeroed, so the block is deterministic.
    /// </remarks>
    public readonly unsafe void WriteTo(Span<byte> destination)
    {
        if (destination.Length < HEADER_SIZE)
            throw new ArgumentException($"Buffer too small: {destination.Length} < {HEADER_SIZE}");

        var headerBlock = destination[..(int)HEADER_SIZE];
        headerBlock.Clear();

        fixed (byte* destPtr = headerBlock)
        fixed (ScdbFileHeader* srcPtr = &this)
        {
            Buffer.MemoryCopy(srcPtr, destPtr, HEADER_SIZE, SIZE_IN_BYTES);
        }
    }
}

/// <summary>
/// Registry chunk header (64 bytes).
/// The Block Registry in the dynamic-metadata layout (format v2) is a growable chain of
/// page-aligned chunks: <c>[RegistryChunkHeader][BlockEntry * EntryCount]</c>. The header's
/// <see cref="ScdbFileHeader.RegistryRootOffset"/> points to the first chunk; each chunk links
/// to the next via <see cref="NextChunkOffset"/>/<see cref="NextChunkLength"/> (issue #345).
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct RegistryChunkHeader
{
    /// <summary>Magic number "BRGC" (0x43475242)</summary>
    public uint Magic;                 // 0x00: Magic

    /// <summary>Chunk version</summary>
    public uint Version;               // 0x04: Version

    /// <summary>Number of block entries in this chunk</summary>
    public ulong EntryCount;           // 0x08: Entry count

    /// <summary>Byte offset of the next chunk (0 = none)</summary>
    public ulong NextChunkOffset;      // 0x10: Next chunk offset

    /// <summary>Byte length of the next chunk (0 = none)</summary>
    public ulong NextChunkLength;      // 0x18: Next chunk length

    /// <summary>Reserved for future use</summary>
    public unsafe fixed byte Reserved[32]; // 0x20: Reserved

    /// <summary>Magic number constant "BRGC"</summary>
    public const uint MAGIC = 0x4347_5242;

    /// <summary>Current chunk version</summary>
    public const uint CURRENT_VERSION = 1;

    /// <summary>Structure size in bytes</summary>
    public const int SIZE = 64;

    /// <summary>
    /// Validates the chunk header.
    /// </summary>
    public readonly bool IsValid => Magic == MAGIC && Version == CURRENT_VERSION;

    /// <summary>
    /// Parses a chunk header from a byte span.
    /// </summary>
    /// <param name="data">Input data span</param>
    /// <returns>Parsed chunk header</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static RegistryChunkHeader Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < SIZE)
            throw new InvalidDataException($"Registry chunk header too small: {data.Length} < {SIZE}");

        return MemoryMarshal.Read<RegistryChunkHeader>(data);
    }
}

/// <summary>
/// Block registry header (64 bytes).
/// Describes the structure of the block index.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct BlockRegistryHeader
{
    /// <summary>Magic number: "BREG" (0x47455242)</summary>
    public uint Magic;            // 0x00: Magic
    
    /// <summary>Registry version number</summary>
    public uint Version;          // 0x04: Version
    
    /// <summary>Number of block entries</summary>
    public ulong BlockCount;      // 0x08: Block count
    
    /// <summary>Total size of registry including header</summary>
    public ulong TotalSize;       // 0x10: Total size
    
    /// <summary>Last modification time (Unix microseconds)</summary>
    public ulong LastModified;    // 0x18: Last modified timestamp
    
    /// <summary>Reserved for future use</summary>
    public unsafe fixed byte Reserved[32]; // 0x20: Reserved

    /// <summary>Magic number constant "BREG"</summary>
    public const uint MAGIC = 0x4745_5242;
    
    /// <summary>Current registry version</summary>
    public const uint CURRENT_VERSION = 1;
    
    /// <summary>Structure size in bytes</summary>
    public const int SIZE = 64;

    /// <summary>
    /// Validates the registry header.
    /// </summary>
    public readonly bool IsValid => Magic == MAGIC && Version == CURRENT_VERSION;

    /// <summary>
    /// Parses registry header from byte span.
    /// </summary>
    /// <param name="data">Input data span</param>
    /// <returns>Parsed registry header</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static BlockRegistryHeader Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < SIZE)
            throw new InvalidDataException($"Registry header too small: {data.Length} < {SIZE}");

        return MemoryMarshal.Read<BlockRegistryHeader>(data);
    }
}

/// <summary>
/// Block entry (96 bytes per entry).
/// Describes a single data block in the file.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct BlockEntry
{
    // === Identification (36 bytes) ===
    
    /// <summary>
    /// Block name (UTF-8, null-terminated, max 31 chars + null).
    /// Format: "namespace:identifier:subtype"
    /// Examples: "table:users:data", "table:users:index:pk"
    /// </summary>
    public unsafe fixed byte Name[32];   // 0x00: Block name
    
    /// <summary>Block type enum (see BlockType)</summary>
    public uint BlockType;        // 0x20: Block type

    // === Location (16 bytes) ===
    
    /// <summary>Byte offset in file (page-aligned)</summary>
    public ulong Offset;          // 0x24: File offset
    
    /// <summary>Length in bytes (multiple of page size)</summary>
    public ulong Length;          // 0x2C: Block length

    // === Integrity (36 bytes) ===
    
    /// <summary>SHA-256 checksum of block data</summary>
    public unsafe fixed byte Checksum[32]; // 0x34: Checksum
    
    /// <summary>Block flags (see BlockFlags enum)</summary>
    public uint Flags;            // 0x54: Flags

    // === Reserved (8 bytes) ===
    
    /// <summary>Reserved for future use</summary>
    public ulong Reserved;        // 0x58: Reserved

    /// <summary>Structure size in bytes (32 Name + 4 BlockType + 8 Offset + 8 Length + 32 Checksum + 4 Flags + 8 Reserved = 96)</summary>
    public const int SIZE = 96;
    
    /// <summary>Maximum name length (excluding null terminator)</summary>
    public const int MAX_NAME_LENGTH = 31;

    /// <summary>
    /// Gets the block name as a string using zero-allocation UTF-8 decoding.
    /// </summary>
    /// <returns>Block name string</returns>
    public unsafe string GetName()
    {
        fixed (byte* ptr = Name)
        {
            var span = new ReadOnlySpan<byte>(ptr, 32);
            var nullIndex = span.IndexOf((byte)0);
            if (nullIndex >= 0)
                span = span[..nullIndex];
            
            return System.Text.Encoding.UTF8.GetString(span);
        }
    }

    /// <summary>
    /// Creates a new BlockEntry with the specified name using zero-allocation UTF-8 encoding.
    /// </summary>
    /// <param name="name">Block name to set</param>
    /// <param name="template">Template entry to copy from</param>
    /// <returns>New entry with name set</returns>
    public static unsafe BlockEntry WithName(string name, BlockEntry template)
    {
        if (name.Length > MAX_NAME_LENGTH)
            throw new ArgumentException($"Block name too long: {name.Length} > {MAX_NAME_LENGTH}");

        var result = template;
        var nameBytes = System.Text.Encoding.UTF8.GetBytes(name);
        
        var nameSpan = new Span<byte>(result.Name, 32);
        nameSpan.Clear();
        nameBytes.CopyTo(nameSpan);

        return result;
    }

    /// <summary>
    /// Validates the block checksum using SHA256.
    /// </summary>
    /// <param name="blockData">Block data to validate</param>
    /// <returns>True if checksum matches</returns>
    public unsafe bool ValidateChecksum(ReadOnlySpan<byte> blockData)
    {
        var computedHash = SHA256.HashData(blockData);
        
        fixed (byte* checksumPtr = Checksum)
        {
            var storedHash = new ReadOnlySpan<byte>(checksumPtr, 32);
            return storedHash.SequenceEqual(computedHash);
        }
    }

    /// <summary>
    /// Parses block entry from byte span.
    /// </summary>
    /// <param name="data">Input data span</param>
    /// <returns>Parsed block entry</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static BlockEntry Parse(ReadOnlySpan<byte> data)
    {
        if (data.Length < SIZE)
            throw new InvalidDataException($"Block entry too small: {data.Length} < {SIZE}");

        return MemoryMarshal.Read<BlockEntry>(data);
    }
}

/// <summary>
/// Block types for namespacing.
/// </summary>
public enum BlockType : uint
{
    /// <summary>Unknown block type</summary>
    Unknown = 0,
    
    /// <summary>Table data block (table:*:data)</summary>
    TableData = 1,
    
    /// <summary>Index data block (table:*:index:*)</summary>
    IndexData = 2,
    
    /// <summary>Table metadata block (table:*:meta)</summary>
    TableMeta = 3,
    
    /// <summary>Free Space Map (sys:fsm)</summary>
    FreeSpaceMap = 4,
    
    /// <summary>Write-Ahead Log (sys:wal)</summary>
    WriteAheadLog = 5,
    
    /// <summary>Table directory (sys:tabledir)</summary>
    TableDirectory = 6,
    
    /// <summary>BLOB data (blob:*)</summary>
    BlobData = 7,
    
    /// <summary>Temporary data (temp:*)</summary>
    TemporaryData = 8
}

/// <summary>
/// Block state flags.
/// Note: Named BlockState to avoid S2344 warning about Flags suffix.
/// </summary>
[Flags]
#pragma warning disable S2344 // Enumeration type names should not have "Flags" or "Enum" suffixes - intentional for [Flags] enum
public enum BlockFlags : uint
#pragma warning restore S2344
{
    /// <summary>No flags set</summary>
    None = 0,
    
    /// <summary>Block has uncommitted changes</summary>
    Dirty = 1 << 0,
    
    /// <summary>Block is compressed (see <c>ScdbFileHeader.CompressionMode</c> for the algorithm)</summary>
    Compressed = 1 << 1,
    
    /// <summary>Block is encrypted with AES-256-GCM</summary>
    Encrypted = 1 << 2,
    
    /// <summary>Block marked for deletion (VACUUM target)</summary>
    Deleted = 1 << 3,
    
    /// <summary>Block is read-only (system blocks)</summary>
    Immutable = 1 << 4,
    
    /// <summary>Block has sparse allocation (holes)</summary>
    Sparse = 1 << 5
}

/// <summary>
/// Free Space Map header (64 bytes).
/// Provides O(1) page allocation via two-level bitmap.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct FreeSpaceMapHeader
{
    /// <summary>Magic number: "FSM\0" (0x004D5346)</summary>
    public uint Magic;            // 0x00: Magic
    
    /// <summary>FSM version</summary>
    public uint Version;          // 0x04: Version
    
    /// <summary>Total pages in file</summary>
    public ulong TotalPages;      // 0x08: Total pages
    
    /// <summary>Number of free pages</summary>
    public ulong FreePages;       // 0x10: Free pages
    
    /// <summary>Largest contiguous free extent (pages)</summary>
    public ulong LargestExtent;   // 0x18: Largest extent
    
    /// <summary>Offset to L1 bitmap (relative to FSM start)</summary>
    public uint BitmapOffset;     // 0x20: L1 bitmap offset
    
    /// <summary>Offset to L2 extent map (relative to FSM start)</summary>
    public uint ExtentMapOffset;  // 0x24: L2 extent map offset
    
    /// <summary>Reserved for future use</summary>
    public unsafe fixed byte Reserved[24]; // 0x28: Reserved

    /// <summary>Magic number constant "FSM\0"</summary>
    public const uint MAGIC = 0x004D_5346;
    
    /// <summary>Current FSM version</summary>
    public const uint CURRENT_VERSION = 1;
    
    /// <summary>Structure size in bytes</summary>
    public const int SIZE = 64;

    /// <summary>
    /// Validates the FSM header.
    /// </summary>
    public readonly bool IsValid => Magic == MAGIC && Version == CURRENT_VERSION;
}

/// <summary>
/// Free extent descriptor (16 bytes).
/// Used in L2 extent map for large allocations.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public readonly struct FreeExtent
{
    /// <summary>Starting page number</summary>
    public readonly ulong StartPage;       // 0x00: Start page
    
    /// <summary>Length in pages</summary>
    public readonly ulong Length;          // 0x08: Extent length

    /// <summary>Structure size in bytes</summary>
    public const int SIZE = 16;

    /// <summary>
    /// Initializes a new instance of FreeExtent.
    /// </summary>
    /// <param name="startPage">Starting page number</param>
    /// <param name="length">Length in pages</param>
    public FreeExtent(ulong startPage, ulong length)
    {
        StartPage = startPage;
        Length = length;
    }

    /// <summary>
    /// Checks if this extent can fit the requested number of pages.
    /// </summary>
    /// <param name="requestedPages">Number of pages requested</param>
    /// <returns>True if extent is large enough</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool CanFit(ulong requestedPages) => Length >= requestedPages;
}

/// <summary>
/// Write-Ahead Log header (64 bytes).
/// Manages circular buffer of WAL entries for crash recovery.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct WalHeader
{
    /// <summary>Magic number: "WAL\0" (0x004C4157)</summary>
    public uint Magic;            // 0x00: Magic
    
    /// <summary>WAL version</summary>
    public uint Version;          // 0x04: Version
    
    /// <summary>Current Log Sequence Number</summary>
    public ulong CurrentLsn;      // 0x08: Current LSN
    
    /// <summary>LSN of last checkpoint</summary>
    public ulong LastCheckpoint;  // 0x10: Last checkpoint
    
    /// <summary>Size of each WAL entry (default: 4096)</summary>
    public uint EntrySize;        // 0x18: Entry size
    
    /// <summary>Maximum entries in circular buffer</summary>
    public uint MaxEntries;       // 0x1C: Max entries
    
    /// <summary>Offset to oldest entry</summary>
    public ulong HeadOffset;      // 0x20: Head offset
    
    /// <summary>Offset to newest entry</summary>
    public ulong TailOffset;      // 0x28: Tail offset
    
    /// <summary>Reserved for future use</summary>
    public unsafe fixed byte Reserved[16]; // 0x30: Reserved

    /// <summary>Magic number constant "WAL\0"</summary>
    public const uint MAGIC = 0x004C_4157;
    
    /// <summary>Current WAL version</summary>
    public const uint CURRENT_VERSION = 1;
    
    /// <summary>Structure size in bytes</summary>
    public const int SIZE = 64;
    
    /// <summary>Default entry size (one page)</summary>
    public const uint DEFAULT_ENTRY_SIZE = 4096;

    /// <summary>
    /// Validates the WAL header.
    /// </summary>
    public readonly bool IsValid => Magic == MAGIC && Version == CURRENT_VERSION;
}

/// <summary>
/// Write-Ahead Log entry (4096 bytes = 1 page).
/// Contains transaction operation for crash recovery.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct WalEntry
{
    /// <summary>Log sequence number</summary>
    public ulong Lsn;             // 0x00: LSN
    
    /// <summary>Transaction ID</summary>
    public ulong TransactionId;   // 0x08: Transaction ID
    
    /// <summary>Timestamp (Unix microseconds)</summary>
    public ulong Timestamp;       // 0x10: Timestamp
    
    /// <summary>Operation type (see WalOperation)</summary>
    public ushort Operation;      // 0x18: Operation
    
    /// <summary>Block registry index</summary>
    public ushort BlockIndex;     // 0x1A: Block index
    
    /// <summary>Page ID within block</summary>
    public ulong PageId;          // 0x1C: Page ID
    
    /// <summary>Length of data payload</summary>
    public ushort DataLength;     // 0x24: Data length
    
    /// <summary>SHA-256 checksum of entry</summary>
    public unsafe fixed byte Checksum[32]; // 0x26: Checksum
    
    /// <summary>Payload data (before/after images)</summary>
    public unsafe fixed byte Data[4000]; // 0x46: Payload data

    /// <summary>Structure size in bytes</summary>
    public const int SIZE = 4096;
    
    /// <summary>Maximum payload data length</summary>
    public const int MAX_DATA_LENGTH = 4000;

    /// <summary>
    /// Validates entry checksum using SHA256.
    /// </summary>
    /// <returns>True if checksum matches</returns>
    public unsafe bool ValidateChecksum()
    {
        const int headerSize = 38; // Up to checksum field
        var dataSize = DataLength;
        
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        
        // Hash header fields up to checksum
        fixed (WalEntry* entryPtr = &this)
        {
            sha256.AppendData(new ReadOnlySpan<byte>((byte*)entryPtr, headerSize));
        }
        
        // Hash data payload
        fixed (byte* dataPtr = Data)
        {
            sha256.AppendData(new ReadOnlySpan<byte>(dataPtr, dataSize));
        }
        
        var computedHash = sha256.GetHashAndReset();
        
        fixed (byte* checksumPtr = Checksum)
        {
            var storedHash = new ReadOnlySpan<byte>(checksumPtr, 32);
            return storedHash.SequenceEqual(computedHash);
        }
    }
}

/// <summary>
/// WAL operation types.
/// </summary>
public enum WalOperation : ushort
{
    /// <summary>Insert operation</summary>
    Insert = 1,
    
    /// <summary>Update operation</summary>
    Update = 2,
    
    /// <summary>Delete operation</summary>
    Delete = 3,
    
    /// <summary>Checkpoint marker</summary>
    Checkpoint = 4,
    
    /// <summary>Transaction begin</summary>
    TransactionBegin = 5,
    
    /// <summary>Transaction commit</summary>
    TransactionCommit = 6,
    
    /// <summary>Transaction abort</summary>
    TransactionAbort = 7,
    
    /// <summary>Page allocation</summary>
    PageAllocate = 8,
    
    /// <summary>Page free</summary>
    PageFree = 9,
    
    /// <summary>Delta update operation (Phase 3.3)</summary>
    DeltaUpdate = 10
}

/// <summary>
/// Table directory header (64 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct TableDirectoryHeader
{
    /// <summary>Magic number: "TDIR" (0x52494454)</summary>
    public uint Magic;            // 0x00: Magic
    
    /// <summary>Directory version</summary>
    public uint Version;          // 0x04: Version
    
    /// <summary>Number of tables</summary>
    public uint TableCount;       // 0x08: Table count
    
    /// <summary>Reserved for future use</summary>
    public uint Reserved;         // 0x0C: Reserved

    /// <summary>Magic number constant "TDIR"</summary>
    public const uint MAGIC = 0x5249_4454;
    
    /// <summary>Current directory version</summary>
    public const uint CURRENT_VERSION = 1;
    
    /// <summary>Structure size in bytes</summary>
    public const int SIZE = 16;

    /// <summary>
    /// Validates the header magic and version.
    /// </summary>
    public readonly bool IsValid => Magic == MAGIC && Version == CURRENT_VERSION;
}

/// <summary>
/// The 22-byte reserved region of <see cref="TableMetadataEntry"/> (offset 0x92). Declared as an
/// <see cref="InlineArrayAttribute"/> buffer instead of an <c>unsafe fixed</c> one: identical size and
/// identical offsets (both are 1-byte-aligned runs of 22 bytes), but the header needs no unsafe context
/// (Sonar S6640).
/// </summary>
[InlineArray(22)]
public struct TableMetadataEntryReservedRegion
{
    private byte _element0;
}

/// <summary>
/// Table metadata entry (256 bytes).
/// Describes a single table in the database.
/// Extended to include full schema information.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct TableMetadataEntry
{
    /// <summary>Table name (UTF-8, null-terminated, max 63 chars)</summary>
    public unsafe fixed byte TableName[64]; // 0x00: Table name
    
    /// <summary>Table ID (hash of table name)</summary>
    public uint TableId;             // 0x40: Table ID
    
    /// <summary>Offset to data block</summary>
    public ulong DataBlockOffset;    // 0x44: Data block offset
    
    /// <summary>Offset to primary key index block</summary>
    public ulong PrimaryKeyIndexOffset; // 0x4C: PK index block offset
    
    /// <summary>Total record count</summary>
    public ulong RecordCount;        // 0x54: Record count
    
    /// <summary>Number of columns</summary>
    public uint ColumnCount;         // 0x5C: Column count
    
    /// <summary>Primary key column index (-1 if no PK)</summary>
    public int PrimaryKeyIndex;      // 0x60: Primary key column index
    
    /// <summary>Storage mode (0=Columnar, 1=PageBased)</summary>
    public byte StorageMode;         // 0x64: Storage mode
    
    /// <summary>Table flags</summary>
    public byte Flags;               // 0x65: Flags
    
    /// <summary>Number of hash indexes</summary>
    public uint HashIndexCount;      // 0x66: Hash index count
    
    /// <summary>Number of B-tree indexes</summary>
    public uint BTreeIndexCount;     // 0x6A: B-tree index count
    
    /// <summary>Offset to column definitions block</summary>
    public ulong ColumnDefsOffset;   // 0x6E: Column definitions offset
    
    /// <summary>Offset to index definitions block</summary>
    public ulong IndexDefsOffset;    // 0x76: Index definitions offset
    
    /// <summary>Creation timestamp (Unix microseconds)</summary>
    public ulong CreatedTime;        // 0x7E: Creation timestamp
    
    /// <summary>Last modification timestamp</summary>
    public ulong ModifiedTime;       // 0x86: Last modified timestamp
    
    /// <summary>
    /// Inline capacity of the fixed-width record layout (§4b): how many payload bytes a variable-length column may
    /// store in its slot instead of writing them to the overflow arena. <b>Carved out of the entry's reserved area</b>
    /// (4 of the 26 bytes), so <see cref="SIZE"/> and every offset above it are unchanged and a file written before
    /// this field existed reads 0 here — which is exactly the historical layout those records were written with. That
    /// is what keeps this an <b>upgrade-only</b> format change with no version bump: a reopened table decodes with the
    /// capacity it was written with, never with whatever the opening config happens to say.
    /// </summary>
    public int FixedWidthInlineValueBytes;   // 0x8E: §4b inline capacity (was part of Reserved)

    /// <summary>
    /// Reserved for future use, as an <see cref="InlineArrayAttribute"/> region (22 bytes at 0x92). Same
    /// bytes and same offset as the <c>unsafe fixed byte[22]</c> it replaced, so the upgrade-only format
    /// contract above is unchanged; nothing reads or writes the region.
    /// </summary>
    public TableMetadataEntryReservedRegion Reserved;  // 0x92: Reserved

    /// <summary>Structure size in bytes</summary>
    public const int SIZE = 256;
    
    /// <summary>Maximum table name length</summary>
    public const int MAX_TABLE_NAME_LENGTH = 63;
}

/// <summary>
/// Column definition entry (64 bytes).
/// Describes a single column in a table.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct ColumnDefinitionEntry
{
    /// <summary>Column name (UTF-8, null-terminated, max 31 chars)</summary>
    public unsafe fixed byte ColumnName[32]; // 0x00: Column name
    
    /// <summary>Data type (see DataType enum)</summary>
    public uint DataType;           // 0x20: Data type
    
    /// <summary>Column flags (auto, not null, etc.)</summary>
    public uint Flags;              // 0x24: Column flags
    
    /// <summary>Default value length (0 if no default)</summary>
    public uint DefaultValueLength; // 0x28: Default value length
    
    /// <summary>Check constraint length (0 if no check)</summary>
    public uint CheckLength;        // 0x2C: Check constraint length

    /// <summary>Structure size in bytes (fixed part)</summary>
    public const int FIXED_SIZE = 48;
    
    /// <summary>Maximum column name length</summary>
    public const int MAX_COLUMN_NAME_LENGTH = 31;

    /// <summary>
    /// First bit of the packed collation code in <see cref="Flags"/> (bits 8-11). Bits 0-5 are taken by
    /// <see cref="ColumnFlags"/>, so the code lives in the free bits above them.
    /// </summary>
    public const int CollationShift = 8;

    /// <summary>Mask of the packed collation code in <see cref="Flags"/>.</summary>
    public const uint CollationMask = 0xFu << CollationShift;

    /// <summary>
    /// Reads the column's persisted collation. A file written before collation was persisted has zero in
    /// those bits, which decodes to <see cref="CollationType.Binary"/> — the behaviour those files had — so
    /// old files keep working unchanged.
    /// </summary>
    /// <param name="entry">The column entry to read.</param>
    /// <returns>The column's collation (BINARY when the bits are zero).</returns>
    public static CollationType GetCollation(ColumnDefinitionEntry entry) =>
        (CollationType)((entry.Flags & CollationMask) >> CollationShift);

    /// <summary>Writes the column's collation into the free bits 8-11 of <see cref="Flags"/>.</summary>
    /// <param name="entry">The column entry to update.</param>
    /// <param name="collation">The collation to persist.</param>
    public static void SetCollation(ref ColumnDefinitionEntry entry, CollationType collation) =>
        entry.Flags = (entry.Flags & ~CollationMask) | (((uint)collation & 0xF) << CollationShift);

    /// <summary>
    /// The "key modelled" marker (bit 6, free between <see cref="ColumnFlags"/>'s bits 0-5 and the collation
    /// bits 8-11). A writer that understands composite keys sets it on every key column; a file written
    /// before that reads zero, which is how single-file enforcement tells a new, fully modelled key from an
    /// old file whose key columns were never recorded. Old readers ignore it (they test named bits only).
    /// </summary>
    public const uint KeyModelledFlag = 1u << 6;

    /// <summary>True when the column entry was written by a version that modelled the table's key columns.</summary>
    /// <param name="entry">The column entry to test.</param>
    /// <returns>True when the marker is set.</returns>
    public static bool IsKeyModelled(ColumnDefinitionEntry entry) => (entry.Flags & KeyModelledFlag) != 0;

    /// <summary>Sets the "key modelled" marker on a key column.</summary>
    /// <param name="entry">The column entry to update.</param>
    public static void MarkKeyModelled(ref ColumnDefinitionEntry entry) => entry.Flags |= KeyModelledFlag;
}

/// <summary>
/// Index definition entry (128 bytes).
/// Describes a single index on a table.
/// </summary>
[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct IndexDefinitionEntry
{
    /// <summary>Index name (UTF-8, null-terminated, max 63 chars)</summary>
    public unsafe fixed byte IndexName[64]; // 0x00: Index name
    
    /// <summary>Index type (0=Hash, 1=BTree)</summary>
    public uint IndexType;          // 0x40: Index type
    
    /// <summary>Number of columns in index</summary>
    public uint ColumnCount;        // 0x44: Column count
    
    /// <summary>Index flags (unique, etc.)</summary>
    public uint Flags;              // 0x48: Index flags
    
    /// <summary>Offset to index data block</summary>
    public ulong IndexDataOffset;   // 0x4C: Index data offset
    
    /// <summary>Column indexes (up to 16 columns)</summary>
    public unsafe fixed int ColumnIndexes[16]; // 0x54: Column indexes
    
    /// <summary>Reserved for future use</summary>
    public unsafe fixed byte Reserved[16]; // 0x94: Reserved

    /// <summary>Structure size in bytes</summary>
    public const int SIZE = 128;
    
    /// <summary>Maximum index name length</summary>
    public const int MAX_INDEX_NAME_LENGTH = 63;
    
    /// <summary>Maximum columns per index</summary>
    public const int MAX_COLUMNS = 16;
}

/// <summary>
/// Table flags enumeration.
/// </summary>
[Flags]
public enum TableFlags : byte
{
    /// <summary>No flags</summary>
    None = 0,
    
    /// <summary>Table has been modified</summary>
    Dirty = 1 << 0,
    
    /// <summary>Table is temporary</summary>
    Temporary = 1 << 1,
    
    /// <summary>Table is read-only</summary>
    ReadOnly = 1 << 2
}

/// <summary>
/// Column flags enumeration.
/// </summary>
[Flags]
public enum ColumnFlags : uint
{
    /// <summary>No flags</summary>
    None = 0,
    
    /// <summary>Column is auto-increment</summary>
    AutoIncrement = 1 << 0,
    
    /// <summary>Column is NOT NULL</summary>
    NotNull = 1 << 1,
    
    /// <summary>Column is UNIQUE</summary>
    Unique = 1 << 2,
    
    /// <summary>Column is PRIMARY KEY</summary>
    PrimaryKey = 1 << 3,
    
    /// <summary>Column has a default value</summary>
    HasDefault = 1 << 4,
    
    /// <summary>Column has a check constraint</summary>
    HasCheck = 1 << 5
}

/// <summary>
/// Index flags enumeration.
/// </summary>
[Flags]
public enum IndexFlags : uint
{
    /// <summary>No flags</summary>
    None = 0,
    
    /// <summary>Index enforces uniqueness</summary>
    Unique = 1 << 0,
    
    /// <summary>Index is clustered</summary>
    Clustered = 1 << 1,
    
    /// <summary>Index is disabled</summary>
    Disabled = 1 << 2
}
