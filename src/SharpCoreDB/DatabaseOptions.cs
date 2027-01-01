// <copyright file="DatabaseOptions.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB;

/// <summary>
/// Storage mode for database files.
/// </summary>
public enum StorageMode
{
    /// <summary>
    /// Traditional directory-based storage with multiple files (default).
    /// Format: mydb/table1.dat, mydb/table2.pages, etc.
    /// Pros: Backward compatible, proven stable
    /// Cons: Many file handles, slower startup
    /// </summary>
    Directory = 0,

    /// <summary>
    /// Single-file storage with .scdb extension.
    /// Format: mydb.scdb (all data in one file)
    /// Pros: Fast startup, fewer file handles, atomic backups
    /// Cons: Requires migration for existing databases
    /// </summary>
    SingleFile = 1
}

/// <summary>
/// VACUUM operation mode for defragmentation.
/// </summary>
public enum VacuumMode
{
    /// <summary>
    /// Quick cleanup: Truncate WAL, update FSM statistics.
    /// Duration: ~10ms, No blocking
    /// </summary>
    Quick = 0,

    /// <summary>
    /// Incremental cleanup: Compact dirty blocks only.
    /// Duration: ~100ms, Minimal blocking
    /// </summary>
    Incremental = 1,

    /// <summary>
    /// Full cleanup: Rewrite entire file compactly.
    /// Duration: ~10s for 1GB, Exclusive lock required
    /// </summary>
    Full = 2
}

/// <summary>
/// Configuration options for database creation and opening.
/// C# 15: Uses field keyword and primary constructor patterns.
/// </summary>
public sealed class DatabaseOptions
{
    /// <summary>
    /// Gets or sets the storage mode (Directory or SingleFile).
    /// Default: Directory (backward compatible).
    /// </summary>
    public StorageMode StorageMode { get; set; } = StorageMode.Directory;

    /// <summary>
    /// Gets or sets the page size for single-file storage.
    /// Default: 4096 (4KB) for SSD optimization.
    /// Valid values: 512, 1024, 2048, 4096, 8192, 16384, 32768.
    /// </summary>
    public int PageSize { get; set; } = 4096;

    /// <summary>
    /// Gets or sets whether to enable AES-256-GCM encryption for single-file storage.
    /// Default: false (no encryption).
    /// </summary>
    /// <remarks>
    /// A supplied <see cref="EncryptionPassword"/> or <see cref="EncryptionKey"/> now turns this on by itself: a
    /// password that encrypted nothing was the vulnerability behind GHSA-86xv-48fp-47r6, where a password-protected
    /// <c>.scdb</c> was written in plain text and opened with any password. Callers who deliberately want a plaintext
    /// file set <c>DatabaseConfig.NoEncryptMode</c>, which stays authoritative.
    /// </remarks>
    public bool EnableEncryption { get; set; } = false;

    /// <summary>
    /// Gets or sets whether an existing <b>plaintext</b> single-file database may be opened while a password or key is
    /// supplied. Default: false, which refuses it.
    /// </summary>
    /// <remarks>
    /// A plaintext file cannot honour a password: it is not encrypted, so any password opens it. Refusing says so
    /// instead of pretending. To migrate, open the file once without a password and run
    /// <see cref="DatabaseFactory.ChangePassword"/>, or rewrite it with a
    /// <see cref="StorageFormatSwitcher"/> instance configured with <c>EnableEncryption = true</c>. A host that must
    /// keep serving such a file can set this to true to keep the old behaviour while it migrates.
    /// </remarks>
    public bool AllowPlaintextFileWithPassword { get; set; }

    /// <summary>
    /// Gets or sets the encryption key (32 bytes for AES-256).
    /// Required when EnableEncryption = true and <see cref="EncryptionPassword"/> is not set.
    /// When a password is supplied, this key is ignored and a random per-file data-encryption-key
    /// is derived and wrapped with a key derived from the password (envelope encryption).
    /// </summary>
    public byte[]? EncryptionKey { get; set; }

    /// <summary>
    /// Gets or sets the encryption password/passphrase (envelope-encryption mode).
    /// When set (with <see cref="EnableEncryption"/> = true), a random per-file
    /// data-encryption-key is generated and wrapped with a key derived from this password
    /// (PBKDF2-HMAC-SHA256 with a per-file salt). Changing the password later only rewraps
    /// the stored key — it does not require re-encrypting the database.
    /// Mutually exclusive with <see cref="EncryptionKey"/>.
    /// </summary>
    public string? EncryptionPassword { get; set; }

