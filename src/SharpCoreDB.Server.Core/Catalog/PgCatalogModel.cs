// <copyright file="PgCatalogModel.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Server.Core.Catalog;

using System.Globalization;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;

internal sealed class PgCatalogTable
{
    public required List<string> Columns { get; init; }
    public required List<Dictionary<string, object?>> Rows { get; init; }

    /// <summary>Each column's PostgreSQL type OID (<see cref="PgCatalogTypes"/>): text for a column it does not type.</summary>
    public required Dictionary<string, int> Types { get; init; }

    /// <summary>The type of <paramref name="column"/>, or <see langword="null"/> when the table has no such column.</summary>
    public int? TypeOf(string column) => Types.TryGetValue(column, out var type) ? type : null;
}

/// <summary>Builds PostgreSQL catalog tables as rows from the engine metadata; clients' queries run over them.</summary>
internal sealed class PgCatalogModel
{
    public const string PublicNamespace = "2200";
    public const string OwnerOid = "10";

    private const string SchemaNameColumn = "schemaname";
    private const string RelNamespaceColumn = "relnamespace";
    private const string TableWord = "table";

    private static readonly string[] PgSequencesColumns =
    [
        SchemaNameColumn, "sequencename", "sequenceowner", "data_type", "start_value", "min_value", "max_value", "increment_by",
        "cycle", "cache_size", "last_value",
    ];

