// <copyright file="DatabaseCatalogDto.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB;

using SharpCoreDB.Services;

/// <summary>
/// The catalog objects a database owns beside its tables — views, stored procedures and the table-level CHECK
/// constraints single-file storage keeps outside the table directory — as one versioned document.
/// <para>
/// Both storage layouts persist this same shape: directory storage under the metadata document's
/// <c>catalog</c> key, single-file storage in the <c>sys:catalog</c> block. Up to 2.3.7 neither did, so a
/// <c>CREATE VIEW</c> or <c>CREATE PROCEDURE</c> was visible to the session that issued it and gone for the next
/// handle — which is what a client's per-call metadata route opens.
/// </para>
/// <para>
/// Every member is optional and absent means "none", so a document written before a field existed keeps working and
/// an unknown <see cref="Version"/> is read as "written by a newer engine": the objects it carries are still read,
/// because they are additive by construction.
/// </para>
/// </summary>
public sealed class DatabaseCatalogDto
{
    /// <summary>The catalog document version this engine writes.</summary>
    public const int CurrentVersion = 1;

    /// <summary>Gets or sets the document version.</summary>
    public int Version { get; set; } = CurrentVersion;

    /// <summary>Gets or sets the registered views.</summary>
    public List<PersistedViewDto>? Views { get; set; }

    /// <summary>Gets or sets the registered stored procedures.</summary>
    public List<PersistedProcedureDto>? Procedures { get; set; }

    /// <summary>Gets or sets the registered triggers.</summary>
    public List<PersistedTriggerDto>? Triggers { get; set; }

    /// <summary>Gets or sets the registered sequences (<c>CREATE SEQUENCE</c>), each with its current value.</summary>
    public List<PersistedSequenceDto>? Sequences { get; set; }

    /// <summary>
    /// Gets or sets the schemas registered with <c>CREATE SCHEMA</c> (issue #789, item D11). The built-in schemas
    /// (<c>public</c>, <c>information_schema</c>, <c>pg_catalog</c>) are implicit and never listed here.
    /// </summary>
    public List<string>? Schemas { get; set; }

    /// <summary>
    /// Gets or sets the table-level <c>CHECK</c> expressions per table, keyed by table name. Only single-file storage
    /// needs this: its table directory has a per-column slot for a column CHECK but none for a table constraint.
    /// </summary>
    public Dictionary<string, List<string>>? TableChecks { get; set; }

    /// <summary>
    /// Gets or sets the declared names of a table's table-level <c>CHECK</c> constraints, keyed by table name and
    /// parallel to <see cref="TableChecks"/> (a <see langword="null"/> entry is an unnamed constraint). Persisted beside
    /// the expressions so <c>ALTER TABLE … DROP CONSTRAINT name</c> resolves a declared name on single-file storage too.
    /// </summary>
    public Dictionary<string, List<string?>>? TableCheckNames { get; set; }

    /// <summary>
    /// Gets or sets the declared names of each table's PRIMARY KEY, UNIQUE and FOREIGN KEY constraints, keyed by table
    /// name and then by constraint (<c>PRIMARY_KEY</c>, <c>UNIQUE:a,b</c>, <c>FOREIGN_KEY:a,b</c>) — issue #874. Only
    /// single-file storage needs this (its table directory has no slot for a name); a table without an entry reports
    /// the deterministic names, which is what a file written before this change does.
    /// </summary>
    public Dictionary<string, Dictionary<string, string>>? TableConstraintNames { get; set; }

    /// <summary>
    /// Gets or sets the computed-column expressions per table, keyed by table name and parallel to the table's columns
    /// (a <see langword="null"/> entry is a plain column) — the <c>GENERATED ALWAYS AS (expr)</c> expressions of
    /// single-file storage, which the table directory has no slot for.
    /// </summary>
    public Dictionary<string, List<string?>>? TableGeneratedColumns { get; set; }