    /// <summary>
    /// Gets or sets the PBKDF2-HMAC-SHA256 iteration count used to derive the key-encryption-key
    /// from <see cref="EncryptionPassword"/>. Defaults to the OWASP-2024 recommendation
    /// (600,000). Only used when a new password-mode file is created.
    /// </summary>
    public int EncryptionKeyDerivationIterations { get; set; } = Constants.CryptoConstants.PBKDF2_ITERATIONS;

    /// <summary>
    /// Gets or sets the cryptographic-agility policy (issue #767): the writable AEAD suite, the readable
    /// suites, revoked suites and migration options. The default policy writes the legacy AES-256-GCM suite
    /// and reads all built-in suites, so existing databases keep their format unless a policy opts in.
    /// </summary>
    public Services.Cryptography.CryptoPolicy CryptoPolicy { get; set; } = Services.Cryptography.CryptoPolicy.Default;

    /// <summary>
    /// Compression mode for block data in SingleFile storage.
    /// Compression is applied before encryption on write, and removed after decryption on read.
    /// No effect in Directory storage mode.
    /// Default: None (backward compatible).
    /// </summary>
    public Storage.BlockCompressionMode BlockCompression { get; set; } = Storage.BlockCompressionMode.None;

    /// <summary>
    /// Minimum block size (in bytes) to attempt compression.
    /// Blocks smaller than this are stored uncompressed to avoid overhead.
    /// Default: 256 bytes.
    /// </summary>
    public int CompressionThreshold { get; set; } = 256;

    /// <summary>
    /// Metadata Brotli compression preset (default: Fastest to preserve current behavior).
    /// Metadata is typically small and written frequently, so Fastest minimizes CPU overhead.
    /// Set to Optimal or SmallestSize for better compression at the cost of slower writes.
    /// </summary>
    public Compression.OptionalCompressionLevel MetadataCompressionLevel { get; set; } = Compression.OptionalCompressionLevel.Fastest;

    /// <summary>
    /// Compression preset used for data blocks when BlockCompression is Brotli or GZip.
    /// Default: Optimal (better ratio for typical telemetry workloads).
    /// Data blocks are larger and written less frequently than metadata, so Optimal provides
    /// better storage efficiency without significant performance impact.
    /// </summary>
    public Compression.OptionalCompressionLevel BlockCompressionLevel { get; set; } = Compression.OptionalCompressionLevel.Optimal;

    /// <summary>
    /// Obsolete alias for BlockCompressionLevel.
    /// This preset applies to both Brotli and GZip block compression, not just Brotli.
    /// </summary>
    [Obsolete("Use BlockCompressionLevel instead. This property applies to both Brotli and GZip compression.")] // NOSONAR:S1133 - intentional: public API retained for binary compatibility
    public Compression.OptionalCompressionLevel BlockBrotliCompressionLevel
    {
        get => BlockCompressionLevel;
        set => BlockCompressionLevel = value;
    }

    /// <summary>
    /// Number of pages allocated for the SingleFile Block Registry.
    /// Each block entry is 96 bytes; the default 4 pages @ 4KB supports ~170 blocks.
    /// Increase for databases that store many named blocks (default: 4, backward compatible).
    /// </summary>
    public int BlockRegistrySizePages { get; set; } = 4;

    /// <summary>
    /// Number of pages allocated for the SingleFile Free Space Map (FSM).
    /// The FSM tracks one bit per data page; the default 4 pages @ 4KB supports ~512 MB
    /// of file data. Increase for databases expected to grow beyond that (default: 4, backward compatible).
    /// </summary>
    public int FsmSizePages { get; set; } = 4;

    /// <summary>
    /// Number of pages allocated for the SingleFile table directory (schema metadata).
    /// Default: 4 (backward compatible).
    /// </summary>
    public int TableDirectorySizePages { get; set; } = 4;

    /// <summary>
    /// Gets or sets whether to enable memory-mapped I/O for reads.
    /// Default: true (enables zero-copy reads).
    /// Disable for: Very small databases (less than 1MB) or high write workloads.
    /// </summary>
    public bool EnableMemoryMapping { get; set; } = true;