    private readonly Dictionary<string, PgCatalogTable> _tables = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _defs = new(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, PgCatalogTable> Tables => _tables;
    public string? Def(string kind, string oid) => _defs.GetValueOrDefault(kind + ":" + oid);

    public static PgCatalogModel Build(IDatabase database, string databaseName, string userName)
    {
        var m = new PgCatalogModel();
        var meta = database as IMetadataProvider;
        var infos = database.GetTables();
        var views = meta?.GetViews() ?? [];
        var procs = meta?.GetProcedures() ?? [];
        var tableOids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var columns = new Dictionary<string, IReadOnlyList<ColumnInfo>>(StringComparer.OrdinalIgnoreCase);
        var viewOids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var indexes = new List<Idx>();
        var tables = infos.Where(static t => !t.Type.Equals("VIEW", StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var t in tables)
        {
            tableOids[t.Name] = Oid("rel", t.Name);
            columns[t.Name] = database.GetColumns(t.Name);
            if (meta is not null)
            {
                foreach (var g in meta.GetIndexes(t.Name)
                    .Where(static i => !i.Name.Equals("_rowid", StringComparison.OrdinalIgnoreCase))
                    .GroupBy(static i => i.Name, StringComparer.OrdinalIgnoreCase))
                {
                    var f = g.First();
                    indexes.Add(new Idx(t.Name, f.IsPrimaryKey ? PrimaryKeyIndexName(meta, t.Name) : f.Name, f.IsUnique, f.IsPrimaryKey, [.. g.Select(static i => i.Column)], f.Kind));
                }
            }
        }

        foreach (var v in views)
        {
            viewOids[v.Name] = Oid("rel", v.Name);
            columns[v.Name] = v.Columns.Count > 0 ? v.Columns : database.GetColumns(v.Name);
        }

        var indexOids = indexes.ToDictionary(static i => i.Table + "." + i.Name, static i => Oid("index", i.Table + "." + i.Name), StringComparer.OrdinalIgnoreCase);
        var triggers = ReadTriggers(database, tableOids);
        var hasIndex = indexes.Select(static i => i.Table).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hasTrigger = triggers.Select(static r => r[TableWord]?.ToString() ?? "").ToHashSet(StringComparer.OrdinalIgnoreCase);

        var sequences = meta?.GetSequences() ?? [];
        var namespaceOids = m.AddNamespaces(meta, sequences, procs);
        m.Add("pg_roles", PgCatalogService.PgRolesColumns,
        [
            R(("oid", OwnerOid), ("rolname", userName), ("rolsuper", true), ("rolinherit", true), ("rolcreaterole", true),
                ("rolcreatedb", true), ("rolcanlogin", true), ("rolreplication", false), ("rolconnlimit", -1),
                ("rolpassword", "********"), ("rolvaliduntil", null), ("rolbypassrls", false), ("rolconfig", null)),
        ]);
        m.Add("pg_user", PgCatalogService.PgUserColumns,
        [
            R(("usename", userName), ("usesysid", OwnerOid), ("usecreatedb", true), ("usesuper", true), ("userepl", false),
                ("usebypassrls", false), ("passwd", "********"), ("valuntil", null), ("useconfig", null)),
        ]);
        m.Add("pg_am", PgCatalogService.PgAmColumns,
        [
            R(("oid", "403"), ("amname", "btree"), ("amhandler", "bthandler"), ("amtype", "i")),
            R(("oid", "405"), ("amname", "hash"), ("amhandler", "hashhandler"), ("amtype", "i")),
        ]);
        m.Add("pg_tablespace", ["oid", "spcname", "spcowner", "spcacl", "spcoptions"],
        [
            R(("oid", "1663"), ("spcname", "pg_default"), ("spcowner", OwnerOid), ("spcacl", null), ("spcoptions", null)),
            R(("oid", "1664"), ("spcname", "pg_global"), ("spcowner", OwnerOid), ("spcacl", null), ("spcoptions", null)),
        ]);
        m.Add("pg_database", PgCatalogService.PgDatabaseColumns,
        [
            R(("oid", "16384"), ("datname", databaseName), ("datdba", OwnerOid), ("encoding", "6"),
                ("datlocprovider", "c"), ("datistemplate", false), ("datallowconn", true), ("datconnlimit", -1),
                ("datfrozenxid", "0"), ("datminmxid", "1"), ("dattablespace", "1663"), ("datcollate", "C"),
                ("datctype", "C"), ("daticulocale", null), ("daticurules", null), ("datcollversion", null), ("datacl", null)),
        ]);
        m.Add("pg_type", PgCatalogService.PgTypeColumns, [.. PgCatalogService.BaseTypes.Select(static t => PgCatalogService.PgTypeRow(t.Oid, t.Name, PgCatalogService.TypType(t.Name), t.Category, t.Elem))]);

        var classRows = tables
            .Select(t => Place(ClassRow(tableOids[t.Name], t.Name, "r", columns[t.Name].Count, hasIndex.Contains(t.Name), hasTrigger.Contains(t.Name), true), t.Name, namespaceOids))
            .ToList();

        foreach (var v in views)
        {
            classRows.Add(Place(ClassRow(viewOids[v.Name], v.Name, v.IsMaterialized ? "m" : "v", columns[v.Name].Count, false, hasTrigger.Contains(v.Name), false), v.Name, namespaceOids));
        }

        foreach (var idx in indexes)
        {
            var indexRow = ClassRow(indexOids[idx.Table + "." + idx.Name], idx.Name, "i", idx.Columns.Count, false, false, false);
            indexRow["relam"] = IndexMethodOid(idx);
            indexRow[RelNamespaceColumn] = NamespaceOf(idx.Table, namespaceOids);
            classRows.Add(indexRow);
        }

        classRows.AddRange(m.AddSequences(sequences, namespaceOids, userName));
        m.Add("pg_class", PgCatalogService.PgClassColumns, classRows);
        var attrs = new List<Dictionary<string, object?>>();
        var attrDefs = new List<Dictionary<string, object?>>();
        foreach (var (name, oid) in tableOids.Concat(viewOids))
        {
            foreach (var c in columns[name])
            {
                bool hasDef = HasDefault(c);
                attrs.Add(R(("attrelid", oid), ("attname", c.Name), ("atttypid", TypeOid(c.DataType)), ("attstattarget", -1),
                    ("attlen", -1), ("attnum", c.Ordinal + 1), ("attndims", 0), ("attcacheoff", -1), ("atttypmod", -1),
                    ("attbyval", false), ("attalign", "i"), ("attstorage", "x"), ("attcompression", ""),
                    ("attnotnull", !c.IsNullable || c.IsPrimaryKey), ("atthasdef", hasDef), ("atthasmissing", false),
                    ("attidentity", IdentityKind(c)), ("attgenerated", GeneratedKind(c)), ("attisdropped", false), ("attislocal", true),
                    ("attinhcount", 0), ("attcollation", "0"), ("attacl", null), ("attoptions", null), ("attfdwoptions", null)));
                if (hasDef)
                {
                    attrDefs.Add(R(("oid", Oid("attrdef", name + "." + c.Name)), ("adrelid", oid), ("adnum", c.Ordinal + 1), ("adbin", DefaultText(c))));
                }
            }
        }

        m.Add("pg_attribute", PgCatalogService.PgAttributeColumns, attrs);
        m.Add("pg_attrdef", PgCatalogService.PgAttrDefColumns, attrDefs);
        var constraints = new List<Dictionary<string, object?>>();
        if (meta is not null)
        {
            foreach (var t in tables)
            {
                string tableOid = tableOids[t.Name];
                var cols = columns[t.Name];
                foreach (var con in meta.GetConstraints(t.Name).Where(static c => c.Kind != ConstraintKind.NotNull))
                {
                    string oid = Oid("constraint", t.Name + ":" + con.Name);
                    string type = con.Kind switch { ConstraintKind.PrimaryKey => "p", ConstraintKind.Unique => "u", ConstraintKind.ForeignKey => "f", _ => "c" };
                    string? refOid = con.ReferencedTable is not null && tableOids.TryGetValue(con.ReferencedTable, out var ro) ? ro : null;
                    IReadOnlyList<ColumnInfo> refCols = con.ReferencedTable is not null && columns.TryGetValue(con.ReferencedTable, out var rc) ? rc : [];
                    string? idxOid = type is "p" or "u" ? FindIndex(indexes, indexOids, t.Name, con.Columns) : null;
                    constraints.Add(R(("oid", oid), ("conname", con.Name), ("connamespace", NamespaceOf(t.Name, namespaceOids)), ("contype", type),
                        ("condeferrable", false), ("condeferred", false), ("convalidated", true), ("conrelid", tableOid),
                        ("contypid", "0"), ("conindid", idxOid ?? "0"), ("conparentid", "0"), ("confrelid", refOid ?? "0"),
                        ("confupdtype", Action(con.OnUpdate)), ("confdeltype", Action(con.OnDelete)), ("confmatchtype", "s"),
                        ("conislocal", true), ("coninhcount", 0), ("connoinherit", false),
                        ("conkey", " " + string.Join(" ", Key(cols, con.Columns)) + " "), ("confkey", " " + string.Join(" ", Key(refCols, con.ReferencedColumns)) + " "),
                        ("conpfeqop", null), ("conppeqop", null), ("conffeqop", null), ("confdelsetcols", null),
                        ("conexclop", null), ("conbin", con.Expression)));
                    m._defs["con:" + oid] = ConstraintDef(con, type);
                }
            }
        }

        m.Add("pg_constraint", PgCatalogService.PgConstraintColumns, constraints);

        var indexRows = new List<Dictionary<string, object?>>();
        var indexViewRows = new List<Dictionary<string, object?>>();
        foreach (var idx in indexes)
        {
            string oid = indexOids[idx.Table + "." + idx.Name];
            string def = IndexDef(idx);
            m._defs["idx:" + oid] = def;
            indexRows.Add(R(("indexrelid", oid), ("indrelid", tableOids[idx.Table]), ("indnatts", idx.Columns.Count),
                ("indnkeyatts", idx.Columns.Count), ("indisunique", idx.Unique), ("indnullsnotdistinct", false),
                ("indisprimary", idx.Primary), ("indisexclusion", false), ("indimmediate", true), ("indisclustered", false),
                ("indisvalid", true), ("indcheckxmin", false), ("indisready", true), ("indislive", true),
                ("indisreplident", false), ("indkey", " " + string.Join(" ", Key(columns[idx.Table], idx.Columns)) + " "),
                ("indcollation", "0"), ("indclass", "0"), ("indoption", "0"), ("indexprs", null), ("indpred", null)));
            var (indexSchema, indexTable) = QualifiedName.Split(idx.Table);
            indexViewRows.Add(R((SchemaNameColumn, indexSchema), ("tablename", indexTable), ("indexname", idx.Name), ("tablespace", null), ("indexdef", def)));
        }

        m.Add("pg_index", PgCatalogService.PgIndexColumns, indexRows);
        m.Add("pg_indexes", PgCatalogService.PgIndexesColumns, indexViewRows);

        var viewRows = new List<Dictionary<string, object?>>();
        foreach (var v in views)
        {
            string oid = viewOids[v.Name];
            m._defs["view:" + oid] = v.Definition;
            var (viewSchema, viewName) = QualifiedName.Split(v.Name);
            viewRows.Add(R((SchemaNameColumn, viewSchema), ("viewname", viewName), ("viewowner", "admin"), ("definition", v.Definition)));
        }

        m.Add("pg_views", [SchemaNameColumn, "viewname", "viewowner", "definition"], viewRows);
        m.Add("pg_tables", [SchemaNameColumn, "tablename", "tableowner", "tablespace", "hasindexes", "hasrules", "hastriggers", "rowsecurity"],
            [.. tables.Select(t => R((SchemaNameColumn, QualifiedName.Split(t.Name).Schema), ("tablename", QualifiedName.Split(t.Name).LocalName), ("tableowner", "admin"), ("tablespace", null),
                ("hasindexes", hasIndex.Contains(t.Name)), ("hasrules", false), ("hastriggers", hasTrigger.Contains(t.Name)), ("rowsecurity", false)))]);

        var triggerRows = new List<Dictionary<string, object?>>();
        foreach (var tr in triggers)
        {
            string name = tr["name"]?.ToString() ?? "";
            string table = tr[TableWord]?.ToString() ?? "";
            if (!tableOids.TryGetValue(table, out var tableOid)) continue;
            string oid = Oid("trigger", table + ":" + name);
            m._defs["trg:" + oid] = tr["sql"]?.ToString() ?? $"CREATE TRIGGER {Q(name)} ON {QName(table)}";
            triggerRows.Add(R(("oid", oid), ("tgrelid", tableOid), ("tgparentid", "0"), ("tgname", name), ("tgfoid", "0"),
                ("tgtype", 0), ("tgenabled", "O"), ("tgisinternal", false), ("tgconstrrelid", "0"), ("tgconstrindid", "0"),
                ("tgconstraint", "0"), ("tgdeferrable", false), ("tginitdeferred", false), ("tgnargs", 0),
                ("tgattr", ""), ("tgargs", ""), ("tgqual", null), ("tgoldtable", null), ("tgnewtable", null)));
        }

        m.Add("pg_trigger", PgCatalogService.PgTriggerColumns, triggerRows);
        var procRows = new List<Dictionary<string, object?>>();
        foreach (var p in procs)
        {
            string oid = Oid("proc", p.Name);
            string args = string.Join(", ", p.Parameters.Select(static x => $"{x.Name} {x.TypeName}"));
            string types = string.Join(" ", p.Parameters.Select(static x => TypeOid(x.TypeName).ToString(CultureInfo.InvariantCulture)));
            // Issue #901: pg_get_functiondef prints PostgreSQL's shape — CREATE OR REPLACE PROCEDURE with a
            // dollar-quoted body — instead of the engine's own CREATE PROCEDURE … AS BEGIN … END spelling.
            string pgArguments = string.Join(", ", p.Parameters.Select(static x => $"{x.Name.TrimStart('@')} {x.TypeName.ToLowerInvariant()}"));
            m._defs["proc:" + oid] = $"CREATE OR REPLACE PROCEDURE {QName(p.Name)}({pgArguments}) LANGUAGE sql AS $procedure$ {p.Body} $procedure$";
            m._defs["procargs:" + oid] = args;
            // A procedure created in a schema is listed there under its bare name, as a table is (Place).
            procRows.Add(R(("oid", oid), ("proname", QualifiedName.Split(p.Name).LocalName), ("pronamespace", NamespaceOf(p.Name, namespaceOids)), ("proowner", OwnerOid),
                ("prolang", "12"), ("procost", 1), ("prorows", 0), ("provariadic", "0"), ("prosupport", "0"),
                ("prokind", "p"), ("prosecdef", false), ("proleakproof", false), ("proisstrict", false), ("proretset", false),
                ("provolatile", "v"), ("proparallel", "u"), ("pronargs", p.Parameters.Count), ("pronargdefaults", 0),
                ("prorettype", "2278"), ("proargtypes", types), ("proallargtypes", null), ("proargmodes", null),
                ("proargnames", args), ("proargdefaults", null), ("protrftypes", null), ("prosrc", p.Body),
                ("probin", null), ("prosqlbody", null), ("proconfig", null), ("proacl", null)));
        }

        m.Add("pg_proc", PgCatalogService.PgProcColumns, procRows);
        var deps = new List<Dictionary<string, object?>>();
        foreach (var idx in indexes)
        {
            deps.Add(R(("classid", "1259"), ("objid", indexOids[idx.Table + "." + idx.Name]), ("objsubid", 0),
                ("refclassid", "1259"), ("refobjid", tableOids[idx.Table]), ("refobjsubid", 0), ("deptype", "a")));
        }

        foreach (var con in constraints)
        {
            deps.Add(R(("classid", "2606"), ("objid", con["oid"]), ("objsubid", 0),
                ("refclassid", "1259"), ("refobjid", con["conrelid"]), ("refobjsubid", 0), ("deptype", "a")));
        }

        foreach (var tr in triggerRows)
        {
            deps.Add(R(("classid", "2620"), ("objid", tr["oid"]), ("objsubid", 0),
                ("refclassid", "1259"), ("refobjid", tr["tgrelid"]), ("refobjsubid", 0), ("deptype", "a")));
        }

        m.Add("pg_depend", PgCatalogService.PgDependColumns, deps);
        // The engine has no partitions or table inheritance, so no relation has a parent.
        m.Add("pg_inherits", PgCatalogService.PgInheritsColumns, []);
        m.Add("pg_description", PgCatalogService.PgDescriptionColumns, []);
        m.Add("pg_stat_user_tables", PgCatalogService.PgStatUserTablesColumns, []);
        m.Add("pg_enum", ["oid", "enumtypid", "enumsortorder", "enumlabel"], []);
        m.Add("pg_settings", ["name", "setting", "unit", "category", "short_desc", "context", "vartype", "source", "boot_val", "reset_val"], []);
        return m;
    }

    /// <summary>
    /// Adds an <c>information_schema</c> view as a source, under <c>information_schema.&lt;view&gt;</c>, so a query
    /// over it, or one joining it to the pg_catalog tables, runs over its rows like any catalog query.
    /// </summary>
    public void AddInformationSchemaView(string view, IReadOnlyList<string> columns, List<Dictionary<string, object?>> rows) =>
        _tables[InformationSchemaPrefix + view] = new PgCatalogTable
        {
            Columns = [.. columns],
            Rows = rows,
            Types = PgCatalogTypes.For(InformationSchemaPrefix + view, columns),
        };

    /// <summary>The qualifier of the information_schema views' keys in <see cref="Tables"/>.</summary>
    public const string InformationSchemaPrefix = "information_schema.";

    private void Add(string name, string[] columns, List<Dictionary<string, object?>> rows) =>
        _tables[name] = new PgCatalogTable { Columns = [.. columns], Rows = rows, Types = PgCatalogTypes.For(name, columns) };

    /// <summary>
    /// Adds <c>pg_namespace</c>: the three built-in schemas with PostgreSQL's own OIDs, then every schema the database
    /// reports (<see cref="IMetadataProvider.GetSchemas"/>: created, or implied by a table or view name) and every schema
    /// a sequence or a procedure names, with a stable OID derived from the name, so a sequence in a created schema joins to its row.
    /// </summary>
    /// <returns>The namespace OID of each schema, by name.</returns>
    private Dictionary<string, string> AddNamespaces(IMetadataProvider? meta, IReadOnlyList<SequenceInfo> sequences, IReadOnlyList<ProcedureInfo> procedures)
    {
        var oids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["public"] = PublicNamespace,
            ["pg_catalog"] = "11",
            ["information_schema"] = "12387",
        };

        var declared = (meta?.GetSchemas() ?? []).Concat(sequences.Select(static s => s.Schema))
            .Concat(procedures.Select(static p => QualifiedName.Split(p.Name).Schema));
        foreach (var schema in declared.Where(static s => s.Length > 0))
        {
            oids.TryAdd(schema, Oid("namespace", schema));
        }

        Add("pg_namespace", ["oid", "nspname", "nspowner", "nspacl"],
            [.. oids.Select(static n => R(("oid", n.Value), ("nspname", n.Key), ("nspowner", OwnerOid), ("nspacl", null)))]);
        return oids;
    }

    /// <summary>
    /// Adds <c>pg_sequence</c> and the <c>pg_sequences</c> view from the engine's sequences, and returns their
    /// <c>pg_class</c> rows (relkind <c>S</c>). The engine stores only <c>START WITH</c>, <c>INCREMENT BY</c> and the
    /// value last handed out: a sequence is a <c>bigint</c> that neither caches nor cycles, so the bounds are
    /// PostgreSQL's defaults for its direction (1 .. int8 max ascending, int8 min .. -1 descending), widened to take in
    /// a start value outside them, because the engine does not refuse one.
    /// </summary>
    private List<Dictionary<string, object?>> AddSequences(
        IReadOnlyList<SequenceInfo> sequences, Dictionary<string, string> namespaceOids, string owner)
    {
        var classRows = new List<Dictionary<string, object?>>(sequences.Count);
        var sequenceRows = new List<Dictionary<string, object?>>(sequences.Count);
        var viewRows = new List<Dictionary<string, object?>>(sequences.Count);
        foreach (var s in sequences)
        {
            string oid = Oid("sequence", s.Name);
            var (min, max) = SequenceBounds(s);
            var row = ClassRow(oid, s.LocalName, "S", 3, false, false, true);
            row[RelNamespaceColumn] = namespaceOids.GetValueOrDefault(s.Schema, PublicNamespace);
            row["reltuples"] = 1;
            classRows.Add(row);
            sequenceRows.Add(R(("seqrelid", oid), ("seqtypid", "20"), ("seqstart", s.StartWith), ("seqincrement", s.IncrementBy),
                ("seqmax", max), ("seqmin", min), ("seqcache", 1L), ("seqcycle", false)));
            viewRows.Add(R((SchemaNameColumn, s.Schema), ("sequencename", s.LocalName), ("sequenceowner", owner), ("data_type", "bigint"),
                ("start_value", s.StartWith), ("min_value", min), ("max_value", max), ("increment_by", s.IncrementBy),
                ("cycle", false), ("cache_size", 1L), ("last_value", s.CurrentValue)));
        }

        Add("pg_sequence", PgCatalogService.PgSequenceColumns, sequenceRows);
        Add("pg_sequences", PgSequencesColumns, viewRows);
        return classRows;
    }

    private static (long Min, long Max) SequenceBounds(SequenceInfo s) => s.IncrementBy < 0
        ? (long.MinValue, Math.Max(-1L, s.StartWith))
        : (Math.Min(1L, s.StartWith), long.MaxValue);

    private static Dictionary<string, object?> R(params (string Key, object? Value)[] values)
    {
        var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in values) row[key] = value;
        return row;
    }