    /// <summary>
    /// Gets or sets the per-column generation kinds per table, keyed by table name and parallel to the table's columns
    /// (issue #874): <c>STORED</c>/<c>VIRTUAL</c> for a computed column that declares its storage,
    /// <c>IDENTITY ALWAYS</c>/<c>IDENTITY BY DEFAULT</c> for an identity column, <see langword="null"/> otherwise. A
    /// catalog written before this entry existed has none, and its columns read as "nothing recorded".
    /// </summary>
    public Dictionary<string, List<string?>>? TableColumnGenerationKinds { get; set; }

    /// <summary>
    /// Gets or sets the declared index definitions per table, keyed by table name. Single-file storage has no place for
    /// them in its table directory; directory storage keeps its own copy in <see cref="TableMetadataDto.Indexes"/>.
    /// </summary>
    public Dictionary<string, List<PersistedIndexDto>>? TableIndexes { get; set; }

    /// <summary>
    /// Gets or sets the column lists a table declares <c>UNIQUE</c> per table, keyed by table name — one inner list per
    /// constraint, holding its column names in declaration order.
    /// <para>
    /// The single-file table directory records a column's flags but has no slot for a composite <c>UNIQUE (a, b)</c>, and a
    /// reopened table used to lose a column-level <c>UNIQUE</c> entirely: the constraint existed for the session that
    /// created it and for no other. Single-file storage enforces both forms through the table's unique-key sets, so this is
    /// what makes that enforcement survive a reopen.
    /// </para>
    /// </summary>
    public Dictionary<string, List<List<string>>>? TableUniques { get; set; }

    /// <summary>
    /// Gets or sets each table's <c>CREATE TABLE</c> text as SQLite stores it (<see cref="Interfaces.ITable.CreateSql"/>),
    /// keyed by table name. The single-file table directory has no slot for it; a file written before it was recorded
    /// has none.
    /// </summary>
    public Dictionary<string, string>? TableSql { get; set; }

    /// <summary>
    /// Gets or sets the key-sequence high-water mark per table (its last generated value, keyed by table name).
    /// <para>
    /// Single-file storage keeps a table's generator in memory — the table directory has no slot for it — so without this the
    /// sequence restarted from the surviving rows on the next open: a key deleted from the top of the range was handed out
    /// again, which <c>AUTOINCREMENT</c> promises never to do.
    /// </para>
    /// </summary>
    public Dictionary<string, long>? TableAutoIncrement { get; set; }

    /// <summary>Gets or sets the identity/auto-increment seeds per table, keyed by table name.</summary>
    public Dictionary<string, List<long>>? TableIdentitySeeds { get; set; }

    /// <summary>Gets or sets the identity/auto-increment steps per table, keyed by table name.</summary>
    public Dictionary<string, List<long>>? TableIdentitySteps { get; set; }

    /// <summary>
    /// Gets or sets the declared foreign keys per table, keyed by table name.
    /// <para>
    /// The single-file table directory has no slot for a foreign key, so a reopened table lost every one: the key was
    /// enforced for the session that created it and for no other, and a child row could then reference a parent that
    /// does not exist. Directory storage keeps them in its table metadata; this is the single-file twin.
    /// </para>
    /// </summary>
    public Dictionary<string, List<SharpCoreDB.DataStructures.ForeignKeyConstraint>>? TableForeignKeys { get; set; }
}

/// <summary>
/// One persisted index definition: what <c>CREATE [UNIQUE] INDEX</c> / <c>CREATE VECTOR INDEX</c> declared, so the
/// index survives a reopen and the metadata contract can report it in every handle.
/// <para>
/// Up to 2.3.8 an index lived only in the engine's in-memory registry, so <c>information_schema.indexes</c>, the gRPC
/// <c>GetSchema</c> RPC, the REST <c>/schema</c> endpoint and <c>IndexExists()</c> all lost it on the next open — and a
/// <c>CREATE UNIQUE INDEX</c> stopped being enforced, which is the same silent-integrity-loss the CHECK fix closed.
/// </para>
/// <para>
/// The <em>definition</em> is what is persisted, never the index data: a hash/B-tree index is rebuilt from the table
/// rows and a vector index from its <paramref name="Sql"/> through the optional optimizer. <see cref="Kind"/> of
/// <see cref="VectorKind"/> therefore reports a definition whose acceleration is rebuilt on demand, which is why the
/// catalog carries a runtime state beside it.
/// </para>
/// </summary>
public sealed class PersistedIndexDto
{
    /// <summary>The <see cref="Kind"/> of a hash index.</summary>
    public const string HashKind = "HASH";