    /// <summary>
    /// Gets or sets the WAL (Write-Ahead Log) buffer size in pages.
    /// Default: 1024 pages (4MB with 4KB pages).
    /// Higher values = Better crash recovery granularity, More memory usage.
    /// </summary>
    public int WalBufferSizePages { get; set; } = 1024;

    /// <summary>
    /// Gets or sets whether the single-file engine runs automatic maintenance after a completed durable flush.
    /// Default: false (manual VACUUM only). Automatic maintenance skips tiny files, insufficient rewrites,
    /// unsafe concurrency and low disk headroom; see <see cref="Services.AutoMaintenancePolicy"/>.
    /// </summary>
    public bool AutoVacuum { get; set; } = false;

    /// <summary>
    /// Gets or sets the auto-vacuum mode.
    /// Default: VacuumMode.Quick.
    /// </summary>
    public VacuumMode AutoVacuumMode { get; set; } = VacuumMode.Quick;

    /// <summary>
    /// Gets or sets the fragmentation threshold (0-100%) for auto-vacuum trigger.
    /// Default: 25% (trigger VACUUM when 25% of file is wasted space).
    /// </summary>
    public int FragmentationThreshold { get; set; } = 25;

    /// <summary>
    /// Gets or sets whether to create the file immediately on database creation.
    /// Default: true (eager creation).
    /// Set false for: Lazy file creation (useful for temporary databases).
    /// </summary>
    public bool CreateImmediately { get; set; } = true;

    /// <summary>
    /// Gets or sets the file share mode for single-file databases.
    /// Default: FileShare.ReadWrite (allow concurrent access within same process).
    /// This is safe because SharpCoreDB has internal locking via _transactionLock.
    /// Use FileShare.None for exclusive access across processes.
    /// </summary>
    public FileShare FileShareMode { get; set; } = FileShare.ReadWrite;

    /// <summary>
    /// Gets or sets whether to use unbuffered I/O (O_DIRECT on Linux).
    /// Default: false (use OS buffering).
    /// Enable for: Direct SSD access, bypassing OS cache.
    /// </summary>
    public bool UseUnbufferedIO { get; set; } = false;

    /// <summary>
    /// Gets or sets whether the database is opened in read-only mode.
    /// Default: false (read-write mode).
    /// </summary>
    public bool IsReadOnly { get; set; } = false;

    /// <summary>
    /// Gets or sets the database configuration (inherited from existing DatabaseConfig).
    /// Used for workload hints, storage engine selection, etc.
    /// </summary>
    public DatabaseConfig? DatabaseConfig { get; set; }

    /// <summary>
    /// Gets or sets whether to enable delta-update support (Phase 3.3).
    /// Default: false (full record updates).
    /// When enabled, UPDATE operations store only changed fields for better performance.
    /// </summary>
    public bool EnableDeltaUpdates { get; set; } = false;

    /// <summary>
    /// Gets or sets whether to compress metadata JSON with Brotli.
    /// Default: true (60-80% size reduction, minimal CPU overhead).
    /// When enabled: Metadata is compressed but still human-readable after decompression.
    /// Backward compatible: Auto-detects compressed vs raw JSON on load.
    /// </summary>
    public bool CompressMetadata { get; set; } = true;

    /// <summary>
    /// Validates the options and throws if invalid.
    /// </summary>
    public void Validate()
    {
        Services.DialectProfile.EnsureImplemented(DatabaseConfig?.SqlDialect ?? SqlDialectKind.Native);
        ValidatePageSize();
        ValidateEncryption();
        ValidateWalAndRegionSizes();
        ValidateFragmentationThreshold();
    }

    private void ValidatePageSize()
    {
        // Validate page size (must be power of 2 between 512 and 32768)
        if (PageSize < 512 || PageSize > 32768 || (PageSize & (PageSize - 1)) != 0)
        {
            throw new ArgumentException(
                $"PageSize must be a power of 2 between 512 and 32768. Got: {PageSize}");
        }
    }