    private static Dictionary<string, object?> ClassRow(string oid, string name, string kind, int natts, bool hasIndex, bool hasTrig, bool populated) =>
        R(("oid", oid), ("relname", name), (RelNamespaceColumn, PublicNamespace), ("reltype", "0"), ("reloftype", "0"),
            ("relowner", OwnerOid), ("relam", "0"), ("relfilenode", oid), ("reltablespace", "0"), ("relpages", 1),
            ("reltuples", -1), ("relallvisible", 0), ("reltoastrelid", "0"), ("relhasindex", hasIndex), ("relisshared", false),
            ("relpersistence", "p"), ("relkind", kind), ("relnatts", natts), ("relchecks", 0), ("relhasrules", false),
            ("relhastriggers", hasTrig), ("relhassubclass", false), ("relrowsecurity", false), ("relforcerowsecurity", false),
            ("relispopulated", populated), ("relreplident", "d"), ("relispartition", false), ("relrewrite", "0"),
            ("relfrozenxid", "0"), ("relminmxid", "1"), ("relacl", null), ("reloptions", null), ("relpartbound", null));

    /// <summary>
    /// Whether the column has a <c>pg_attrdef</c> row: a declared default, or a computed column's expression. An identity
    /// column has no default of its own in PostgreSQL.
    /// </summary>
    private static bool HasDefault(ColumnInfo c) =>
        c.IsGenerated || (!c.IsIdentity && (c.DefaultExpression is not null || c.DefaultValue is not null));