    /// <summary>The <see cref="Kind"/> of a B-tree index.</summary>
    public const string BTreeKind = "BTREE";

    /// <summary>The <see cref="Kind"/> of a vector index.</summary>
    public const string VectorKind = "VECTOR";

    /// <summary>
    /// The <see cref="Kind"/> of a JSON path index — <c>CREATE JSON INDEX … FOR ('$.path')</c> (issue #957, SQL/JSON
    /// tier 4). Additive: a definition written before this kind existed never carries it.
    /// </summary>
    public const string JsonKind = "JSON";

    /// <summary>Gets or sets the declared index name.</summary>
    public string? Name { get; set; }

    /// <summary>Gets or sets the indexed columns, in declaration order.</summary>
    public List<string>? Columns { get; set; }

    /// <summary>Gets or sets the index kind: <c>HASH</c>, <c>BTREE</c>, <c>VECTOR</c> or <c>JSON</c>.</summary>
    public string? Kind { get; set; }

    /// <summary>
    /// Gets or sets the algorithm a <c>VECTOR</c> index was declared with (<c>FLAT</c>, <c>HNSW</c>, <c>DISKANN</c>),
    /// or <see langword="null"/> for a hash/B-tree index.
    /// </summary>
    public string? Algorithm { get; set; }

    /// <summary>Gets or sets whether the index was declared <c>UNIQUE</c>.</summary>
    public bool IsUnique { get; set; }

    /// <summary>
    /// Gets or sets the columns a covering index was declared to carry (<c>INCLUDE (...)</c>, issue #931), in
    /// declaration order, or <see langword="null"/> when there are none. The engine's indexes store the key and a row
    /// position only, so these columns are recorded for the catalogue and the definition's round trip, not stored with
    /// the entry (a covering scan is issue #932).
    /// </summary>
    public List<string>? IncludedColumns { get; set; }

    /// <summary>
    /// Gets or sets the predicate of a filtered index — the text after <c>WHERE</c> of
    /// <c>CREATE [UNIQUE] INDEX … WHERE &lt;predicate&gt;</c> (issue #936) — or <see langword="null"/> for an index over
    /// every row.
    /// <para>
    /// The engine's indexes still hold every row, so a lookup through a filtered index answers a superset and the filter
    /// changes exactly one thing: a <c>UNIQUE</c> filtered index constrains the rows that satisfy the predicate and the
    /// others are not in the index at all — which is what lets a <c>WHERE email IS NOT NULL</c> index sit beside two
    /// NULL rows. A non-unique filtered index is therefore a declaration the catalogue reports
    /// (<c>sys.indexes.has_filter</c>/<c>filter_definition</c>) that costs the write path nothing.
    /// </para>
    /// </summary>
    public string? Filter { get; set; }

    /// <summary>
    /// Gets or sets the canonical parameter map a <c>VECTOR</c> index was declared with — the
    /// <c>( max_neighbors = 64, … )</c> list after <c>USING DISKANN</c> (issue #960) — or <see langword="null"/> when
    /// the statement named none, which is the same as the documented defaults for every knob.
    /// <para>
    /// The map is canonical as <see cref="SharpCoreDB.Services.DiskAnnParameters"/> defines it: lower-case keys, sorted,
    /// values in the invariant culture. It is what a reopened database reads to rebuild the same graph, instead of
    /// re-parsing <see cref="Sql"/> — which would make a stored definition depend on the build's parser.
    /// </para>
    /// </summary>
    public SortedDictionary<string, string>? Parameters { get; set; }