    private void ValidateEncryption()
    {
        if (!EnableEncryption)
        {
            return;
        }

        var hasRawKey = EncryptionKey is not null;
        var hasPassword = !string.IsNullOrWhiteSpace(EncryptionPassword);

        if (!hasRawKey && !hasPassword)
        {
            throw new ArgumentException(
                "Either EncryptionKey (32 bytes) or EncryptionPassword must be provided when EnableEncryption is true.");
        }

        if (hasRawKey && hasPassword)
        {
            throw new ArgumentException(
                "EncryptionKey and EncryptionPassword are mutually exclusive; provide exactly one.");
        }

        if (hasRawKey && EncryptionKey is { Length: not 32 })
        {
            throw new ArgumentException(
                "EncryptionKey must be exactly 32 bytes (256 bits) when EnableEncryption is true.");
        }

        if (hasPassword && (EncryptionKeyDerivationIterations < 1000 || EncryptionKeyDerivationIterations > 10_000_000))
        {
            throw new ArgumentException(
                $"EncryptionKeyDerivationIterations must be between 1000 and 10000000. Got: {EncryptionKeyDerivationIterations}");
        }
    }

    private void ValidateWalAndRegionSizes()
    {
        // Validate WAL buffer size
        if (WalBufferSizePages < 64 || WalBufferSizePages > 65536)
        {
            throw new ArgumentException(
                $"WalBufferSizePages must be between 64 and 65536. Got: {WalBufferSizePages}");
        }

        // Validate metadata region sizes (SingleFile storage layout, issue #345)
        if (BlockRegistrySizePages < 1 || BlockRegistrySizePages > 65536)
        {
            throw new ArgumentException(
                $"BlockRegistrySizePages must be between 1 and 65536. Got: {BlockRegistrySizePages}");
        }

        if (FsmSizePages < 1 || FsmSizePages > 65536)
        {
            throw new ArgumentException(
                $"FsmSizePages must be between 1 and 65536. Got: {FsmSizePages}");
        }

        if (TableDirectorySizePages < 1 || TableDirectorySizePages > 65536)
        {
            throw new ArgumentException(
                $"TableDirectorySizePages must be between 1 and 65536. Got: {TableDirectorySizePages}");
        }
    }

    private void ValidateFragmentationThreshold()
    {
        // Validate fragmentation threshold
        if (FragmentationThreshold < 0 || FragmentationThreshold > 100)
        {
            throw new ArgumentException(
                $"FragmentationThreshold must be between 0 and 100. Got: {FragmentationThreshold}");
        }
    }

    /// <summary>
    /// Creates default options for directory-based storage.
    /// </summary>
    /// <returns>Default directory options</returns>
    public static DatabaseOptions CreateDirectoryDefault()
    {
        return new DatabaseOptions
        {
            StorageMode = StorageMode.Directory
        };
    }

    /// <summary>
    /// Creates default options for single-file storage.
    /// </summary>
    /// <param name="enableEncryption">Whether to enable encryption</param>
    /// <param name="encryptionKey">Encryption key (32 bytes)</param>
    /// <returns>Default single-file options</returns>
    public static DatabaseOptions CreateSingleFileDefault(bool enableEncryption = false, byte[]? encryptionKey = null)
    {
        return new DatabaseOptions
        {
            StorageMode = StorageMode.SingleFile,
            EnableEncryption = enableEncryption,
            EncryptionKey = encryptionKey,
            EnableMemoryMapping = true,
            AutoVacuum = false,
            AutoVacuumMode = VacuumMode.Quick
        };
    }

    /// <summary>
    /// Creates options optimized for high-performance workloads.
    /// </summary>
    /// <returns>Performance-optimized options</returns>
    public static DatabaseOptions CreatePerformanceOptimized()
    {
        return new DatabaseOptions
        {
            StorageMode = StorageMode.SingleFile,
            PageSize = 8192, // Larger pages for sequential access
            EnableMemoryMapping = true,
            WalBufferSizePages = 2048, // 16MB WAL
            UseUnbufferedIO = true, // Direct I/O for SSDs
            AutoVacuum = false,
            AutoVacuumMode = VacuumMode.Incremental
        };
    }

    /// <summary>
    /// Creates options optimized for embedded/mobile scenarios.
    /// </summary>
    /// <returns>Embedded-optimized options</returns>
    public static DatabaseOptions CreateEmbeddedOptimized()
    {
        return new DatabaseOptions
        {
            StorageMode = StorageMode.SingleFile,
            PageSize = 2048, // Smaller pages for memory efficiency
            EnableMemoryMapping = false, // Avoid mmap on mobile
            WalBufferSizePages = 256, // 512KB WAL
            AutoVacuum = false,
            AutoVacuumMode = VacuumMode.Incremental,
            FragmentationThreshold = 50 // More tolerant of fragmentation
        };
    }
}