    /// <summary><c>attidentity</c>: <c>a</c> for GENERATED ALWAYS AS IDENTITY, <c>d</c> for BY DEFAULT, empty otherwise.</summary>
    private static string IdentityKind(ColumnInfo c)
    {
        if (!c.IsIdentity) return "";
        return string.Equals(c.IdentityGeneration, "ALWAYS", StringComparison.OrdinalIgnoreCase) ? "a" : "d";
    }

    /// <summary>
    /// <c>attgenerated</c>: <c>s</c> for a STORED computed column, <c>v</c> for a VIRTUAL one (PostgreSQL 18's code; a
    /// computed column declared without either keyword is virtual, as in SQLite), empty otherwise.
    /// </summary>
    private static string GeneratedKind(ColumnInfo c)
    {
        if (!c.IsGenerated) return "";
        return string.Equals(c.GeneratedStorage, "STORED", StringComparison.OrdinalIgnoreCase) ? "s" : "v";
    }

    private static string DefaultText(ColumnInfo c)
    {
        if (c.IsGenerated && c.GenerationExpression is { Length: > 0 } generated) return generated;
        if (c.DefaultExpression is { Length: > 0 } e) return e;
        return c.DefaultValue switch
        {
            null or DBNull => "NULL",
            string s => "'" + s.Replace("'", "''", StringComparison.Ordinal) + "'",
            bool b => b ? "true" : "false",
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            var v => v.ToString() ?? "NULL",
        };
    }