    /// <summary>
    /// Gets or sets the JSON path of a <see cref="JsonKind"/> index — the <c>'$.a.b'</c> of
    /// <c>CREATE JSON INDEX … FOR ('$.a.b')</c> (issue #957) — exactly as the statement wrote it, or
    /// <see langword="null"/> for every other index kind.
    /// </summary>
    public string? Path { get; set; }

    /// <summary>Gets or sets the statement that declared it, so a rebuild is exact.</summary>
    public string? Sql { get; set; }
}

/// <summary>One persisted view: its name, its defining <c>SELECT</c> and whether it is materialized.</summary>
public sealed class PersistedViewDto
{
    /// <summary>Gets or sets the view name.</summary>
    public string? Name { get; set; }

    /// <summary>Gets or sets the <c>SELECT</c> statement that defines the view.</summary>
    public string? SelectQuery { get; set; }

    /// <summary>Gets or sets whether the view was declared <c>MATERIALIZED</c>.</summary>
    public bool IsMaterialized { get; set; }

    /// <summary>Gets or sets the optional declared view column list, in order.</summary>
    public List<string>? Columns { get; set; }

    /// <summary>Gets or sets whether the view was declared <c>WITH [LOCAL|CASCADED] CHECK OPTION</c>.</summary>
    public bool WithCheckOption { get; set; }
}

/// <summary>One persisted stored procedure: its name, its parameters and its body.</summary>
public sealed class PersistedProcedureDto
{
    /// <summary>Gets or sets the procedure name.</summary>
    public string? Name { get; set; }

    /// <summary>Gets or sets the declared parameters, in declaration order.</summary>
    public List<PersistedProcedureParameterDto>? Parameters { get; set; }

    /// <summary>Gets or sets the SQL body between <c>BEGIN</c> and <c>END</c>.</summary>
    public string? Body { get; set; }
}

/// <summary>One persisted procedure parameter.</summary>
public sealed class PersistedProcedureParameterDto
{
    /// <summary>Gets or sets the parameter name, including its <c>@</c> prefix.</summary>
    public string? Name { get; set; }

    /// <summary>Gets or sets the declared SQL type name.</summary>
    public string? TypeName { get; set; }

    /// <summary>Gets or sets the parameter direction.</summary>
    public ParameterMode Mode { get; set; }
}

/// <summary>
/// One persisted trigger: its name, the table it is attached to, when and on what it fires, and its body — so a
/// database's triggers survive a reopen and belong to that database's schema only (issue #785).
/// </summary>
public sealed class PersistedTriggerDto
{
    /// <summary>Gets or sets the trigger name.</summary>
    public string? Name { get; set; }

    /// <summary>Gets or sets the table the trigger is attached to.</summary>
    public string? TableName { get; set; }

    /// <summary>Gets or sets when the trigger fires: <c>BEFORE</c> or <c>AFTER</c>.</summary>
    public string? Timing { get; set; }

    /// <summary>Gets or sets the DML event that fires the trigger: <c>INSERT</c>, <c>UPDATE</c> or <c>DELETE</c>.</summary>
    public string? Event { get; set; }

    /// <summary>Gets or sets the SQL body between <c>BEGIN</c> and <c>END</c>.</summary>
    public string? Body { get; set; }
}

/// <summary>
/// One persisted sequence: its name, declared start and step, and the value it last handed out — so a sequence and its
/// position survive a reopen on both storage layouts (<c>CREATE SEQUENCE</c> / <c>NEXT VALUE FOR</c>, issue #789).
/// </summary>
public sealed class PersistedSequenceDto
{
    /// <summary>Gets or sets the sequence name.</summary>
    public string? Name { get; set; }

    /// <summary>Gets or sets the declared <c>START WITH</c> value.</summary>
    public long StartWith { get; set; } = 1;

    /// <summary>Gets or sets the declared <c>INCREMENT BY</c> step.</summary>
    public long IncrementBy { get; set; } = 1;

    /// <summary>Gets or sets the value last handed out, or <see langword="null"/> before the first next-value call.</summary>
    public long? CurrentValue { get; set; }
}
