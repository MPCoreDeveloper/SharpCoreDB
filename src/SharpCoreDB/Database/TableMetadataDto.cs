// <copyright file="TableMetadataDto.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB;

using SharpCoreDB.DataStructures;

/// <summary>
/// Strongly-typed metadata DTO for table persistence (Native AOT / source-generated JSON).
/// Mirrors the legacy anonymous-type JSON shape exactly, so existing databases remain
/// fully compatible when metadata is written or read through the source-generated
/// <see cref="SharpCoreDBJsonContext"/>.
/// </summary>
public sealed class TableMetadataDto
{
    /// <summary>Gets or sets the table name.</summary>
    public string? Name { get; set; }

    /// <summary>Gets or sets the column names.</summary>
    public List<string>? Columns { get; set; }

    /// <summary>Gets or sets the column types.</summary>
    public List<DataType>? ColumnTypes { get; set; }

    /// <summary>Gets or sets the primary key column index.</summary>
    public int PrimaryKeyIndex { get; set; }

    /// <summary>Gets or sets whether the table has the internal _rowid column.</summary>
    public bool HasInternalRowId { get; set; }

    /// <summary>Gets or sets the data file path.</summary>
    public string? DataFile { get; set; }

    /// <summary>Gets or sets the storage mode.</summary>
    public SharpCoreDB.Storage.Hybrid.StorageMode StorageMode { get; set; }

    /// <summary>
    /// Gets or sets whether the table uses the fixed-width record layout (out-of-line overflow).
    /// B5: persisted so a reopened database keeps the record format without needing the config flag.
    /// </summary>
    public bool IsFixedWidthRecords { get; set; }

    /// <summary>
    /// Gets or sets the inline capacity that is part of the fixed-width record layout (§4b). Persisted with the layout
    /// flag for the same reason: the reopen path rebuilds tables from this DTO, and a table that read its own inline
    /// slots must come back with the same capacity or it misdecodes them as overflow offsets and returns DBNull for
    /// every inlined value. Missing in metadata written before §4b = 0 = the historical layout.
    /// </summary>
    public int FixedWidthInlineValueBytes { get; set; }

    /// <summary>Gets or sets auto-increment flags per column.</summary>
    public List<bool>? IsAuto { get; set; }

    /// <summary>Gets or sets identity/auto-increment seeds per column.</summary>
    public List<long>? AutoIncrementSeeds { get; set; }

    /// <summary>Gets or sets identity/auto-increment steps per column.</summary>
    public List<long>? AutoIncrementSteps { get; set; }

    /// <summary>Gets or sets NOT NULL flags per column.</summary>
    public List<bool>? IsNotNull { get; set; }

    /// <summary>Gets or sets default values per column.</summary>
    public List<object?>? DefaultValues { get; set; }

    /// <summary>
    /// Gets or sets DEFAULT expressions per column (e.g. <c>CURRENT_TIMESTAMP</c>). Persisted with the values so a
    /// declared default survives a reopen (issue #546); metadata written before this has none.
    /// </summary>
    public List<string?>? DefaultExpressions { get; set; }

    /// <summary>
    /// Gets or sets the table's <c>CREATE TABLE</c> text as SQLite stores it (<see cref="Interfaces.ITable.CreateSql"/>).
    /// Metadata written before it was recorded has none, and the table then reports the schema its columns describe.
    /// </summary>
    public string? CreateSql { get; set; }

    /// <summary>
    /// Gets or sets the table-level CHECK constraint expressions, as the text between the parentheses. Persisted
    /// with the column checks so a reopened table keeps every constraint it declared and still enforces it.
    /// </summary>
    public List<string>? TableCheckConstraints { get; set; }

    /// <summary>
    /// Gets or sets the declared names of the table-level CHECK constraints, parallel to
    /// <see cref="TableCheckConstraints"/>; <see langword="null"/> entries are unnamed constraints. Persisted so
    /// <c>ALTER TABLE … DROP CONSTRAINT name</c> resolves a declared name after a reopen.
    /// </summary>
    public List<string?>? TableCheckConstraintNames { get; set; }

    /// <summary>
    /// Gets or sets the declared names of the PRIMARY KEY, UNIQUE and FOREIGN KEY constraints, keyed by constraint
    /// (<c>PRIMARY_KEY</c>, <c>UNIQUE:a,b</c>, <c>FOREIGN_KEY:a,b</c>) — issue #874. Null when the table declares none,
    /// and missing in metadata written before the names were kept: such a table reports the deterministic names.
    /// </summary>
    public Dictionary<string, string>? DeclaredConstraintNames { get; set; }

    /// <summary>
    /// Gets or sets the column-level CHECK constraint expressions, one entry per column (null when a column declares
    /// none). Missing in metadata written before 2.3.8, which carried no CHECK at all — such a table reopens with
    /// every other constraint and no check, the behaviour those files had.
    /// </summary>
    public List<string?>? ColumnCheckExpressions { get; set; }

    /// <summary>
    /// Gets or sets the computed-column expressions per column (null = plain column) for
    /// <c>GENERATED ALWAYS AS (expr) [STORED|VIRTUAL]</c>, so the expressions survive a reopen.
    /// </summary>
    public List<string?>? GeneratedColumnExpressions { get; set; }

    /// <summary>
    /// Gets or sets the per-column generation kinds (issue #874): <c>STORED</c>/<c>VIRTUAL</c> for a computed column
    /// that declares its storage, <c>IDENTITY ALWAYS</c>/<c>IDENTITY BY DEFAULT</c> for an identity column, null
    /// otherwise. Metadata written before it existed carries none, which reads as "nothing recorded".
    /// </summary>
    public List<string?>? ColumnGenerationKinds { get; set; }

    /// <summary>
    /// Gets or sets the per-column locale names for <see cref="CollationType.Locale"/> columns, parallel to
    /// <see cref="ColumnCollations"/>. The collation <em>type</em> has always travelled in the metadata; the culture it
    /// names did not, so a <c>COLLATE LOCALE('de-DE')</c> column came back as a locale collation without a locale.
    /// </summary>
    public List<string?>? ColumnLocaleNames { get; set; }

    /// <summary>
    /// Gets or sets the declared index definitions (hash, B-tree and vector). Persisted so an index — and with it a
    /// <c>UNIQUE</c> index's enforcement — survives a reopen; single-file storage keeps its copy in the catalog block.
    /// </summary>
    public List<PersistedIndexDto>? Indexes { get; set; }

    /// <summary>Gets or sets unique constraints.</summary>
    public List<List<string>>? UniqueConstraints { get; set; }

    /// <summary>Gets or sets foreign key constraints.</summary>
    public List<ForeignKeyConstraint>? ForeignKeys { get; set; }

    /// <summary>Gets or sets per-column collations.</summary>
    public List<CollationType>? ColumnCollations { get; set; }

    /// <summary>Gets or sets persisted auto-increment counters.</summary>
    public Dictionary<int, long>? AutoIncrementCounters { get; set; }
}