    /// <summary>
    /// The <c>attnum</c> of each named column, as <c>pg_attribute</c> numbers it (<c>Ordinal + 1</c>), or 0 for a name
    /// the table does not have. It used to be the column's place in the visible list, which differs from its ordinal
    /// when the table keeps a hidden row-id column first (a composite key on directory storage), so <c>conkey</c>
    /// and <c>indkey</c> named the wrong column, or none.
    /// </summary>
    private static string[] Key(IReadOnlyList<ColumnInfo> cols, IReadOnlyList<string> names) =>
        [.. names.Select(name => cols.FirstOrDefault(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } column
            ? (column.Ordinal + 1).ToString(CultureInfo.InvariantCulture)
            : "0")];

    /// <summary>
    /// The name of a table's key index, as PostgreSQL names it: the key constraint's declared name, else
    /// <c>&lt;table&gt;_pkey</c>. The engine reports a single-column key's index under its column's name.
    /// </summary>
    private static string PrimaryKeyIndexName(IMetadataProvider meta, string table) =>
        meta.GetConstraints(table).FirstOrDefault(static c => c.Kind == ConstraintKind.PrimaryKey && c.IsDeclaredName)?.Name
            ?? QualifiedName.Split(table).LocalName + "_pkey";

    private static string? FindIndex(List<Idx> indexes, Dictionary<string, string> oids, string table, IReadOnlyList<string> cols) =>
        indexes.FirstOrDefault(i => i.Table.Equals(table, StringComparison.OrdinalIgnoreCase) && i.Columns.Count == cols.Count &&
            i.Columns.Zip(cols).All(static p => p.First.Equals(p.Second, StringComparison.OrdinalIgnoreCase))) is { } hit
            ? oids[hit.Table + "." + hit.Name] : null;

