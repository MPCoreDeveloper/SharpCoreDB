// <copyright file="SqlParser.DDL.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using SharpCoreDB.Constants;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using SharpCoreDB.Storage.Hybrid;
using System.Text.RegularExpressions;

/// <summary>
/// SqlParser partial class containing DDL (Data Definition Language) operations:
/// CREATE TABLE, CREATE INDEX, DROP TABLE, DROP INDEX, ALTER TABLE.
/// </summary>
public partial class SqlParser
{
    /// <summary>
    /// Executes CREATE TABLE statement with optional IF NOT EXISTS and STORAGE clause.
    /// Syntax: CREATE TABLE [IF NOT EXISTS] name (columns...) [STORAGE = COLUMNAR|PAGE_BASED]
    /// Default storage mode is determined by DatabaseConfig.StorageEngineType if present,
    /// otherwise COLUMNAR for backward compatibility.
    /// </summary>
    private void ExecuteCreateTable(string sql, string[] parts, IWAL? wal)
    {
        if (this.isReadOnly)
        {
            throw new ReadOnlyDatabaseException("Cannot create table in readonly mode");
        }

        ArgumentNullException.ThrowIfNull(_tableFactory);

        // Detect IF NOT EXISTS clause (same pattern as ExecuteDropTable)
        bool ifNotExists = false;
        string tableName;

        if (parts.Length >= 6 && parts[2].Equals("IF", StringComparison.OrdinalIgnoreCase)
                              && parts[3].Equals("NOT", StringComparison.OrdinalIgnoreCase)
                              && parts[4].Equals("EXISTS", StringComparison.OrdinalIgnoreCase))
        {
            ifNotExists = true;
            tableName = ReadCreateTableName(parts[5]);
        }
        else
        {
            tableName = ReadCreateTableName(parts[2]);
        }

        // IF NOT EXISTS: skip creation when table already exists; without it a duplicate CREATE TABLE is an
        // error, the way SQLite answers "table t already exists". Silently replacing the catalog entry left the
        // old table's data block in place, so the new column metadata and the stored rows disagreed.
        if (this.tables.ContainsKey(tableName))
        {
            if (ifNotExists)
            {
                return;
            }

            throw new InvalidOperationException($"Table '{tableName}' already exists.");
        }

        var colsStart = sql.IndexOf('(');
        var colsEnd = sql.LastIndexOf(')');
        var colsStr = sql.Substring(colsStart + 1, colsEnd - colsStart - 1);
        List<string> colDefs = SplitSqlDefinitions(colsStr);
        var columns = new List<string>();
        var columnTypes = new List<DataType>();
        var isAuto = new List<bool>();
        var primaryKeyIndex = -1;
        
        // ✅ NEW: For Phase 1 DDL features
        var isNotNull = new List<bool>();
        var defaultValues = new List<object?>();
        var uniqueConstraints = new List<List<string>>();
        var foreignKeys = new List<ForeignKeyConstraint>();  // Added for Phase 1.2
        
        // ✅ NEW: For Phase 2 integrity features
        var defaultExpressions = new List<string?>();
        var columnCheckExpressions = new List<string?>();
        var tableCheckConstraints = new List<string>();
        
        // ✅ COLLATE Phase 2: Per-column collation types
        var columnCollations = new List<CollationType>();

        // ✅ Phase 9: Per-column locale names (null for non-Locale collations)
        var columnLocaleNames = new List<string?>();

        // Every column the PRIMARY KEY names — inline (`id INTEGER PRIMARY KEY`) or as a table constraint
        // (`PRIMARY KEY (a, b)`). Resolved after the loop: one column is the table's key; several are a composite key.
        var primaryKeyColumns = new List<string>();

        // ✅ FIX: Determine default storage modefrom DatabaseConfig if present
        // This ensures encrypted PageBased databases create tables with PageBased mode
        var storageMode = this.config?.StorageEngineType switch
        {
            StorageEngineType.PageBased => StorageMode.PageBased,
            StorageEngineType.Columnar => StorageMode.Columnar,
            StorageEngineType.AppendOnly => StorageMode.Columnar, // AppendOnly uses Columnar mode
            _ => StorageMode.Columnar // Default for backward compatibility
        };
        
        // Parse explicit STORAGE clause (overrides config default)
        var afterParenIndex = colsEnd + 1;
        if (afterParenIndex < sql.Length)
        {
            var remainingSQL = sql.Substring(afterParenIndex).Trim().ToUpperInvariant();
            if (remainingSQL.StartsWith("STORAGE"))
            {
                // Extract: STORAGE = COLUMNAR|PAGE_BASED
                var storageParts = remainingSQL.Split('=', StringSplitOptions.RemoveEmptyEntries);
                if (storageParts.Length >= 2)
                {
                    var modeStr = storageParts[1].Trim();
                    storageMode = modeStr switch
                    {
                        "COLUMNAR" => StorageMode.Columnar,
                        "PAGE_BASED" => StorageMode.PageBased,
                        "HYBRID" => StorageMode.Hybrid,
                        _ => throw new InvalidOperationException(
                            $"Invalid storage mode '{modeStr}'. Valid modes: COLUMNAR, PAGE_BASED, HYBRID")
                    };
                }
            }
        }

        for (int i = 0; i < colDefs.Count; i++)
        {
            // A table constraint may carry a name (`CONSTRAINT pk_t PRIMARY KEY (a, b)`, as EF Core migrations write
            // it). SQLite uses the name only in messages; it is dropped here. Up to 2.1.4 such a definition was read
            // as a column called CONSTRAINT.
            var def = StripConstraintName(colDefs[i]);
            var defUpper = def.ToUpperInvariant();

            // A table-level PRIMARY KEY (a, b). Up to 2.1.4 it was read as a column called PRIMARY that became the
            // primary key — always NULL, so a second row was a key violation and the table held one row.
            if (TableLevelPrimaryKeyRegex.IsMatch(def))
            {
                primaryKeyColumns.AddRange(ParseUniqueConstraintColumns(def));
                continue;
            }

            if (defUpper.StartsWith("UNIQUE", StringComparison.OrdinalIgnoreCase))
            {
                var uniqueColumns = ParseUniqueConstraintColumns(def);
                if (uniqueColumns.Count > 0)
                {
                    uniqueConstraints.Add(uniqueColumns);
                }
                continue;
            }

            if (defUpper.StartsWith("CHECK", StringComparison.OrdinalIgnoreCase))
            {
                tableCheckConstraints.Add(def);
                continue;
            }

            if (defUpper.StartsWith("FOREIGN KEY", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var partsDef = def.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (partsDef.Length == 0)
            {
                continue; // an empty definition cannot declare a column
            }

            var colName = ReadColumnName(def);

            // ✅ SQLite affinity: the whole declared type decides the column type, so a size argument
            // is stripped (VARCHAR(255) → VARCHAR) and multi-word types (DOUBLE PRECISION,
            // UNSIGNED BIG INT) stay intact. No type token at all is legal in SQLite.
            var declaredType = SqlTypeAffinity.ExtractDeclaredType(partsDef);

            var isPrimary = defUpper.Contains("PRIMARY") && defUpper.Contains("KEY");
            var isAutoGen = defUpper.Contains("AUTO");
            var isNotNullCol = defUpper.Contains("NOT NULL");
            var isUniqueCol = defUpper.Contains("UNIQUE");

            // ✅ COLLATE Phase 2 + Phase 9: Parse COLLATE clause from column definition
            var collation = CollationType.Binary; // default
            string? localeName = null;
            var collateIdx = def.IndexOf("COLLATE", StringComparison.OrdinalIgnoreCase);
            if (collateIdx >= 0)
            {
                var collateRemainder = def[(collateIdx + 7)..].Trim();
                var collateSpec = ExtractCollationSpec(collateRemainder);
                (collation, localeName) = ParseCollationSpec(collateSpec);
            }
            
            columns.Add(colName);

            // ✅ FIX: one shared affinity resolver for every declared type (see SqlTypeAffinity).
            // This used to be a local map that recognised canonical names only, so DOUBLE/FLOAT
            // (SQLite: REAL affinity) and INT/SMALLINT (SQLite: INTEGER affinity) became TEXT columns.
            // ✅ Known Issue 6: the opt-in UseSqliteIntegerAffinity still maps the INTEGER affinity
            // bucket to Int64 instead of Int32; the default keeps the historical Int32 mapping.
            var useSqliteAffinity = this.config?.UseSqliteIntegerAffinity ?? false;
            var colType = SqlTypeAffinity.Resolve(declaredType, useSqliteAffinity);

            // Parse inline CHECK constraint: e.g. "price REAL CHECK (price > 0)". One shared reader (SqlCheckClause) so
            // both storage layouts agree on the expression — including a nested call such as
            // `CHECK (length(code) = 3)`, which a regex that stops at the first ')' truncated.
            var colCheckExpr = SqlCheckClause.TryRead(def);
            columnTypes.Add(colType);
            isAuto.Add(isAutoGen);
            // An inline PRIMARY KEY is NOT NULL in this model, as single-file storage already records it. The
            // metadata contract (issue #546) reports nullability from these flags, so the two storage modes must
            // agree for the same DDL; directory storage does not enforce NOT NULL, so this is a metadata-only bit.
            isNotNull.Add(isNotNullCol || isPrimary);

            // A declared DEFAULT is read once, by the shared reader both storage layouts use (issue #546: this
            // column loop stored null unconditionally, so a default was silently ignored on every insert).
            SqlDefaultClause.TryRead(def, out var declaredDefault, out var declaredDefaultExpression);
            defaultValues.Add(declaredDefault);
            defaultExpressions.Add(declaredDefaultExpression);
            columnCheckExpressions.Add(colCheckExpr); // Phase 2: Column CHECK constraints
            columnCollations.Add(collation); // ✅ COLLATE Phase 2
            columnLocaleNames.Add(localeName); // ✅ Phase 9
            
            if (isPrimary)
            {
                primaryKeyColumns.Add(colName);
            }

            if (isUniqueCol)
            {
                uniqueConstraints.Add([colName]);
            }

            // A column-level REFERENCES is a foreign key, exactly like the table-level FOREIGN KEY form. Up to this
            // change only the table-level form was read, so `customer_id INTEGER REFERENCES customers(id)` silently
            // dropped the constraint — no referential metadata, no ON DELETE/UPDATE rule (found while filling
            // information_schema.referential_constraints for issue #546).
            var definitionTokens = def.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            int referencesIndex = Array.FindIndex(
                definitionTokens,
                token => token.Equals("REFERENCES", StringComparison.OrdinalIgnoreCase));
            if (referencesIndex >= 0)
            {
                var synthetic = $"FOREIGN KEY ({colName}) " + string.Join(' ', definitionTokens[referencesIndex..]);
                var inlineForeignKey = ParseForeignKeyFromString(synthetic);
                if (inlineForeignKey is not null)
                {
                    foreignKeys.Add(inlineForeignKey);
                }
            }
        }

        primaryKeyIndex = ResolvePrimaryKey(primaryKeyColumns, columns, uniqueConstraints);

        // ✅ AUTO-ROWID: When no explicit PRIMARY KEY is defined, inject a hidden
        // _rowid column using ULID type. This ensures every table has a primary key
        // for efficient DELETE/UPDATE operations on the columnar engine, and follows
        // the SQLite rowid pattern (hidden by default, queryable via SELECT _rowid).
        bool hasInternalRowId = false;
        if (primaryKeyIndex < 0)
        {
            // Insert _rowid as the FIRST column (index 0) so all user columns shift by 1
            columns.Insert(0, PersistenceConstants.InternalRowIdColumnName);
            columnTypes.Insert(0, DataType.Ulid);
            isAuto.Insert(0, true);        // Auto-generated via Ulid.NewUlid()
            isNotNull.Insert(0, true);     // Never null
            defaultValues.Insert(0, null); // Generated, not defaulted
            defaultExpressions.Insert(0, null);
            columnCheckExpressions.Insert(0, null);
            columnCollations.Insert(0, CollationType.Binary);
            columnLocaleNames.Insert(0, null);

            primaryKeyIndex = 0;           // _rowid is now the PK
            hasInternalRowId = true;
        }

        // ✅ NEW: Parse FOREIGN KEY constraints (Phase 1.2)
        // Look for FOREIGN KEY definitions in the column definitions
        foreignKeys.AddRange(colDefs
            .Select(StripConstraintName)
            .Where(def => def.Trim().ToUpper().StartsWith("FOREIGN KEY"))
            .Select(def => ParseForeignKeyFromString(def.Trim()))
            .Where(fk => fk is not null));

        var rowRefColumns = columns
            .Where((_, index) => columnTypes[index] == DataType.RowRef)
            .ToList();

        foreach (var rowRefColumn in rowRefColumns)
        {
            if (!foreignKeys.Any(fk => fk.ColumnName.Equals(rowRefColumn, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(
                    $"ROWREF column '{rowRefColumn}' requires a FOREIGN KEY constraint.");
            }
        }

        // ✅ NEW: Choose file extension based on storage mode
        var fileExtension = storageMode == StorageMode.PageBased 
            ? ".pages" 
            : PersistenceConstants.TableFileExtension;
        var dataFilePath = Path.Combine(this.dbPath, tableName + fileExtension);

        // ✅ CRITICAL FIX: Complete cleanup of existing table + indexes + data file
        if (this.tables.TryGetValue(tableName, out var existingTable))
        {
            // 🔥 PERFORMANCE CRITICAL: Clear ALL indexes FIRST to prevent reading stale data
            existingTable.ClearAllIndexes();
            
            // Remove from dictionary and dispose to release file handles
            this.tables.Remove(tableName);
            
            if (existingTable is IDisposable disposable)
            {
                disposable.Dispose();
            }
            
            // ✅ IMPROVED: Retry file deletion with validation and exponential backoff
            // This defense-in-depth approach handles edge cases on slow machines or antivirus interference
            foreach (var ext in new[] { PersistenceConstants.TableFileExtension, ".pages", ".pages.freelist" })
            {
                var fileToDelete = Path.Combine(this.dbPath, tableName + ext);
                if (File.Exists(fileToDelete))
                {
                    bool deleted = false;
                    
                    // Retry with exponential backoff (5 attempts over ~1.5 seconds max)
                    for (int attempt = 0; attempt < 5 && !deleted; attempt++)
                    {
                        try
                        {
                            // ✅ VALIDATION: verify the file can still be opened with the sharing a delete
                            // needs — deliberately NOT FileShare.None (see the DROP TABLE path below: an
                            // exclusive open is refused by any live handle, including SharpCoreDB's own
                            // cached at-rest read handle, while File.Delete would succeed).
                            using (var testStream = new FileStream(
                                fileToDelete, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
                            {
                                // If we can open it with delete sharing, the delete below can proceed.
                            }
                            
                            File.Delete(fileToDelete);
                            deleted = true;
                        }
                        catch (IOException) when (attempt < 4)
                        {
                            // File still locked - wait with exponential backoff
                            // 10, 20, 40, 80, 160 ms (total: 310ms max)
                            int delayMs = 10 * (1 << attempt);
                            System.Threading.Thread.Sleep(delayMs);
                        }
                        catch (UnauthorizedAccessException) when (attempt < 4)
                        {
                            // Permission issue (rare) - linear backoff
                            System.Threading.Thread.Sleep(50 * (attempt + 1));
                        }
                    }
                    
                    // ✅ VALIDATION: Verify deletion succeeded
                    if (!deleted && File.Exists(fileToDelete))
                    {
                        throw new InvalidOperationException(
                            $"Failed to delete '{fileToDelete}' after 5 attempts. " +
                            "File may be locked by another process or antivirus software.");
                    }
                }
            }
        }
        
        // ✅ ALWAYS use FileMode.Create to guarantee 0-byte file
        using (var fs = File.Create(dataFilePath))
        {
            fs.Flush(true); // Force flush to disk
        }
        
        // ✅ VALIDATION: Verify file is truly empty
        var fileInfo = new FileInfo(dataFilePath);
        if (fileInfo.Length != 0)
        {
            throw new InvalidOperationException(
                $"Failed to create empty data file for table '{tableName}'. " +
                $"File '{dataFilePath}' has {fileInfo.Length} bytes instead of 0.");
        }
        
        // Create brand new table with clean state — use the factory so the storage coupling
        // is contained to the factory implementation rather than spread through DDL logic.
        var table = _tableFactory.CreateTable(tableName, this.isReadOnly, this.config);

        // Populate all schema fields via a single ApplySchema call.
        // This works for both directory-mode (Table) and single-file (SingleFileTable) without
        // any cast to a concrete type.
        table.ApplySchema(new TableSchemaDefinition
        {
            Columns = columns,
            ColumnTypes = columnTypes,
            IsAuto = isAuto,
            PrimaryKeyIndex = primaryKeyIndex,
            HasInternalRowId = hasInternalRowId,
            DataFilePath = dataFilePath,
            StorageMode = storageMode,
            IsNotNull = isNotNull,
            DefaultValues = defaultValues,
            UniqueConstraints = uniqueConstraints,
            ForeignKeys = foreignKeys,
            DefaultExpressions = defaultExpressions,
            ColumnCheckExpressions = columnCheckExpressions,
            TableCheckConstraints = tableCheckConstraints,
            ColumnCollations = columnCollations,
            ColumnLocaleNames = columnLocaleNames,
        });

        // A UNIQUE column gets an automatic unique index, as SQLite's sqlite_autoindex_…: it is what enforces the
        // constraint. Up to 2.1.4 the constraint was stored and never checked.
        if (table is SharpCoreDB.DataStructures.Table createdTable)
        {
            createdTable.EnsureUniqueConstraintIndexes();
        }

        table.Name = tableName;

        // B7+: new columnar tables with an explicitly declared PRIMARY KEY default to the fixed-width
        // record layout (DatabaseConfig.AutoFixedWidthRecords, default true) so keyed UPDATE/DELETE
        // become in-place overwrites. Tables without a declared PK (which get the hidden _rowid
        // fallback) keep the legacy variable-length records. The per-table flag is persisted in
        // metadata, so existing tables are never rewritten and FixedWidthRecordLayout stays the
        // explicit force/auto-migrate switch. Applies to directory-mode (Columnar) tables only —
        // PageBased tables and the single-file (.scdb) layout are untouched by this default.
        if (table is Table fixedWidthCandidate &&
            primaryKeyIndex >= 0 &&
            !hasInternalRowId &&
            storageMode == StorageMode.Columnar &&
            !fixedWidthCandidate.IsFixedWidthRecords &&
            (this.config?.AutoFixedWidthRecords ?? true))
        {
            fixedWidthCandidate.IsFixedWidthRecords = true;
        }

        this.tables[tableName] = table;

        // ✅ NEW: Wire database reference so Table.Insert can call SetLastInsertRowId / RecordBatchInsert
        // This enables correct generated-key propagation for EF Core and SQLite-compatible last_insert_rowid()
        (table as Table)?.SetDatabase(this.Database);

        // ✅ CRITICAL: Initialize storage engine IMMEDIATELY after creating table
        // This ensures the engine is ready before any INSERT/SELECT operations
        table.InitializeStorageEngine();

        wal?.Log(sql);
        
        // ✅ NEW: Only create indexes for columnar mode (page-based uses B-trees)
        // ⚠️ GATED (2026-09-24, session 42). This block ran UNCONDITIONALLY, which made
        // DatabaseConfig.EnableHashIndexes a **dead property**: declared at DatabaseConfig.cs:337, set to
        // `true` in six presets, in four test files, and by the benchmark harness's own
        // `SHARPCOREDB_HASH_INDEXES` override (Program.cs:1267) — and **read by nobody**. Setting it to
        // `false` changed nothing, so a session had already built the dial and the dial was inert.
        //
        // Why it matters beyond tidiness: auto-creating a hash index on EVERY column is what makes a
        // `SET <any column> = …` pay a hash-index remove + add per row (Table.CRUD.cs:2546-2574) and what
        // makes a row DELETE maintain an index per column — on a Columnar table where SQLite has no such
        // indexes at all. That is the one lever the measurements point at for the UPDATE and DELETE
        // deficits, and until this gate existed there was no way to measure it. `null`/`true` is the
        // product default, so no existing caller changes behaviour.
        if (storageMode == StorageMode.Columnar && (this.config?.EnableHashIndexes ?? true))
        {
            // ✅ §9 row 5 (owner-decided 2026-09-26, implemented 2026-09-26/session 71): registration is
            // ON DEMAND. Only a user-declared PRIMARY KEY is registered up front — it is the canonical
            // point-lookup key. Every other column registers itself the first time an operation actually
            // filters on it (Table.EnsureAutoHashIndexRegistered, called by every lookup gate), and that is
            // what stops a write from maintaining an index per column the workload never filters on:
            // EnsureAllRegisteredIndexesLoaded (Table.Indexing.cs) loads every REGISTERED index before a
            // write on the append/Columnar engines, so the previous eager set was the measured 20.000
            // index-maint calls per 10.000 updates on the five-column `docs` shape.
            //
            // The hidden `_rowid` fallback is deliberately NOT registered here: only PK-less tables get it,
            // the PK B-tree already serves its point lookups (TrySelectIndexedPointLookup routes PK columns
            // there), and no user query filters on it — so registering it would be per-write cost with no
            // lookup benefit.
            if (primaryKeyIndex >= 0 && !hasInternalRowId)
            {
                table.EnsureAutoHashIndexRegistered(table.Columns[primaryKeyIndex]);
            }
        }
    }

    /// <summary>
    /// Reads the table name of a <c>CREATE TABLE</c> statement: a quoted name loses its quotes (<c>[notes]</c> →
    /// <c>notes</c>) and a name with its column list attached (<c>notes(id INTEGER)</c>) loses the list. The
    /// catalog is keyed by the bare name, which is what every later statement resolves — the INSERT path reads
    /// its target through <see cref="SqlIdentifierScanner.IdentifierText"/>.
    /// <para>
    /// This used to take the token verbatim, so <c>CREATE TABLE [notes] (…)</c> — the shape linq2db's SQLite
    /// dialect, EF Core and most generators emit — registered the table as <c>[notes]</c>, and the next
    /// <c>INSERT INTO [notes] …</c> on that connection threw <em>Table notes does not exist</em>. Found while
    /// reproducing issue #497: a LINQ to DB model over a directory-mode database (<c>Data Source=probe.db</c>,
    /// i.e. no <c>.scdb</c> extension) created its table and then could not insert a single row.
    /// </para>
    /// </summary>
    /// <param name="token">The table-name token as split out of the statement.</param>
    /// <returns>The name the catalog is keyed by, validated as one path segment (<see cref="TableNameRules"/>).</returns>
    private static string ReadCreateTableName(string token)
    {
        var parenIndex = token.IndexOf('(');
        var name = parenIndex >= 0 ? token[..parenIndex] : token;
        return TableNameRules.Validate(SqlIdentifierScanner.IdentifierText(name.AsSpan()));
    }

    /// <summary>
    /// Reads the column name from a column definition (<c>[id] INTEGER NOT NULL</c> → <c>id</c>). The name is an
    /// identifier: it may be quoted — <c>[…]</c>, <c>"…"</c> or <c>`…`</c> — and a quoted name may contain spaces,
    /// so it is read as one token instead of "the text up to the first space". Without this the catalog stored the
    /// quoting: <c>CREATE TABLE notes ([id] INTEGER, [body] TEXT)</c> registered the columns as <c>[id]</c> and
    /// <c>[body]</c>, and every statement that named them as SQL does (<c>INSERT INTO notes (id, body) …</c>)
    /// resolved nothing — <c>table.ColumnTypes[IndexOf("id")]</c> is an index of <c>-1</c> and threw
    /// <see cref="ArgumentOutOfRangeException"/>. Part of issue #497: quoted identifiers are what linq2db's SQLite
    /// dialect, EF Core and most generators emit.
    /// </summary>
    /// <param name="definition">A column definition as split out of the statement.</param>
    /// <returns>The column name the catalog is keyed by.</returns>
    private static readonly Regex TableLevelPrimaryKeyRegex = new(
        @"^\s*PRIMARY\s+KEY\s*\(",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private static readonly Regex ConstraintNameRegex = new(
        @"^\s*CONSTRAINT\s+(?:""[^""]*""|\[[^\]]*\]|`[^`]*`|[A-Za-z_][\w$]*)\s+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    /// <summary>Drops a leading <c>CONSTRAINT name</c> from a table-constraint definition.</summary>
    private static string StripConstraintName(string definition)
    {
        var match = ConstraintNameRegex.Match(definition);
        return match.Success ? definition[match.Length..] : definition;
    }

    /// <summary>
    /// Resolves the declared PRIMARY KEY columns to the table's key column. One column is the key. Several — a
    /// table-level <c>PRIMARY KEY (a, b)</c>, or <c>PRIMARY KEY</c> written on more than one column, which is how EF
    /// Core's <c>EnsureCreated</c> declares a composite key — are a composite key: as in a SQLite rowid table, the
    /// table keeps its row id as the storage key and the composite key is enforced as a UNIQUE constraint over all
    /// its columns. Up to 2.1.4 the last of several inline PRIMARY KEY columns silently became the whole key, so rows
    /// that differed only in the other key columns were refused as duplicates.
    /// </summary>
    /// <returns>The index of the single key column, or <c>-1</c> when there is none (or the key is composite).</returns>
    private static int ResolvePrimaryKey(List<string> primaryKeyColumns, List<string> columns, List<List<string>> uniqueConstraints)
    {
        var resolved = new List<string>(primaryKeyColumns.Count);
        foreach (var name in primaryKeyColumns)
        {
            var column = columns.Find(c => c.Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"PRIMARY KEY names column '{name}', which the table does not have");
            if (!resolved.Contains(column, StringComparer.OrdinalIgnoreCase))
            {
                resolved.Add(column);
            }
        }

        if (resolved.Count == 1)
        {
            return columns.IndexOf(resolved[0]);
        }

        if (resolved.Count > 1)
        {
            uniqueConstraints.Add(resolved);
        }

        return -1;
    }

    private static string ReadColumnName(string definition)
    {
        if (SqlIdentifierScanner.TryReadIdentifier(definition, 0, out int start, out int end))
        {
            return SqlIdentifierScanner.IdentifierText(definition.AsSpan(start, end - start));
        }

        int space = definition.IndexOf(' ', StringComparison.Ordinal);
        return space < 0 ? definition.Trim() : definition[..space];
    }

    /// <summary>
    /// Executes CREATE INDEX statement.
    /// ENHANCED: Supports BTREE and HASH index types, UNIQUE indexes, and IF NOT EXISTS clause.
    /// Syntax: CREATE [UNIQUE] INDEX [IF NOT EXISTS] idx_name ON table(column) [USING BTREE|HASH]
    /// </summary>
    private void ExecuteCreateIndex(string sql, string[] parts, IWAL? wal)
    {
        if (this.isReadOnly)
        {
            throw new ReadOnlyDatabaseException("Cannot create index in readonly mode");
        }

        // Parse: CREATE [UNIQUE] INDEX [IF NOT EXISTS] idx_name ON table_name (column_name) [USING BTREE|HASH]
        var onIdx = Array.FindIndex(parts, p => p.Equals("ON", StringComparison.OrdinalIgnoreCase));
        if (onIdx < 0)
        {
            throw new InvalidOperationException("CREATE INDEX requires ON clause");
        }

        // Determine UNIQUE and IF NOT EXISTS flags
        var isUnique = parts.Length > 1 && parts[1].Equals("UNIQUE", StringComparison.OrdinalIgnoreCase);
        bool ifNotExists = false;
        int indexNamePosition;
        
        // Determine index name position based on UNIQUE and IF NOT EXISTS
        if (isUnique)
        {
            // CREATE UNIQUE INDEX [IF NOT EXISTS] idx_name
            if (parts.Length >= 7 && parts[3].Equals("IF", StringComparison.OrdinalIgnoreCase)
                && parts[4].Equals("NOT", StringComparison.OrdinalIgnoreCase)
                && parts[5].Equals("EXISTS", StringComparison.OrdinalIgnoreCase))
            {
                ifNotExists = true;
                indexNamePosition = 6;
            }
            else
            {
                indexNamePosition = 3;
            }
        }
        else
        {
            // CREATE INDEX [IF NOT EXISTS] idx_name
            if (parts.Length >= 6 && parts[2].Equals("IF", StringComparison.OrdinalIgnoreCase)
                && parts[3].Equals("NOT", StringComparison.OrdinalIgnoreCase)
                && parts[4].Equals("EXISTS", StringComparison.OrdinalIgnoreCase))
            {
                ifNotExists = true;
                indexNamePosition = 5;
            }
            else
            {
                indexNamePosition = 2;
            }
        }
        
        if (indexNamePosition >= parts.Length)
        {
            throw new InvalidOperationException("CREATE INDEX requires an index name");
        }
        
        var indexName = parts[indexNamePosition];

        // Extract table name - handle case where parenthesis is attached (e.g., "users(email)")
        var tableNameRaw = parts[onIdx + 1];
        var parenIdx = tableNameRaw.IndexOf('(');
        var tableName = parenIdx >= 0 ? tableNameRaw.Substring(0, parenIdx) : tableNameRaw;
        tableName = tableName.Trim('"', '[', ']', '`', '\'');
        
        if (!this.tables.ContainsKey(tableName))
        {
            throw new InvalidOperationException($"Table {tableName} does not exist");
        }

        // Extract column name from parentheses
        var columnStart = sql.IndexOf('(');
        var columnEnd = sql.IndexOf(')');
        if (columnStart < 0 || columnEnd < 0)
        {
            throw new InvalidOperationException("CREATE INDEX requires column name in parentheses");
        }

        var columnName = sql.Substring(columnStart + 1, columnEnd - columnStart - 1).Trim();
        
        // ✅ IF NOT EXISTS: Skip creation if index already exists
        // Check both index name and column name using the new HasIndex method
        var table = this.tables[tableName];
        
        if (ifNotExists && table.HasIndex(indexName))
        {
            return; // Silently skip - index already exists
        }

        // ✅ Determine index type (BTREE or HASH)
        // Default to HASH for backward compatibility, use BTREE if specified
        var indexType = IndexType.Hash; // Default
        
        // Check for USING clause after closing parenthesis
        var afterParenIndex = columnEnd + 1;
        if (afterParenIndex < sql.Length)
        {
            var remainingSQL = sql.Substring(afterParenIndex).Trim().ToUpperInvariant();
            if (remainingSQL.StartsWith("USING"))
            {
                if (remainingSQL.Contains("BTREE"))
                {
                    indexType = IndexType.BTree;
                }
                else if (remainingSQL.Contains("HASH"))
                {
                    indexType = IndexType.Hash;
                }
            }
            // Also support shorthand: CREATE INDEX ... BTREE ON ...
            else if (sql.Contains("BTREE", StringComparison.OrdinalIgnoreCase))
            {
                indexType = IndexType.BTree;
            }
        }

        // Create the appropriate index type with uniqueness constraint
        // The definition is recorded through one path that also registers the engine index, so the catalogue and the
        // load-time replay cannot drift from the engine.
        table.RegisterIndexDefinition(new PersistedIndexDto
        {
            Name = indexName,
            Columns = [columnName],
            Kind = indexType == IndexType.BTree ? PersistedIndexDto.BTreeKind : PersistedIndexDto.HashKind,
            IsUnique = isUnique,
            Sql = sql,
        });
        
        wal?.Log(sql);
    }

    /// <summary>
    /// Executes DROP TABLE statement.
    /// </summary>
    private void ExecuteDropTable(string[] parts, string sql, IWAL? wal)
    {
        if (this.isReadOnly)
            throw new ReadOnlyDatabaseException("Cannot drop table in readonly mode");
        
        bool ifExists = false;
        string tableName;
        
        if (parts.Length >= 5 && parts[2].ToUpper() == "IF" && parts[3].ToUpper() == "EXISTS")
        {
            ifExists = true;
            tableName = parts[4];
        }
        else
        {
            tableName = parts[2];
        }
        
        if (!this.tables.ContainsKey(tableName))
        {
            if (ifExists)
                return;
            throw new InvalidOperationException($"Table {tableName} does not exist");
        }

        // ✅ FK dependency check: Ensure no other tables reference this table
        foreach (var otherTable in this.tables.Values)
        {
            if (otherTable.Name != tableName)
            {
                foreach (var fk in otherTable.ForeignKeys)
                {
                    if (fk.ReferencedTable == tableName)
                    {
                        throw new InvalidOperationException(
                            $"Cannot drop table '{tableName}' because it is referenced by foreign key in table '{otherTable.Name}' (column '{fk.ColumnName}')");
                    }
                }
            }
        }
        
        var table = this.tables[tableName];
        var dataFile = table.DataFile;

        // ✅ Buffered append mode: the data file is deleted below, so any row still in the append buffer
        // must be on disk first — otherwise the buffer would flush later and RECREATE a file the user
        // just dropped. Flushing a table that is about to disappear is harmless. (No-op by default.)
        table.Flush();

        // 🔥 CRITICAL: Clear ALL indexes FIRST to prevent any references to data
        table.ClearAllIndexes();
        
        // Remove from dictionary and dispose to release file handles
        this.tables.Remove(tableName);
        
        if (table is IDisposable disposable)
        {
            disposable.Dispose();
        }

        // The storage layer caches per-path handles and memos (a FileShare.Delete read handle, the header
        // probe, the write-encryption decision). They outlive this Table object, and on Windows the cached
        // handle keeps the file being deleted below alive - so a later CREATE TABLE + INSERT at the same path
        // read the dropped row (measured; the handle must go before the delete).
        (table as Table)?.InvalidateDataFileHandles();
        
        // ✅ OPTIMIZED: Same retry pattern as CREATE TABLE for consistency
        // PageManager.Dispose() now guarantees synchronous file handle closure
        if (File.Exists(dataFile))
        {
            bool deleted = false;
            
            // Retry with exponential backoff (5 attempts over ~310ms max)
            for (int attempt = 0; attempt < 5 && !deleted; attempt++)
            {
                try
                {
                    // ✅ VALIDATION: verify the file can still be opened with the sharing a delete needs.
                    // Deliberately NOT FileShare.None: on Windows any live handle — including the read
                    // handle SharpCoreDB itself caches for at-rest record files — refuses an exclusive
                    // open, so the probe failed for the DEFAULT configuration (encrypted records) with
                    // "file is being used by another process" even though File.Delete below succeeds.
                    // Genuine locks still throw here and are retried by the loop below.
                    using (var testStream = new FileStream(
                        dataFile, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
                    {
                        // If we can open it with delete sharing, the delete below can proceed.
                    }
                    
                    File.Delete(dataFile);
                    deleted = true;
                }
                catch (IOException) when (attempt < 4)
                {
                    // File still locked - wait with exponential backoff
                    // 10, 20, 40, 80, 160 ms (total: 310ms max)
                    int delayMs = 10 * (1 << attempt);
                    System.Threading.Thread.Sleep(delayMs);
                }
                catch (UnauthorizedAccessException) when (attempt < 4)
                {
                    // Permission issue (rare) - linear backoff
                    System.Threading.Thread.Sleep(50 * (attempt + 1));
                }
            }
            
            // ✅ VALIDATION: Verify deletion succeeded
            if (!deleted && File.Exists(dataFile))
            {
                throw new InvalidOperationException(
                    $"Failed to delete data file '{dataFile}' after DROP TABLE. " +
                    "File may be locked by another process or antivirus software.");
            }
        }
        
        wal?.Log(sql);
    }

    /// <summary>
    /// Executes DROP INDEX statement.
    /// FIXED: Now correctly handles named indexes (e.g., DROP INDEX idx_email).
    /// </summary>
    private void ExecuteDropIndex(string[] parts, string sql, IWAL? wal)
    {
        bool ifExists = false;
        string indexName;
        
        if (parts.Length >= 5 && parts[2].ToUpper() == "IF" && parts[3].ToUpper() == "EXISTS")
        {
            ifExists = true;
            indexName = parts[4];
        }
        else
        {
            indexName = parts[2];
        }
        
        // 🔥 CRITICAL FIX: Search ALL tables and use RemoveHashIndex which supports index names
        // Previously used HasHashIndex which only checked column names
        // The declared definitions are the source: dropping by name removes the record and the engine registration.
        bool found = this.tables.Values.Any(table => table.RemoveIndexDefinition(indexName));
        
        if (!found && !ifExists)
            throw new InvalidOperationException($"{indexName} is not a table index.");
        
        if (found)
        {
            wal?.Log(sql);
        }
    }

    /// <summary>
    /// Executes ALTER TABLE statement.
    /// </summary>
    private void ExecuteAlterTable(string[] parts, string sql, IWAL? wal)
    {
        var tableName = parts[2].Trim('"', '[', ']', '`', '\'');
        if (!this.tables.ContainsKey(tableName))
            throw new InvalidOperationException($"Table {tableName} does not exist");
        
        var table = this.tables[tableName];
        
        if (parts.Length > 4 && parts[3].ToUpper() == "RENAME" && parts[4].ToUpper() == "TO")
        {
            // The target name arrives from the statement and becomes `<name>.dat` inside the database directory, so it
            // is quote-stripped like every other identifier and then refused if it would resolve outside that
            // directory — `..\..\x` via SQL is a real traversal sink (S2083), not a host-configured path.
            var newName = TableNameRules.Validate(SqlIdentifierScanner.IdentifierText(parts[5].AsSpan()));
            
            if (this.tables.ContainsKey(newName))
                throw new InvalidOperationException($"Table {newName} already exists");
            
            // FIXED: Store old file path before modifying table
            var oldFile = table.DataFile;
            var newFile = Path.Combine(this.dbPath, newName + PersistenceConstants.TableFileExtension);
            
            // FIXED: Verify source file exists
            if (!File.Exists(oldFile))
            {
                throw new InvalidOperationException(
                    $"Cannot rename table '{tableName}': data file '{oldFile}' does not exist");
            }
            
            // FIXED: If target file exists, delete it first (should not happen in normal operation)
            if (File.Exists(newFile))
            {
                try
                {
                    File.Delete(newFile);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException(
                        $"Cannot rename table to '{newName}': target file '{newFile}' exists and cannot be deleted: {ex.Message}", 
                        ex);
                }
            }
            
            // FIXED: Update table metadata BEFORE file rename to maintain consistency
            table.Name = newName;
            table.DataFile = newFile;
            
            // FIXED: Remove old name from dictionary and add new name BEFORE file operations
            this.tables.Remove(tableName);
            this.tables[newName] = table;
            
            // FIXED: Rename file with retry logic for robustness
            bool renamed = false;
            Exception? lastException = null;
            
            for (int attempt = 0; attempt < 3 && !renamed; attempt++)
            {
                try
                {
                    File.Move(oldFile, newFile);
                    renamed = true;
                }
                catch (IOException ex) when (attempt < 2)
                {
                    lastException = ex;
                    // File may be temporarily locked - wait and retry
                    System.Threading.Thread.Sleep(100 * (attempt + 1));
                }
            }
            
            if (!renamed)
            {
                // ROLLBACK: Restore original table name
                this.tables.Remove(newName);
                this.tables[tableName] = table;
                table.Name = tableName;
                table.DataFile = oldFile;
                
                throw new InvalidOperationException(
                    $"Failed to rename data file from '{oldFile}' to '{newFile}': {lastException?.Message}", 
                    lastException);
            }
            
            // FIXED: Verify rename succeeded
            if (!File.Exists(newFile))
            {
                // ROLLBACK: Restore original table name
                this.tables.Remove(newName);
                this.tables[tableName] = table;
                table.Name = tableName;
                table.DataFile = oldFile;
                
                throw new InvalidOperationException(
                    $"File rename appeared to succeed but target file '{newFile}' does not exist");
            }
            
            wal?.Log(sql);
        }
        else if (parts.Length > 4 && parts[3].ToUpper() == "ADD" && parts[4].ToUpper() == "COLUMN")
        {
            // Parse the column definition from SQL
            var columnDefStr = string.Join(" ", parts.Skip(5));
            var columnDef = ParseColumnDefinitionFromSql(columnDefStr);

            // Both columnar record codecs are positional — the fixed-width layout and the legacy variable-length one —
            // so the rows already on disk cannot be decoded once the column set changes: read them under the current
            // layout first and rewrite afterwards (issue #546 follow-up for the fixed-width layout; a table without a
            // declared PRIMARY KEY keeps the legacy codec, and its old records were left behind, so the next SELECT
            // failed with "Data truncated during deserialization").
            // A PK-less table's hidden _rowid is read with the rows: it is the row's identity across the rewrite (the
            // SELECT path strips it, and re-generating it per absent column gave every row one shared new value, so the
            // stale-row filter kept only the last row).
            var rowsBeforeSchemaChange = table is Table shapeTable &&
                (shapeTable.StorageMode == StorageMode.Columnar || shapeTable.IsFixedWidthRecords)
                    ? ReadRowsForSchemaChange(shapeTable)
                    : null;

            // SQLite refuses a NOT NULL column without a default on a table that already holds rows, because the existing
            // rows would violate it immediately (single-file storage applies the same rule in SingleFileTable.AddColumn).
            if (rowsBeforeSchemaChange is { Count: > 0 } &&
                columnDef.IsNotNull &&
                columnDef.DefaultValue is null &&
                columnDef.DefaultExpression is null)
            {
                throw new InvalidOperationException(
                    $"Cannot add the NOT NULL column '{columnDef.Name}' to a non-empty table without a default value.");
            }

            // Add column to table
            table.AddColumn(columnDef);

            if (rowsBeforeSchemaChange is not null && table is Table reshaped)
            {
                reshaped.RewriteRecordsForSchemaChange(rowsBeforeSchemaChange);
            }

            wal?.Log(sql);
        }
        else if (parts.Length > 5 && parts[3].ToUpper() == "RENAME" && parts[4].ToUpper() == "COLUMN")
        {
            // ALTER TABLE t RENAME COLUMN old TO new
            var toIndex = Array.FindIndex(parts, 5, p => p.ToUpper() == "TO");
            if (toIndex < 0 || toIndex + 1 >= parts.Length)
                throw new InvalidOperationException($"Unsupported ALTER TABLE operation: {string.Join(" ", parts.Skip(3))}");

            var oldCol = parts[toIndex - 1].Trim('"', '[', ']', '`', '\'');
            var newCol = parts[toIndex + 1].Trim('"', '[', ']', '`', '\'');

            table.RenameColumn(oldCol, newCol);

            wal?.Log(sql);
        }
        else if (parts.Length > 4 && parts[3].ToUpper() == "DROP" && parts[4].ToUpper() == "COLUMN")
        {
            // ALTER TABLE t DROP COLUMN colName
            // Optionally skip IF EXISTS
            int colPartIndex = 5;
            if (parts.Length > 6 && parts[5].ToUpper() == "IF" && parts[6].ToUpper() == "EXISTS")
                colPartIndex = 7;

            if (colPartIndex >= parts.Length)
                throw new InvalidOperationException($"Unsupported ALTER TABLE operation: {string.Join(" ", parts.Skip(3))}");

            var colName = parts[colPartIndex].Trim('"', '[', ']', '`', '\'');

            // Same positional-layout rule as ADD COLUMN, on both codecs: DROP narrows every record, so the surviving
            // rows have to be rewritten under the new column set or the next read mis-decodes them.
            var rowsBeforeDrop = table is Table shapeDropTable &&
                (shapeDropTable.StorageMode == StorageMode.Columnar || shapeDropTable.IsFixedWidthRecords)
                    ? ReadRowsForSchemaChange(shapeDropTable)
                    : null;

            table.DropColumn(colName);

            if (rowsBeforeDrop is not null && table is Table dropped)
            {
                dropped.RewriteRecordsForSchemaChange(rowsBeforeDrop);
            }

            wal?.Log(sql);
        }
        else
        {
            throw new InvalidOperationException($"Unsupported ALTER TABLE operation: {string.Join(" ", parts.Skip(3))}");
        }
    }

    /// <summary>
    /// Reads the rows of a table before an <c>ALTER TABLE</c> changes its column set, for the record rewrite that
    /// follows. A table with the hidden <c>_rowid</c> column is read with it, so each row keeps its identity.
    /// </summary>
    /// <param name="table">The table, read with its pre-change schema.</param>
    /// <returns>The rows.</returns>
    private static List<Dictionary<string, object>> ReadRowsForSchemaChange(Table table) =>
        table.HasInternalRowId
            ? table.SelectIncludingRowId(where: null, orderBy: null, asc: true, noEncrypt: false)
            : table.Select();

    /// <summary>
    /// Parses a column definition string into a ColumnDefinition object.
    /// Used for ALTER TABLE ADD COLUMN parsing.
    /// </summary>
    private static ColumnDefinition ParseColumnDefinitionFromSql(string columnDefStr)
    {
        var parts = columnDefStr.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            throw new InvalidOperationException("Invalid column definition");
        }

        var column = new ColumnDefinition
        {
            Name = ReadColumnName(columnDefStr),
            DataType = parts[1]
        };

        // Parse constraints
        int i = 2;
        while (i < parts.Length)
        {
            var constraint = parts[i].ToUpperInvariant();
            switch (constraint)
            {
                case "PRIMARY":
                    if (i + 1 < parts.Length && parts[i + 1].ToUpperInvariant() == "KEY")
                    {
                        column.IsPrimaryKey = true;
                        i += 2; // Skip PRIMARY KEY
                    }
                    else
                    {
                        i++;
                    }
                    break;
                case "AUTO":
                case "AUTOINCREMENT":
                    column.IsAutoIncrement = true;
                    i++;
                    break;
                case "NOT":
                    if (i + 1 < parts.Length && parts[i + 1].ToUpperInvariant() == "NULL")
                    {
                        column.IsNotNull = true;
                        i += 2; // Skip NOT NULL
                    }
                    else
                    {
                        i++;
                    }
                    break;
                case "UNIQUE":
                    column.IsUnique = true;
                    i++;
                    break;
                case "DEFAULT":
                    if (i + 1 < parts.Length)
                    {
                        column.DefaultValue = ParseDefaultValue(parts[i + 1]);
                        i += 2; // Skip DEFAULT value
                    }
                    else
                    {
                        i++;
                    }
                    break;
                case "COLLATE":
                    // ✅ COLLATE Phase 2 + Phase 9: Parse COLLATE <type> for ALTER TABLE ADD COLUMN
                    if (i + 1 < parts.Length)
                    {
                        var collateSpec = parts[i + 1];
                        if (collateSpec.Equals("LOCALE", StringComparison.OrdinalIgnoreCase) && i + 2 < parts.Length)
                        {
                            collateSpec = $"{collateSpec}{parts[i + 2]}";
                            i++;
                        }

                        var (collation, localeName) = ParseCollationSpec(collateSpec);
                        column.Collation = collation;
                        column.LocaleName = localeName;
                        i += 2; // Skip COLLATE value
                    }
                    else
                    {
                        i++;
                    }
                    break;
                default:
                    i++;
                    break;
            }
        }

        return column;
    }

    /// <summary>
    /// Parses a default value string.
    /// </summary>
    private static object? ParseDefaultValue(string valueStr)
    {
        if (string.IsNullOrEmpty(valueStr))
            return null;

        // Remove quotes for strings
        if (valueStr.StartsWith('\'') && valueStr.EndsWith('\''))
        {
            return valueStr.Substring(1, valueStr.Length - 2);
        }

        // Handle NULL
        if (valueStr.ToUpperInvariant() == "NULL")
        {
            return null;
        }

        // Handle CURRENT_TIMESTAMP
        if (valueStr.ToUpperInvariant() == "CURRENT_TIMESTAMP")
        {
            return DateTime.Now; // Or a special marker
        }

        // Try to parse as number
        if (int.TryParse(valueStr, out var intVal))
            return intVal;
        if (long.TryParse(valueStr, out var longVal))
            return longVal;
        if (decimal.TryParse(valueStr, out var decimalVal))
            return decimalVal;
        if (bool.TryParse(valueStr, out var boolVal))
            return boolVal;

        // Default to string
        return valueStr;
    }

    /// <summary>
    /// Parses a foreign key constraint from a string definition.
    /// Used for CREATE TABLE parsing.
    /// </summary>
    private static ForeignKeyConstraint ParseForeignKeyFromString(string fkDef)
    {
        // Expected format: FOREIGN KEY (column_name) REFERENCES table_name(column_name) [ON DELETE action] [ON UPDATE action]
        // The minimum is five tokens — FOREIGN KEY (col) REFERENCES table(col) — so the previous `< 6` guard rejected
        // every foreign key written without trailing ON clauses.
        var parts = fkDef.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 5 || !parts[0].ToUpper().Equals("FOREIGN") || !parts[1].ToUpper().Equals("KEY"))
        {
            throw new InvalidOperationException($"Invalid FOREIGN KEY definition: {fkDef}");
        }

        // Extract column name from (column_name)
        var columnPart = parts[2];
        if (!columnPart.StartsWith('(') || !columnPart.EndsWith(')'))
        {
            throw new InvalidOperationException($"Invalid FOREIGN KEY column reference: {columnPart}");
        }
        var columnName = UnquoteIdentifier(columnPart.Trim('(', ')'));

        // Extract referenced table and column
        var referencesIdx = Array.FindIndex(parts, p => p.ToUpper().Equals("REFERENCES"));
        if (referencesIdx < 0 || referencesIdx + 1 >= parts.Length)
        {
            throw new InvalidOperationException($"Missing REFERENCES clause in FOREIGN KEY: {fkDef}");
        }

        var refTableAndCol = parts[referencesIdx + 1];
        var parenIdx = refTableAndCol.IndexOf('(');
        if (parenIdx < 0 || !refTableAndCol.EndsWith(')'))
        {
            throw new InvalidOperationException($"Invalid REFERENCES format: {refTableAndCol}");
        }
        var referencedTable = UnquoteIdentifier(refTableAndCol.Substring(0, parenIdx));
        var referencedColumn = UnquoteIdentifier(refTableAndCol.Substring(parenIdx + 1, refTableAndCol.Length - parenIdx - 2));

        // Parse ON DELETE and ON UPDATE actions
        var onDelete = FkAction.Restrict; // Default
        var onUpdate = FkAction.Restrict; // Default

        for (int i = referencesIdx + 2; i < parts.Length; i++)
        {
            if (parts[i].ToUpper().Equals("ON") && i + 2 < parts.Length)
            {
                var actionType = parts[i + 1].ToUpper();
                var action = parts[i + 2].ToUpper();
                var fkAction = action switch
                {
                    "CASCADE" => FkAction.Cascade,
                    "SET" => FkAction.SetNull, // Assuming next part is NULL
                    "RESTRICT" => FkAction.Restrict,
                    "NO" => FkAction.NoAction, // Assuming next part is ACTION
                    _ => FkAction.Restrict
                };

                if (actionType.Equals("DELETE"))
                {
                    onDelete = fkAction;
                }
                else if (actionType.Equals("UPDATE"))
                {
                    onUpdate = fkAction;
                }
            }
        }

        return new ForeignKeyConstraint
        {
            ColumnName = columnName,
            ReferencedTable = referencedTable,
            ReferencedColumn = referencedColumn,
            OnDelete = onDelete,
            OnUpdate = onUpdate
        };
    }

    /// <summary>
    /// Strips identifier quoting from a table/column name read out of a foreign-key definition.
    /// <para>
    /// The definition is tokenised on whitespace, so a quoted name arrives with its delimiters attached
    /// (<c>"customers"("id")</c> → <c>"customers"</c> and <c>"id"</c>) and used to be stored that way — the
    /// constraint then named a table that does not exist. Issue #574: the generated round-trip DDL quotes
    /// identifiers, so the reader has to unquote them for the metadata to be identical before and after.
    /// </para>
    /// </summary>
    /// <param name="identifier">The token as written, optionally quoted.</param>
    /// <returns>The bare identifier.</returns>
    private static string UnquoteIdentifier(string identifier)
    {
        var trimmed = identifier.Trim();
        if (trimmed.Length < 2)
        {
            return trimmed;
        }

        char first = trimmed[0];
        char last = trimmed[^1];
        if (!((first == '"' && last == '"') || (first == '`' && last == '`') || (first == '[' && last == ']')))
        {
            return trimmed;
        }

        var inner = trimmed[1..^1];
        return first == '"' ? inner.Replace("\"\"", "\"", StringComparison.Ordinal) : inner;
    }

    /// <summary>
    /// Executes CREATE VECTOR INDEX statement.
    /// Syntax: CREATE VECTOR INDEX idx_name ON table(column) USING FLAT|HNSW[(M=16, ef_construction=200)]
    /// Stores the index definition in table metadata for the VectorSearch extension module to consume.
    /// </summary>
    private void ExecuteCreateVectorIndex(string sql, string[] parts, IWAL? wal)
    {
        if (this.isReadOnly)
            throw new ReadOnlyDatabaseException("Cannot create vector index in readonly mode");

        // Expected: CREATE VECTOR INDEX idx_name ON table(column) [USING FLAT|HNSW|DISKANN[(params)]]
        // parts[0]=CREATE, parts[1]=VECTOR, parts[2]=INDEX, parts[3]=idx_name
        if (parts.Length < 6)
            throw new InvalidOperationException("CREATE VECTOR INDEX requires: CREATE VECTOR INDEX name ON table(column) [USING FLAT|HNSW|DISKANN]");

        var indexName = parts[3];

        var onIdx = Array.FindIndex(parts, p => p.Equals("ON", StringComparison.OrdinalIgnoreCase));
        if (onIdx < 0 || onIdx + 1 >= parts.Length)
            throw new InvalidOperationException("CREATE VECTOR INDEX requires ON clause");

        // Parse table(column) — handle attached or separated parenthesis
        var tableColRaw = parts[onIdx + 1];
        var parenIdx = tableColRaw.IndexOf('(');
        string tableName;
        string columnName;

        if (parenIdx >= 0)
        {
            tableName = tableColRaw[..parenIdx];
            var closeParen = sql.IndexOf(')', sql.IndexOf(tableColRaw, StringComparison.Ordinal));
            var colStart = sql.IndexOf('(', sql.IndexOf(tableColRaw, StringComparison.Ordinal));
            columnName = sql[(colStart + 1)..closeParen].Trim();
        }
        else
        {
            tableName = tableColRaw;
            var colStart = sql.IndexOf('(');
            var colEnd = sql.IndexOf(')');
            if (colStart < 0 || colEnd < 0)
                throw new InvalidOperationException("CREATE VECTOR INDEX requires column name in parentheses");
            columnName = sql[(colStart + 1)..colEnd].Trim();
        }

        if (!this.tables.TryGetValue(tableName, out var table))
            throw new InvalidOperationException($"Table '{tableName}' does not exist");

        // Verify the column exists and is a VECTOR type
        var colIndex = table.Columns.IndexOf(columnName);
        if (colIndex < 0)
            throw new InvalidOperationException($"Column '{columnName}' does not exist in table '{tableName}'");
        if (table.ColumnTypes[colIndex] != DataType.Vector)
            throw new InvalidOperationException($"Column '{columnName}' is not a VECTOR type. CREATE VECTOR INDEX requires a VECTOR column.");

        // Parse USING clause for index type
        var indexType = "FLAT";
        var upperSql = sql.ToUpperInvariant();
        var usingIdx = upperSql.IndexOf("USING");
        if (usingIdx > 0)
        {
            var afterUsing = sql[(usingIdx + 5)..].Trim();
            if (afterUsing.StartsWith("HNSW", StringComparison.OrdinalIgnoreCase))
                indexType = "HNSW";
            else if (afterUsing.StartsWith("FLAT", StringComparison.OrdinalIgnoreCase))
                indexType = "FLAT";
            else if (afterUsing.StartsWith("DISKANN", StringComparison.OrdinalIgnoreCase))
                indexType = "DISKANN";
        }

        // The vector definition is the persisted record; the definition also mirrors the three vector_index:* keys the
        // extension module consumes, so a reopened database reports the same index it declared.
        table.RegisterIndexDefinition(new PersistedIndexDto
        {
            Name = indexName,
            Columns = [columnName],
            Kind = PersistedIndexDto.VectorKind,
            Algorithm = indexType,
            IsUnique = false,
            Sql = sql,
        });

        // Phase 5.4: Build live in-memory index if optimizer is registered
        // Supports DISKANN via VectorIndexManager / DiskAnnIndex
        this.VectorQueryOptimizer?.BuildIndex(table, tableName, columnName, indexType);
        this.VectorIndexBuiltCallback?.Invoke(tableName, columnName);

        wal?.Log(sql);
    }

    /// <summary>
    /// Executes DROP VECTOR INDEX statement.
    /// Syntax: DROP VECTOR INDEX idx_name ON table
    /// </summary>
    private void ExecuteDropVectorIndex(string sql, string[] parts, IWAL? wal)
    {
        if (this.isReadOnly)
            throw new ReadOnlyDatabaseException("Cannot drop vector index in readonly mode");

        // Expected: DROP VECTOR INDEX idx_name [ON table]
        if (parts.Length < 4)
            throw new InvalidOperationException("DROP VECTOR INDEX requires an index name");

        var indexName = parts[3];

        // Find which table owns this vector index, through the declared definitions rather than the metadata mirror.
        bool found = false;
        foreach (var (tableName, table) in this.tables)
        {
            var definition = table.RegisteredIndexDefinitions.FirstOrDefault(candidate =>
                candidate.Kind == PersistedIndexDto.VectorKind &&
                candidate.Name is { } declared &&
                declared.Equals(indexName, StringComparison.OrdinalIgnoreCase));

            if (definition is null)
            {
                continue;
            }

            table.RemoveIndexDefinition(indexName);

            foreach (var colName in definition.Columns ?? [])
            {
                // Phase 5.4: Drop live in-memory index if optimizer is registered
                this.VectorQueryOptimizer?.DropIndex(tableName, colName);
            }

            found = true;
            break;
        }

        if (!found)
            throw new InvalidOperationException($"Vector index '{indexName}' does not exist");

        wal?.Log(sql);
    }

    private static string ExtractCollationSpec(string collateRemainder)
    {
        if (string.IsNullOrWhiteSpace(collateRemainder))
        {
            return collateRemainder;
        }

        if (collateRemainder.StartsWith("LOCALE", StringComparison.OrdinalIgnoreCase))
        {
            var openParenIdx = collateRemainder.IndexOf('(');
            var closeParenIdx = openParenIdx >= 0
                ? collateRemainder.IndexOf(')', openParenIdx + 1)
                : -1;

            if (openParenIdx >= 0 && closeParenIdx > openParenIdx)
            {
                return collateRemainder[..(closeParenIdx + 1)];
            }
        }

        return collateRemainder.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
    }

    private static List<string> SplitSqlDefinitions(string definitions)
    {
        List<string> items = [];
        var current = new StringBuilder();
        int depth = 0;
        bool inSingleQuotes = false;
        bool inDoubleQuotes = false;
        bool inBracketQuotes = false;
        bool inBacktickQuotes = false;

        for (int i = 0; i < definitions.Length; i++)
        {
            char c = definitions[i];

            if (c == '\'' && !inDoubleQuotes && !inBracketQuotes && !inBacktickQuotes)
            {
                if (inSingleQuotes && i + 1 < definitions.Length && definitions[i + 1] == '\'')
                {
                    current.Append(c);
                    current.Append(definitions[++i]);
                    continue;
                }

                inSingleQuotes = !inSingleQuotes;
                current.Append(c);
                continue;
            }

            if (c == '"' && !inSingleQuotes && !inBracketQuotes && !inBacktickQuotes)
            {
                inDoubleQuotes = !inDoubleQuotes;
                current.Append(c);
                continue;
            }

            if (c == '[' && !inSingleQuotes && !inDoubleQuotes && !inBacktickQuotes)
            {
                inBracketQuotes = true;
                current.Append(c);
                continue;
            }

            if (c == ']' && inBracketQuotes)
            {
                inBracketQuotes = false;
                current.Append(c);
                continue;
            }

            if (c == '`' && !inSingleQuotes && !inDoubleQuotes && !inBracketQuotes)
            {
                inBacktickQuotes = !inBacktickQuotes;
                current.Append(c);
                continue;
            }

            if (!inSingleQuotes && !inDoubleQuotes && !inBracketQuotes && !inBacktickQuotes)
            {
                if (c == '(')
                {
                    depth++;
                }
                else if (c == ')')
                {
                    depth--;
                }
                else if (c == ',' && depth == 0)
                {
                    var item = current.ToString().Trim();
                    if (!string.IsNullOrWhiteSpace(item))
                    {
                        items.Add(item);
                    }

                    current.Clear();
                    continue;
                }
            }

            current.Append(c);
        }

        var lastItem = current.ToString().Trim();
        if (!string.IsNullOrWhiteSpace(lastItem))
        {
            items.Add(lastItem);
        }

        return items;
    }

    private static List<string> ParseUniqueConstraintColumns(string definition)
    {
        var openParen = definition.IndexOf('(');
        var closeParen = definition.LastIndexOf(')');
        if (openParen < 0 || closeParen <= openParen)
        {
            return [];
        }

        var inner = definition.Substring(openParen + 1, closeParen - openParen - 1);
        return [.. SplitSqlDefinitions(inner)
            .Select(c => c.Trim().Trim('"', '[', ']', '`'))
            .Where(c => !string.IsNullOrWhiteSpace(c))];
    }
}