    private static string Action(string action) => action.ToUpperInvariant() switch
    {
        "CASCADE" => "c", "RESTRICT" => "r", "SET NULL" => "n", "SET DEFAULT" => "d", _ => "a",
    };

    private static string ConstraintDef(ConstraintDescriptor c, string type)
    {
        string cols = string.Join(", ", c.Columns.Select(Q));
        return type switch
        {
            "p" => $"PRIMARY KEY ({cols})",
            "u" => $"UNIQUE ({cols})",
            "f" => $"FOREIGN KEY ({cols}) REFERENCES {QName(c.ReferencedTable ?? "")}" +
                   (c.ReferencedColumns.Count > 0 ? $" ({string.Join(", ", c.ReferencedColumns.Select(Q))})" : "") +
                   (c.OnUpdate == "NO ACTION" ? "" : $" ON UPDATE {c.OnUpdate}") +
                   (c.OnDelete == "NO ACTION" ? "" : $" ON DELETE {c.OnDelete}"),
            _ => $"CHECK ({CheckBody(c.Expression)})",
        };
    }

    /// <summary>
    /// A CHECK constraint's condition alone. The engine keeps a table-level CHECK as written (<c>CHECK (credit &gt;= 0)</c>)
    /// and a column-level one as its condition, so the keyword and the parentheses around the whole condition are
    /// dropped before <c>pg_get_constraintdef</c> wraps it; it used to answer <c>CHECK (CHECK (credit &gt;= 0))</c>.
    /// </summary>
    private static string CheckBody(string? expression)
    {
        var text = expression?.Trim() ?? string.Empty;
        if (text.StartsWith("CHECK", StringComparison.OrdinalIgnoreCase) && text.Length > 5 && !IsNameChar(text[5]))
        {
            text = text[5..].Trim();
        }

        return text.Length >= 2 && text[0] == '(' && ClosesAtEnd(text) ? text[1..^1].Trim() : text;
    }

    private static bool IsNameChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    /// <summary>Whether the parenthesis that opens <paramref name="text"/> is the one that closes it.</summary>
    private static bool ClosesAtEnd(string text)
    {
        int depth = 0;
        for (int i = 0; i < text.Length; i++)
        {
            depth += text[i] switch { '(' => 1, ')' => -1, _ => 0 };
            if (depth == 0)
            {
                return i == text.Length - 1;
            }
        }

        return false;
    }

    private static List<Dictionary<string, object?>> ReadTriggers(IDatabase db, Dictionary<string, string> tableOids)
    {
        var list = new List<Dictionary<string, object?>>();
        try
        {
            foreach (var row in db.ExecuteQuery("SELECT name, tbl_name, sql FROM sqlite_master WHERE type = 'trigger'"))
            {
                string table = row.GetValueOrDefault("tbl_name")?.ToString() ?? "";
                if (tableOids.ContainsKey(table))
                    list.Add(R(("name", row.GetValueOrDefault("name")), (TableWord, table), ("sql", row.GetValueOrDefault("sql"))));
            }
        }
        catch (Exception)
        {
            // No sqlite_master on this provider: no triggers to report.
        }

        return list;
    }

    /// <summary>
    /// The type OID of a column's engine type (<see cref="ColumnInfo.DataType"/>, the <see cref="DataType"/> name) or a
    /// declared parameter type. The engine's <c>Real</c> is a double and <c>Long</c> a 64-bit integer, so they are
    /// <c>float8</c> and <c>int8</c>, as the wire sends their values and <c>information_schema.columns</c> names them.
    /// </summary>
    internal static int TypeOid(string? type) => (type?.ToUpperInvariant()) switch
    {
        "INTEGER" or "INT" or "INT4" or "INT32" => 23, "BIGINT" or "LONG" or "INT8" or "INT64" => 20,
        "SMALLINT" or "INT2" or "INT16" => 21, "FLOAT4" => 700,
        "FLOAT" or "REAL" or "DOUBLE" or "FLOAT8" or "DOUBLE PRECISION" => 701, "DECIMAL" or "NUMERIC" => 1700,
        "BOOLEAN" or "BOOL" => 16, "BLOB" or "BYTEA" or "BINARY" => 17, "TIMESTAMP" or "DATETIME" => 1114,
        "TIMESTAMPTZ" => 1184, "DATE" => 1082, "TIME" => 1083, "UUID" or "GUID" => 2950,
        "JSON" => 114, "JSONB" => 3802, _ => 25,
    };

    /// <summary>The <c>pg_am</c> OID of btree, the access method ordered indexes are reported with.</summary>
    private const string BtreeAmOid = "403";

    /// <summary>The <c>pg_am</c> OID of hash, the access method hash indexes are honestly reported with.</summary>
    private const string HashAmOid = "405";

    /// <summary>
    /// The access method name an index is reported with: hash indexes honestly as <c>hash</c>, every other index kind
    /// as <c>btree</c> (the engine keeps its secondary indexes ordered, and a client that rebuilds the statement reads
    /// the part from <c>USING</c> on).
    /// </summary>
    /// <param name="idx">The index.</param>
    /// <returns><c>btree</c> or <c>hash</c>.</returns>
    private static string IndexMethod(Idx idx) =>
        idx.Method.Equals("HASH", StringComparison.OrdinalIgnoreCase) ? "hash" : "btree";

    /// <summary>The <c>pg_am</c> OID of the access method <paramref name="idx"/> is reported with.</summary>
    /// <param name="idx">The index.</param>
    /// <returns><see cref="BtreeAmOid"/> or <see cref="HashAmOid"/>.</returns>
    private static string IndexMethodOid(Idx idx) =>
        idx.Method.Equals("HASH", StringComparison.OrdinalIgnoreCase) ? HashAmOid : BtreeAmOid;

    /// <summary>
    /// An index as <c>pg_get_indexdef</c> prints it: <c>CREATE [UNIQUE] INDEX name ON schema.table USING m (cols)</c>,
    /// the table always schema-qualified and each name quoted only when PostgreSQL would quote it. The access method is
    /// reported honestly: <c>btree</c> for ordered indexes, <c>hash</c> for hash indexes.
    /// </summary>
    private static string IndexDef(Idx idx)
    {
        var (schema, table) = QualifiedName.Split(idx.Table);
        return $"CREATE {(idx.Unique ? "UNIQUE " : "")}INDEX {QuoteIfNeeded(idx.Name)} ON {QuoteIfNeeded(schema)}.{QuoteIfNeeded(table)} USING {IndexMethod(idx)} ({string.Join(", ", idx.Columns.Select(QuoteIfNeeded))})";
    }

    internal static readonly HashSet<string> ReservedWords = new(StringComparer.Ordinal)
    {
        "all", "analyse", "analyze", "and", "any", "array", "as", "asc", "both", "case", "cast", "check", "collate", "column",
        "constraint", "create", "current_date", "current_time", "current_timestamp", "current_user", "default", "desc",
        "distinct", "do", "else", "end", "except", "false", "fetch", "for", "foreign", "from", "grant", "group", "having",
        "in", "initially", "intersect", "into", "leading", "limit", "localtime", "localtimestamp", "not", "null", "offset",
        "on", "only", "or", "order", "placing", "primary", "references", "returning", "select", "session_user", "some",
        "symmetric", TableWord, "then", "to", "trailing", "true", "union", "unique", "user", "using", "variadic", "when",
        "where", "window", "with",
    };

    /// <summary>Quotes an identifier as PostgreSQL's <c>quote_ident</c> does: only when it is not a plain lower-case word or is reserved.</summary>
    private static string QuoteIfNeeded(string name)
    {
        bool plain = name.Length > 0 && (name[0] is (>= 'a' and <= 'z') or '_')
            && name.All(static c => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '$');
        return plain && !ReservedWords.Contains(name) ? name : Q(name);
    }

    private static string Q(string name) => "\"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    /// <summary>Quotes a registered name part by part, so <c>sales.orders</c> is <c>"sales"."orders"</c>, not one name.</summary>
    private static string QName(string name) => QualifiedName.Format(name, Q);

    /// <summary>The <c>pg_namespace</c> OID of the schema a registered name is in.</summary>
    private static string NamespaceOf(string name, Dictionary<string, string> namespaceOids) =>
        namespaceOids.GetValueOrDefault(QualifiedName.Split(name).Schema, PublicNamespace);

    /// <summary>
    /// Puts a <c>pg_class</c> row in the schema its registered name is in: <c>relname</c> becomes the local name and
    /// <c>relnamespace</c> that schema's OID, as PostgreSQL lists <c>sales.orders</c> as <c>orders</c> in <c>sales</c>.
    /// </summary>
    private static Dictionary<string, object?> Place(Dictionary<string, object?> row, string name, Dictionary<string, string> namespaceOids)
    {
        row["relname"] = QualifiedName.Split(name).LocalName;
        row[RelNamespaceColumn] = NamespaceOf(name, namespaceOids);
        return row;
    }

    internal static string Oid(string kind, string name)
    {
        uint hash = 2166136261;
        foreach (char c in kind + ":" + name)
        {
            hash ^= char.ToLowerInvariant(c);
            hash *= 16777619;
        }

        return (16384u + (hash % 900000000u)).ToString(CultureInfo.InvariantCulture);
    }

    private sealed record Idx(string Table, string Name, bool Unique, bool Primary, List<string> Columns, string Method);
}




