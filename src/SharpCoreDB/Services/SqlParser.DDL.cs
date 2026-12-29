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
    /// <summary>The <c>EXISTS</c> keyword of DDL clauses, as one literal.</summary>
    private const string ExistsKeyword = "EXISTS";

    private const string CheckKeyword = "CHECK";
    private const string PrimaryKeyword = "PRIMARY";
    private const string ColumnKeyword = "COLUMN";
    private const string DefaultKeyword = "DEFAULT";
    private const string ConstraintKeyword = "CONSTRAINT";
    private const string IndexKeyword = "INDEX";

    /// <summary>
    /// The shape error <c>CREATE VECTOR INDEX</c> raises when the statement cannot be read as
    /// <c>CREATE VECTOR INDEX [IF NOT EXISTS] name ON table(column) [USING …]</c>.
    /// </summary>
    private const string CreateVectorIndexShape =
        "CREATE VECTOR INDEX requires: CREATE VECTOR INDEX name ON table(column) [USING FLAT|HNSW|DISKANN]";

    /// <summary>
    /// Executes CREATE TABLE statement with optional IF NOT EXISTS and STORAGE clause.
    /// Syntax: CREATE TABLE [IF NOT EXISTS] name (columns...) [STORAGE = COLUMNAR|PAGE_BASED]
    /// Default storage mode is determined by DatabaseConfig.StorageEngineType if present,
    /// otherwise COLUMNAR for backward compatibility.
    /// </summary>
    /// <summary>
    /// Issue #1017 (follow-up of #974): DDL is exclusive on the multi-writer (MVCC) store (design §5 decision 4) —
    /// the rule <see cref="SharpCoreDB.Storage.Mvcc.MvccStore.DropTable"/> already enforces for DROP TABLE. The
    /// single-writer DDL transaction log does not see MVCC transactions, so a schema statement accepted inside one was
    /// left behind by a <c>ROLLBACK</c>; every schema statement the parser runs is refused here while a transaction or a
    /// snapshot is open, with the same wording DROP TABLE raises.
    /// </summary>
    /// <param name="statement">The statement label for the message (e.g. <c>CREATE INDEX</c>).</param>
    /// <exception cref="InvalidOperationException">A transaction or a snapshot lease is still open.</exception>
    private void EnsureMvccDdlExclusive(string statement)
    {
        if (this.Database is SharpCoreDB.Interfaces.IMultiWriterDatabase
                { ConcurrencyMode: SharpCoreDB.ConcurrencyMode.MultiWriter } multiWriter
            && multiWriter.MvccStore.HasOpenTransactionOrSnapshot)
        {
            throw new InvalidOperationException(
                $"{statement} on the MVCC store needs no open transaction or snapshot (DDL is exclusive).");
        }
    }

    private void ExecuteCreateTable(string sql, string[] parts, IWAL? wal)
    {
        if (this.isReadOnly)
        {
            throw new ReadOnlyDatabaseException("Cannot create table in readonly mode");
        }

        EnsureMvccDdlExclusive("CREATE TABLE");

        ArgumentNullException.ThrowIfNull(_tableFactory);

        // The name is read from the statement text: a quoted identifier ("my table", [my table], `my table`) is one
        // token. The whitespace-split token cut a quoted name at its first space and registered the fragment as the
        // table name (or failed validation), so CREATE TABLE and every later statement disagreed about the name
        // (issue #778). IF NOT EXISTS is read by the same scan.
        if (!TryReadDdlObjectName(sql, [SqlConstants.CREATE, SqlConstants.TABLE], ["IF", "NOT", ExistsKeyword], out var tableName, out bool ifNotExists))
        {
            throw new InvalidOperationException($"Invalid CREATE TABLE syntax: {sql}");
        }

        tableName = TableNameRules.Validate(tableName);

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

        // Issue #1097: DROP TABLE followed by CREATE TABLE of the same name inside one transaction. The dropped
        // table's object and data file stay alive until COMMIT so ROLLBACK can restore them; the new table needs
        // the same path and a fresh file. Capture the pre-transaction bytes (the rollback image), release the kept
        // object's handles and transaction buffers, and put those bytes back when a rollback undoes this CREATE.
        var createTransaction = this.Database is { IsBatchUpdateActive: true } activeCreateDatabase ? activeCreateDatabase : null;
        var replacedDroppedTable = createTransaction?.ClaimDroppedTableForRecreate(tableName);
        byte[]? replacedDropFileBytes = null;
        string? replacedDropFilePath = null;
        if (replacedDroppedTable is not null)
        {
            replacedDropFilePath = replacedDroppedTable.DataFile;
            if (!string.IsNullOrEmpty(replacedDropFilePath) && File.Exists(replacedDropFilePath))
            {
                replacedDropFileBytes = File.ReadAllBytes(replacedDropFilePath);
                createTransaction!.SnapshotDdlUndoFile(replacedDropFilePath);   // issue #1097: crash-safe DDL undo
                createTransaction!.DiscardTransactionBuffersAfterRewrite(tableName, replacedDropFilePath);
                File.Delete(replacedDropFilePath);
            }

            if (replacedDroppedTable is Table droppedTable)
            {
                droppedTable.ReleaseStorageEngineHandles();
                droppedTable.InvalidateDataFileHandles();
            }
        }

        // CREATE TABLE name AS SELECT … (CTAS): the query supplies the column names and row values; the result columns
        // infer the column types. It reached the column-list path with no parentheses and crashed on the substring.
        if (TryReadCreateTableAsSelect(sql, out _, out _, out var ctasSelect))
        {
            ExecuteCreateTableAsSelect(tableName, ctasSelect);
            wal?.Log(sql);
            return;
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
        var autoIncrementSeeds = new List<long>();
        var autoIncrementSteps = new List<long>();
        var uniqueConstraints = new List<List<string>>();
        var foreignKeys = new List<ForeignKeyConstraint>();  // Added for Phase 1.2
        
        // ✅ NEW: For Phase 2 integrity features
        var defaultExpressions = new List<string?>();
        var columnCheckExpressions = new List<string?>();
        var generatedExpressions = new List<string?>();
        var generationKinds = new List<string?>();
        var tableCheckConstraints = new List<string>();
        var tableCheckConstraintNames = new List<string?>();
        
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
            var def = StripConstraintName(colDefs[i], out var constraintName);

            // Issue #939: `PRIMARY KEY CLUSTERED ([Id] ASC) WITH (PAD_INDEX = OFF, …) ON [PRIMARY]` and
            // `UNIQUE NONCLUSTERED ([Email] ASC)` are reduced to the canonical `PRIMARY KEY (Id)` / `UNIQUE (Email)`
            // the readers below understand; CLUSTERED, ASC/DESC and the storage clauses are not modelled.
            def = TableConstraintClause.Normalize(def);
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

            if (defUpper.StartsWith(CheckKeyword, StringComparison.OrdinalIgnoreCase))
            {
                tableCheckConstraints.Add(def);
                tableCheckConstraintNames.Add(string.IsNullOrWhiteSpace(constraintName) ? null : constraintName);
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

            // PostgreSQL profile: SERIAL/SMALLSERIAL/BIGSERIAL are an integer type with an implicit auto-increment.
            string serialType = declaredType;
            bool postgresSerial = DialectContext.Effective(this.config?.SqlDialect ?? SqlDialectKind.Native) == SqlDialectKind.Postgres &&
                TryMapPostgresSerial(declaredType, out serialType);
            if (postgresSerial)
            {
                declaredType = serialType;
            }

            var isPrimary = defUpper.Contains(PrimaryKeyword) && defUpper.Contains("KEY");
            // AUTO / AUTOINCREMENT, or the standard identity clause `GENERATED {ALWAYS|BY DEFAULT} AS IDENTITY` (D3 of
            // the ANSI audit: the clause was ignored, so an omitted key was NULL and the directory path refused it),
            // or T-SQL IDENTITY(seed, step).
            bool allowTsqlIdentity = DialectContext.Effective(this.config?.SqlDialect ?? SqlDialectKind.Native) == SqlDialectKind.TSql;
            bool hasIdentity = SqlIdentityClause.TryRead(
                def,
                allowTsqlIdentity,
                out long identitySeed,
                out long identityStep);
            var isAutoGen = defUpper.Contains("AUTO") || hasIdentity || postgresSerial;
            var isNotNullCol = defUpper.Contains("NOT NULL") || postgresSerial;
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
            // `GENERATED ALWAYS AS (expr) [STORED|VIRTUAL]` — a computed column evaluated on every write (item D2).
            var generatedExpression = SqlCheckClause.TryReadGeneratedExpression(def);
            columnTypes.Add(colType);
            isAuto.Add(isAutoGen);
            autoIncrementSeeds.Add(isAutoGen && hasIdentity ? identitySeed : 1);
            autoIncrementSteps.Add(isAutoGen && hasIdentity ? identityStep : 1);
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
            generatedExpressions.Add(generatedExpression);
            // Issue #874: the storage keyword of a computed column and the generation of an identity column.
            generationKinds.Add(ColumnGenerationKind.Read(def, allowTsqlIdentity));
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
                var synthetic = $"FOREIGN KEY (\"{colName.Replace("\"", "\"\"", StringComparison.Ordinal)}\") " +
                    string.Join(' ', definitionTokens[referencesIndex..]);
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
            autoIncrementSeeds.Insert(0, 1);
            autoIncrementSteps.Insert(0, 1);
            isAuto.Insert(0, true);        // Auto-generated via Ulid.NewUlid()
            isNotNull.Insert(0, true);     // Never null
            defaultValues.Insert(0, null); // Generated, not defaulted
            defaultExpressions.Insert(0, null);
            columnCheckExpressions.Insert(0, null);
            generatedExpressions.Insert(0, null);
            generationKinds.Insert(0, null);
            columnCollations.Insert(0, CollationType.Binary);
            columnLocaleNames.Insert(0, null);

            primaryKeyIndex = 0;           // _rowid is now the PK
            hasInternalRowId = true;

            // SQLite rowid compatibility: a persisted virtual integer rowid mapping for keyless tables.
            // It is appended last so every user column keeps its ordinal; hidden from SELECT *, metadata
            // and PRAGMA table_info. The ULID _rowid stays the physical primary key.
            if (this.config?.SqliteRowIdMode == SqliteRowIdMode.VirtualInteger)
            {
                columns.Add(PersistenceConstants.VirtualRowIdColumnName);
                columnTypes.Add(DataType.Long);
                autoIncrementSeeds.Add(1);
                autoIncrementSteps.Add(1);
                isAuto.Add(true);
                isNotNull.Add(true);
                defaultValues.Add(null);
                defaultExpressions.Add(null);
                columnCheckExpressions.Add(null);
                generatedExpressions.Add(null);
                generationKinds.Add(null);
                columnCollations.Add(CollationType.Binary);
                columnLocaleNames.Add(null);
            }
        }

        // ✅ NEW: Parse FOREIGN KEY constraints (Phase 1.2)
        // Look for FOREIGN KEY definitions in the column definitions
        foreignKeys.AddRange(colDefs
            .Select(StripConstraintName)
            .Where(def => def.Trim().ToUpper().StartsWith("FOREIGN KEY"))
            .Select(def => ParseForeignKeyFromString(def.Trim()))
            .Where(fk => fk is not null));

        // A key column must be a column of the table, as SQLite answers "unknown column … in foreign key definition".
        var unknownKeyColumn = foreignKeys.SelectMany(fk => fk.KeyColumns)
            .FirstOrDefault(keyColumn => !columns.Contains(keyColumn, StringComparer.OrdinalIgnoreCase));
        if (unknownKeyColumn is not null)
        {
            throw new InvalidOperationException($"unknown column \"{unknownKeyColumn}\" in foreign key definition");
        }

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

        // Issue #1097: a table created inside an open directory transaction is removed again on the next open when
        // the process dies before COMMIT; the durable DDL undo image names its new data file for the recovery.
        if (createTransaction is not null && replacedDroppedTable is null)
        {
            createTransaction.RecordDdlUndoDelete(dataFilePath);
        }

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
        
        // Create brand new table with clean state — use the factory so the storage coupling
        // is contained to the factory implementation rather than spread through DDL logic.
        // The factory is asked first: a multi-writer table (MvccTable) keeps its rows in the database's MVCC log,
        // so it has no record file to create.
        var table = _tableFactory.CreateTable(tableName, this.isReadOnly, this.config);

        if (table is not SharpCoreDB.Storage.Mvcc.MvccTable)
        {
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
        }

        // Populate all schema fields via a single ApplySchema call.
        // This works for both directory-mode (Table) and single-file (SingleFileTable) without
        // any cast to a concrete type.
        table.ApplySchema(new TableSchemaDefinition
        {
            Columns = columns,
            ColumnTypes = columnTypes,
            IsAuto = isAuto,
            AutoIncrementSeeds = autoIncrementSeeds,
            AutoIncrementSteps = autoIncrementSteps,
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
            GeneratedColumnExpressions = generatedExpressions,
            ColumnGenerationKinds = generationKinds,
            TableCheckConstraints = tableCheckConstraints,
            TableCheckConstraintNames = tableCheckConstraintNames,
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
        table.CreateSql = SqliteSchemaText.Normalize(sql);
        DeclaredConstraintNames.Capture(table);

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

        // Issue #963: a table created under a parser that carries a vector optimizer starts reporting its writes to it,
        // so the vector index built over it keeps up with every INSERT/UPDATE/DELETE without a reopen.
        this.AttachVectorOptimizer(table);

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
        if (storageMode == StorageMode.Columnar && (this.config?.EnableHashIndexes ?? true) &&
            primaryKeyIndex >= 0 && !hasInternalRowId)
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
            table.EnsureAutoHashIndexRegistered(table.Columns[primaryKeyIndex]);
        }

        // Issue #974 (D1): a CREATE TABLE inside an open transaction joins it — ROLLBACK removes the table again, as
        // SQLite undoes it. Outside a transaction there is nothing to undo; the schema reaches the metadata at the
        // next flush, so a rolled-back table is never persisted.
        if (this.Database is { IsBatchUpdateActive: true } transactionDatabase)
        {
            var restoreBytes = replacedDropFileBytes;
            var restorePath = replacedDropFilePath;
            DdlTransactionLog.For(transactionDatabase).Record(undo: () =>
            {
                if (restoreBytes is not null && restorePath is not null)
                {
                    // The new table's journal positions belong to the file about to be removed, not to the restored one.
                    transactionDatabase.DiscardTransactionBuffersAfterRewrite(tableName, restorePath);
                }

                this.RemoveCreatedTable(tableName, table);

                if (restoreBytes is not null && restorePath is not null)
                {
                    File.WriteAllBytes(restorePath, restoreBytes);
                }
            });
        }
    }

    /// <summary>
    /// Removes a table whose CREATE TABLE was rolled back: the catalogue entry, the table object and its data file
    /// (issue #974, decision D1).
    /// </summary>
    /// <param name="tableName">The table's name.</param>
    /// <param name="table">The table object the rolled-back statement created.</param>
    private void RemoveCreatedTable(string tableName, ITable table)
    {
        if (this.tables.TryGetValue(tableName, out var current) && ReferenceEquals(current, table))
        {
            this.tables.Remove(tableName);
        }

        var dataFile = table.DataFile;
        if (table is IDisposable disposable)
        {
            disposable.Dispose();
        }

        (table as Table)?.InvalidateDataFileHandles();
        DeleteTableDataFile(dataFile);
    }

    /// <summary>
    /// Deletes a table's data file with the retry an open handle needs on Windows (the loop DROP TABLE always used).
    /// </summary>
    /// <param name="dataFile">The data file to delete; a missing one is already the goal.</param>
    private static void DeleteTableDataFile(string dataFile)
    {
        if (!File.Exists(dataFile))
        {
            return;
        }

        bool deleted = false;

        // Retry with exponential backoff (5 attempts over ~310ms max)
        for (int attempt = 0; attempt < 5 && !deleted; attempt++)
        {
            try
            {
                // Verify the file can still be opened with the sharing a delete needs. Deliberately NOT
                // FileShare.None: on Windows any live handle — including the read handle SharpCoreDB itself caches
                // for at-rest record files — refuses an exclusive open, so the probe failed for the DEFAULT
                // configuration (encrypted records) with "file is being used by another process" even though
                // File.Delete below succeeds. Genuine locks still throw here and are retried by the loop below.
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

        if (!deleted && File.Exists(dataFile))
        {
            throw new InvalidOperationException(
                $"Failed to delete data file '{dataFile}' after DROP TABLE. " +
                "File may be locked by another process or antivirus software.");
        }
    }

    /// <summary>
    /// Tears down a table whose DROP TABLE committed: pending rows flushed, indexes cleared, the object disposed and
    /// the data file deleted (issue #974, decision D1 — inside a transaction this waits for the commit point).
    /// </summary>
    /// <param name="table">The dropped table.</param>
    /// <param name="dataFile">Its data file.</param>
    private void DisposeDroppedTable(ITable table, string dataFile)
    {
        table.Flush();
        table.ClearAllIndexes();
        if (table is IDisposable disposable)
        {
            disposable.Dispose();
        }

        (table as Table)?.InvalidateDataFileHandles();
        DeleteTableDataFile(dataFile);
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
        @"^\s*CONSTRAINT\s+(""[^""]*""|\[[^\]]*\]|`[^`]*`|[A-Za-z_][\w$]*)\s+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    /// <summary>Drops a leading <c>CONSTRAINT name</c> from a table-constraint definition.</summary>
    private static string StripConstraintName(string definition) => StripConstraintName(definition, out _);

    /// <summary>
    /// Drops a leading <c>CONSTRAINT name</c> from a table-constraint definition and reports the declared name, which
    /// a table-level CHECK keeps so <c>ALTER TABLE … DROP CONSTRAINT name</c> can find it.
    /// </summary>
    /// <param name="definition">A table-constraint definition.</param>
    /// <param name="constraintName">The declared name, unquoted, or <see langword="null"/> when there is none.</param>
    /// <returns>The definition without the <c>CONSTRAINT name</c> prefix.</returns>
    private static string StripConstraintName(string definition, out string? constraintName)
    {
        var match = ConstraintNameRegex.Match(definition);
        if (!match.Success)
        {
            constraintName = null;
            return definition;
        }

        constraintName = UnquoteIdentifier(match.Groups[1].Value);
        return definition[match.Length..];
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

    /// <summary>Whether the statement is <c>CREATE TABLE name AS SELECT …</c> and returns its name, flag and query text.</summary>
    internal static bool TryReadCreateTableAsSelect(
        string sql, out string tableName, out bool ifNotExists, out string selectSql)
    {
        tableName = string.Empty;
        ifNotExists = false;
        selectSql = string.Empty;
        var text = sql.AsSpan();
        if (!SqlIdentifierScanner.TrySkipKeyword(text, 0, SqlConstants.CREATE, out int cursor) ||
            !SqlIdentifierScanner.TrySkipKeyword(text, cursor, SqlConstants.TABLE, out cursor))
        {
            return false;
        }

        if (TrySkipKeywordSequence(text, cursor, ["IF", "NOT", ExistsKeyword], out int afterIfNotExists))
        {
            ifNotExists = true;
            cursor = afterIfNotExists;
        }

        if (!TryReadDdlIdentifier(text, cursor, out tableName, out int afterName) ||
            !SqlIdentifierScanner.TrySkipKeyword(text, afterName, "AS", out int afterAs))
        {
            return false;
        }

        var candidate = sql[afterAs..].Trim().TrimEnd(';');
        if (!candidate.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) &&
            !candidate.StartsWith("WITH", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        selectSql = candidate;
        return true;
    }

    /// <summary>
    /// Runs the SELECT of a CTAS, creates the table from the result's column names and inferred types, and inserts the
    /// result rows.
    /// </summary>
    private void ExecuteCreateTableAsSelect(string tableName, string selectSql)
    {
        var rows = ExecuteQueryInternal(selectSql, SqlLiteralScanner.SplitStatement(selectSql));
        var columnNames = rows.Count > 0 ? [.. rows[0].Keys] : DeriveSelectColumnNames(selectSql);
        if (columnNames.Count == 0)
        {
            throw new InvalidOperationException($"CREATE TABLE '{tableName}' AS SELECT has no columns to create.");
        }

        var definitions = columnNames.Select(name =>
            $"{TableDdlGenerator.QuoteIdentifier(name)} {InferSelectColumnType(rows, name)}");
        var createSql = $"CREATE TABLE {TableDdlGenerator.QuoteIdentifier(tableName)} ({string.Join(", ", definitions)})";
        ExecuteCreateTable(createSql, createSql.Split(' ', StringSplitOptions.RemoveEmptyEntries), wal: null);
        if (!tables.TryGetValue(tableName, out var table))
        {
            throw new InvalidOperationException($"Table {tableName} was not created.");
        }

        foreach (var row in rows)
        {
            var newRow = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            foreach (var columnName in columnNames)
            {
                if (row.TryGetValue(columnName, out var value))
                {
                    newRow[columnName] = value;
                }
            }

            table.Insert(newRow);
        }
    }

    /// <summary>The output column names of a SELECT whose result has no rows, for CTAS.</summary>
    internal static List<string> DeriveSelectColumnNames(string selectSql)
    {
        var names = new List<string>();
        if (ParseStrictWithEnhancedParser(selectSql) is SelectNode select)
        {
            foreach (var column in select.Columns)
            {
                if (column.IsWildcard)
                {
                    continue;
                }

                var name = string.IsNullOrWhiteSpace(column.Alias) ? column.Name : column.Alias;
                if (!string.IsNullOrWhiteSpace(name))
                {
                    names.Add(name);
                }
            }
        }

        return names;
    }

    /// <summary>Infers the column type CTAS declares from a query result's values.</summary>
    internal static string InferSelectColumnType(List<Dictionary<string, object>> rows, string name)
    {
        bool sawValue = false;
        bool sawReal = false;
        bool sawDecimal = false;
        bool sawBlob = false;
        bool sawText = false;
        foreach (var row in rows)
        {
            if (!row.TryGetValue(name, out var value) || value is null or DBNull)
            {
                continue;
            }

            sawValue = true;
            switch (value)
            {
                case byte[]:
                    sawBlob = true;
                    break;
                case bool or byte or sbyte or short or ushort or int or uint or long or ulong:
                    break;
                case decimal:
                    sawDecimal = true;
                    break;
                case float or double:
                    sawReal = true;
                    break;
                default:
                    sawText = true;
                    break;
            }
        }

        if (!sawValue || sawText)
        {
            return "TEXT";
        }

        if (sawBlob)
        {
            return "BLOB";
        }

        if (sawReal)
        {
            return "REAL";
        }

        // A DECIMAL column (or an expression the engine computes in decimal) keeps its type, as PostgreSQL's CTAS does:
        // it was declared REAL, which lost the exact value and, on directory storage, refused the decimal row outright.
        return sawDecimal ? "DECIMAL" : "INTEGER";
    }

    /// <summary>Executes <c>TRUNCATE TABLE name</c> by deleting every row, as SQLite's <c>DELETE FROM name</c> does.</summary>
    private void ExecuteTruncateTable(string sql, IWAL? wal)
    {
        if (isReadOnly)
        {
            throw new ReadOnlyDatabaseException("Cannot truncate table in readonly mode");
        }

        if (!TryReadDdlObjectName(sql, ["TRUNCATE", SqlConstants.TABLE], null, out var tableName, out _))
        {
            throw new InvalidOperationException($"Invalid TRUNCATE TABLE syntax: {sql}");
        }

        if (!tables.ContainsKey(tableName))
        {
            throw new InvalidOperationException($"Table {tableName} does not exist");
        }

        ExecuteDelete($"DELETE FROM {TableDdlGenerator.QuoteIdentifier(tableName)}", wal);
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
    /// Reads one identifier at or after <paramref name="index"/> in a statement and returns its bare name and the index
    /// just past the token. A quoted identifier — <c>"…"</c>, <c>[…]</c> or <c>`…`</c>, spaces included, with a doubled
    /// closing quote standing for one character of data — is one token and is returned unquoted.
    /// </summary>
    /// <param name="text">The statement text.</param>
    /// <param name="index">The index to start at (whitespace is skipped).</param>
    /// <param name="name">The bare name.</param>
    /// <param name="end">The index just past the identifier token.</param>
    /// <returns><see langword="true"/> when a non-empty identifier was read.</returns>
    private static bool TryReadDdlIdentifier(ReadOnlySpan<char> text, int index, out string name, out int end)
    {
        name = string.Empty;
        if (!SqlIdentifierScanner.TryReadIdentifier(text, index, out int start, out int tokenEnd))
        {
            end = 0;
            return false;
        }

        end = tokenEnd;
        name = SqlIdentifierScanner.IdentifierText(text[start..end]);
        return name.Length > 0;
    }

    /// <summary>
    /// Reads the object name of a DDL statement of the form <c>keyword… [IF EXISTS|IF NOT EXISTS] name</c> from the raw
    /// statement text. The whitespace-split <c>parts</c> cannot be used for this: it keeps neither double-quoted nor
    /// bracketed identifiers together and leaves the quotes in the token, so <c>"t"</c>, <c>[t]</c>, <c>`t`</c> and a
    /// quoted name with a space missed the catalogue entry the bare name is keyed by (issue #778).
    /// </summary>
    /// <param name="sql">The statement text.</param>
    /// <param name="leadingKeywords">The keywords before the name, in order (for example <c>DROP</c>, <c>TABLE</c>).</param>
    /// <param name="optionalClause">An optional keyword sequence before the name (<c>IF EXISTS</c>), or <see langword="null"/>.</param>
    /// <param name="name">The bare name.</param>
    /// <param name="optionalClauseMatched">Whether <paramref name="optionalClause"/> was present and skipped.</param>
    /// <returns><see langword="true"/> when the keywords and a non-empty name were read.</returns>
    private static bool TryReadDdlObjectName(
        string sql, string[] leadingKeywords, string[]? optionalClause, out string name, out bool optionalClauseMatched)
    {
        name = string.Empty;
        optionalClauseMatched = false;
        var text = sql.AsSpan();
        int cursor = 0;
        foreach (var keyword in leadingKeywords)
        {
            if (!SqlIdentifierScanner.TrySkipKeyword(text, cursor, keyword, out cursor))
            {
                return false;
            }
        }

        if (optionalClause is not null && TrySkipKeywordSequence(text, cursor, optionalClause, out int afterClause))
        {
            optionalClauseMatched = true;
            cursor = afterClause;
        }

        return TryReadDdlIdentifier(text, cursor, out name, out _);
    }

    /// <summary>Skips a sequence of keywords when all of them are present in turn; reports the index past the last.</summary>
    /// <param name="text">The statement text.</param>
    /// <param name="index">The index to start at.</param>
    /// <param name="keywords">The keywords, in order.</param>
    /// <param name="next">The index just past the last matched keyword.</param>
    /// <returns><see langword="true"/> when every keyword matched in order.</returns>
    private static bool TrySkipKeywordSequence(ReadOnlySpan<char> text, int index, string[] keywords, out int next)
    {
        int cursor = index;
        foreach (var keyword in keywords)
        {
            if (!SqlIdentifierScanner.TrySkipKeyword(text, cursor, keyword, out int after))
            {
                next = 0;
                return false;
            }

            cursor = after;
        }

        next = cursor;
        return true;
    }

    /// <summary>
    /// Executes CREATE INDEX statement.
    /// ENHANCED: Supports BTREE and HASH index types, UNIQUE indexes, IF NOT EXISTS and the SQL Server spelling of the
    /// index kind and covering columns (issue #931).
    /// Syntax: CREATE [UNIQUE] [NONCLUSTERED] INDEX [IF NOT EXISTS] idx_name ON table(column) [USING BTREE|HASH] [INCLUDE (column, ...)]
    /// </summary>
    private void ExecuteCreateIndex(string sql, string[] parts, IWAL? wal)
    {
        if (this.isReadOnly)
        {
            throw new ReadOnlyDatabaseException("Cannot create index in readonly mode");
        }

        EnsureMvccDdlExclusive("CREATE INDEX");

        // Parse: CREATE [UNIQUE] [NON]CLUSTERED INDEX [IF NOT EXISTS] idx_name ON table_name (column_name [, ...])
        //        [USING BTREE|HASH] [INCLUDE (column_name [, ...])]
        // Every identifier is read from the statement text as one token and unquoted, so a quoted "ix" / "t" / "col"
        // (or a quoted name with a space) names the same object the bare spelling does, and only the bare names are
        // catalogued — the whitespace-split tokens kept the quotes (issue #778).
        var text = sql.AsSpan();
        if (!SqlIdentifierScanner.TrySkipKeyword(text, 0, SqlConstants.CREATE, out int cursor))
        {
            throw new InvalidOperationException("CREATE INDEX requires an index name");
        }

        var isUnique = SqlIdentifierScanner.TrySkipKeyword(text, cursor, "UNIQUE", out int afterUnique);
        if (isUnique)
        {
            cursor = afterUnique;
        }

        // Issue #957: CREATE UNIQUE JSON INDEX is refused by name — a JSON path index accelerates a path lookup and
        // never constrains the rows, so it cannot be unique. (`CREATE INDEX json ON …` — an index *named* json — is
        // not this statement and stays an ordinary index.)
        if (isUnique && SqlIdentifierScanner.TrySkipKeyword(text, cursor, "JSON", out _))
        {
            throw new InvalidOperationException(
                "CREATE UNIQUE JSON INDEX is not supported: a JSON path index accelerates a path lookup and cannot be unique");
        }

        // SQL Server spells the index kind between UNIQUE and INDEX: CREATE [UNIQUE] [NON]CLUSTERED INDEX. A NONCLUSTERED
        // index is what every index here is, so the keyword is accepted and changes nothing. A CLUSTERED index is the
        // table's own ordering, which in SharpCoreDB is the declared primary key's — refusing it with its own message
        // beats "Unsupported SQL statement: CREATE CLUSTERED" (issue #931).
        if (SqlIdentifierScanner.TrySkipKeyword(text, cursor, "CLUSTERED", out _))
        {
            throw new InvalidOperationException(CreateIndexInclude.ClusteredNotSupported);
        }

        if (SqlIdentifierScanner.TrySkipKeyword(text, cursor, "NONCLUSTERED", out int afterNonClustered))
        {
            cursor = afterNonClustered;
        }

        if (!SqlIdentifierScanner.TrySkipKeyword(text, cursor, IndexKeyword, out cursor))
        {
            throw new InvalidOperationException("CREATE INDEX requires ON clause");
        }

        var ifNotExists = TrySkipKeywordSequence(text, cursor, ["IF", "NOT", ExistsKeyword], out int afterIfNotExists);
        if (ifNotExists)
        {
            cursor = afterIfNotExists;
        }

        if (!TryReadDdlIdentifier(text, cursor, out var indexName, out cursor))
        {
            throw new InvalidOperationException("CREATE INDEX requires an index name");
        }

        if (!SqlIdentifierScanner.TrySkipKeyword(text, cursor, "ON", out cursor)
            || !TryReadDdlIdentifier(text, cursor, out var tableName, out cursor))
        {
            throw new InvalidOperationException("CREATE INDEX requires ON clause");
        }

        if (!this.tables.ContainsKey(tableName))
        {
            throw new InvalidOperationException($"Table {tableName} does not exist");
        }

        // PostgreSQL's spelling puts the method before the column list: ON t USING btree (col).
        CreateIndexMethod.TryRead(text, cursor, out var methodBeforeColumns, out cursor);

        // The column list in parentheses after the table name: the identifier of every top-level item, unquoted.
        var openParen = SqlIdentifierScanner.SkipWhitespace(text, cursor);
        if (!CreateIndexInclude.TryReadIdentifierList(text, openParen, out var columns, out int columnEnd) || columns.Count == 0)
        {
            throw new InvalidOperationException("CREATE INDEX requires column name in parentheses");
        }

        // ✅ IF NOT EXISTS: Skip creation if index already exists
        // Check both index name and column name using the new HasIndex method
        var table = this.tables[tableName];
        
        if (ifNotExists && table.HasIndex(indexName))
        {
            return; // Silently skip - index already exists
        }

        // Issue #900: both USING spellings read through CreateIndexMethod. PostgreSQL writes the method before the
        // column list; the engine has always accepted it after the list too — a method after the list is now read by
        // the same reader, so both positions accept and refuse the same spellings (an unsupported method is refused
        // with its name instead of silently falling back to the default).
        // Issue #931: USING and INCLUDE are read in either order by CreateIndexInclude, the one reader both storage
        // layouts use — a USING written after INCLUDE used to be skipped, so the index silently became a hash index.
        var tail = CreateIndexInclude.ReadTrailingClauses(
            text, columnEnd + 1, methodBeforeColumns is not null, indexName);
        CreateIndexInclude.Validate(table, tableName, indexName, columns, tail.IncludedColumns);

        // Issue #978 (outside review E.5): a UNIQUE index is only honest when the rows already in the table satisfy it.
        // The single-file layout validated through SingleFileTable.VerifyUniqueIndexCanBeCreated; the directory layout
        // registered the index over existing duplicates and reported success. Issue #936: a filtered UNIQUE index only
        // constrains the rows its predicate selects, so only those rows are compared.
        if (isUnique && table is SharpCoreDB.DataStructures.Table directoryTable)
        {
            directoryTable.VerifyUniqueIndexCanBeCreated(columns, tail.Filter);
        }

        // Issue #934: DROP_EXISTING = ON removes the declared definition first, so a re-run of a script really recreates
        // the index instead of only replacing the record.
        if (tail.DropExisting)
        {
            table.RemoveIndexDefinition(indexName);
        }

        // ✅ Determine index type (BTREE or HASH)
        // Default to HASH for backward compatibility, use BTREE if specified
        var indexType = IndexType.Hash; // Default

        var method = methodBeforeColumns ?? tail.Method;
        if (method is not null)
        {
            indexType = CreateIndexMethod.ToKind(method) == PersistedIndexDto.BTreeKind ? IndexType.BTree : IndexType.Hash;
        }

        // Create the appropriate index type with uniqueness constraint
        // The definition is recorded through one path that also registers the engine index, so the catalogue and the
        // load-time replay cannot drift from the engine.
        var previousDefinition = table.RegisteredIndexDefinitions.FirstOrDefault(
            existing => string.Equals(existing.Name, indexName, StringComparison.OrdinalIgnoreCase));
        table.RegisterIndexDefinition(new PersistedIndexDto
        {
            Name = indexName,
            Columns = columns,
            Kind = indexType == IndexType.BTree ? PersistedIndexDto.BTreeKind : PersistedIndexDto.HashKind,
            IsUnique = isUnique,
            IncludedColumns = tail.IncludedColumns.Count > 0 ? tail.IncludedColumns : null,
            Filter = tail.Filter,
            Sql = sql,
        });

        // Issue #974 follow-up (D1): a CREATE INDEX inside an open transaction joins it — ROLLBACK drops the index
        // again (or puts back the declaration it replaced), as SQLite undoes it.
        if (this.Database is { IsBatchUpdateActive: true } createIndexTransaction)
        {
            DdlTransactionLog.For(createIndexTransaction).Record(undo: () =>
            {
                table.RemoveIndexDefinition(indexName);
                if (previousDefinition is not null)
                {
                    table.RegisterIndexDefinition(previousDefinition);
                }
            });
        }

        wal?.Log(sql);
    }

    /// <summary>
    /// Executes DROP TABLE statement.
    /// </summary>
    private void ExecuteDropTable(string[] parts, string sql, IWAL? wal)
    {
        if (this.isReadOnly)
            throw new ReadOnlyDatabaseException("Cannot drop table in readonly mode");

        // The name is read from the statement text: a quoted identifier ("t", [t], `t`, a name with a space) is one
        // token and names the same table as its bare spelling. The whitespace-split token kept the quotes, so the
        // lookup missed — and with IF EXISTS the miss returned silently and left the table in place (issue #778).
        if (!TryReadDdlObjectName(sql, ["DROP", SqlConstants.TABLE], ["IF", ExistsKeyword], out var tableName, out bool ifExists))
        {
            throw new InvalidOperationException($"Invalid DROP TABLE syntax: {sql}");
        }

        TableNameRules.Validate(tableName);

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
        if (table is SharpCoreDB.Storage.Mvcc.MvccTable)
        {
            // Requirement R-CW: a multi-writer table's rows live in the database's MVCC store — the drop writes a
            // durable drop record there (refused while a transaction or a snapshot is open: DDL is exclusive), so a
            // later table of the same name never reads the dropped rows.
            if (this.Database is not SharpCoreDB.Interfaces.IMultiWriterDatabase { ConcurrencyMode: SharpCoreDB.ConcurrencyMode.MultiWriter } multiWriter)
            {
                throw new InvalidOperationException(
                    $"DROP TABLE '{tableName}': the multi-writer store is not reachable from this parser (no database attached).");
            }

            multiWriter.MvccStore.DropTable(tableName);
        }

        var dataFile = table.DataFile;

        // Issue #974 (D1): a DROP TABLE inside an open transaction joins it. The table leaves the catalogue now, so
        // every later statement of the transaction sees it gone (as SQLite does), while its object and data file stay
        // alive until COMMIT: a ROLLBACK puts the table back, a COMMIT tears it down.
        if (this.Database is { IsBatchUpdateActive: true } transactionDatabase)
        {
            this.tables.Remove(tableName);
            transactionDatabase.MarkTableDroppedInTransaction(tableName, table);
            DdlTransactionLog.For(transactionDatabase).Record(
                undo: () => this.tables[tableName] = table,
                commit: () =>
                {
                    // Issue #1097: when the transaction re-created a table under the dropped name, the data file and
                    // the name now belong to the new table — tearing them down here deleted the re-created table.
                    if (transactionDatabase.IsTableRecreatedInTransaction(tableName))
                    {
                        return;
                    }

                    this.DisposeDroppedTable(table, dataFile);
                });
            wal?.Log(sql);
            return;
        }

        // ✅ Buffered append mode: the data file is deleted below, so any row still in the append buffer
        // must be on disk first — otherwise the buffer would flush later and RECREATE a file the user
        // just dropped. Flushing a table that is about to disappear is harmless. (No-op by default.)
        table.Flush();

        // Issue #974 (D1): the teardown DROP TABLE always did — indexes cleared, the object disposed, the data file
        // deleted — through one helper the transactional path runs at its commit point too.
        this.tables.Remove(tableName);
        DisposeDroppedTable(table, dataFile);

        wal?.Log(sql);
    }

    /// <summary>
    /// Executes DROP INDEX statement.
    /// FIXED: Now correctly handles named indexes (e.g., DROP INDEX idx_email).
    /// </summary>
    private void ExecuteDropIndex(string[] parts, string sql, IWAL? wal)
    {
        EnsureMvccDdlExclusive("DROP INDEX");

        // Read from the statement text, like DROP TABLE: "ix", [ix], `ix` and a quoted name with a space resolve the
        // same index the (bare) definition is keyed by (issue #778). T-SQL adds the table the index lives on
        // (DROP INDEX ix ON table), read by the same shared reader the single-file path uses (issue #934).
        if (!IndexMaintenanceSql.TryReadDropIndex(sql, out var indexName, out bool ifExists, out var onTable))
        {
            throw new InvalidOperationException("DROP INDEX requires an index name");
        }

        // Issue #934: under the T-SQL profile the ON table is validated, so a wrong table name cannot drop an index that
        // lives on another table. The SQLite/ANSI spelling has no ON clause and keeps searching every table.
        if (IsTSqlProfile && onTable is not null)
        {
            if (!this.tables.ContainsKey(onTable))
            {
                throw IndexMaintenanceSql.MissingTable(onTable);
            }

            var ownerTable = this.tables[onTable];
            var droppedOnTable = ownerTable.RegisteredIndexDefinitions.FirstOrDefault(
                existing => string.Equals(existing.Name, indexName, StringComparison.OrdinalIgnoreCase));
            bool removed = ownerTable.RemoveIndexDefinition(indexName);
            if (!removed && !ifExists)
            {
                throw IndexMaintenanceSql.MissingIndexOnTable(indexName, onTable);
            }

            if (removed)
            {
                RecordDroppedIndexUndo(ownerTable, droppedOnTable);
                wal?.Log(sql);
            }

            return;
        }

        // 🔥 CRITICAL FIX: Search ALL tables and use RemoveHashIndex which supports index names
        // Previously used HasHashIndex which only checked column names
        // The declared definitions are the source: dropping by name removes the record and the engine registration.
        ITable? indexOwner = null;
        PersistedIndexDto? droppedDefinition = null;
        foreach (var candidate in this.tables.Values)
        {
            var definition = candidate.RegisteredIndexDefinitions.FirstOrDefault(
                existing => string.Equals(existing.Name, indexName, StringComparison.OrdinalIgnoreCase));
            if (candidate.RemoveIndexDefinition(indexName))
            {
                indexOwner = candidate;
                droppedDefinition = definition;
                break;
            }
        }

        bool found = indexOwner is not null;

        if (!found && !ifExists)
            throw new InvalidOperationException($"{indexName} is not a table index.");
        
        if (found)
        {
            RecordDroppedIndexUndo(indexOwner!, droppedDefinition);
            wal?.Log(sql);
        }
    }

    /// <summary>
    /// Issue #974 follow-up (D1): a DROP INDEX inside an open transaction joins it — ROLLBACK puts the declaration
    /// back, so the index answers again after the rollback.
    /// </summary>
    /// <param name="owner">The table the dropped index was declared on.</param>
    /// <param name="droppedDefinition">The declaration the statement removed, when it had one.</param>
    private void RecordDroppedIndexUndo(ITable owner, PersistedIndexDto? droppedDefinition)
    {
        if (droppedDefinition is null || this.Database is not { IsBatchUpdateActive: true } dropIndexTransaction)
        {
            return;
        }

        var restore = droppedDefinition;
        DdlTransactionLog.For(dropIndexTransaction).Record(undo: () => owner.RegisterIndexDefinition(restore));
    }

    /// <summary>
    /// Executes <c>ALTER INDEX { ix | ALL } ON table { REBUILD | REORGANIZE | DISABLE | REENABLE | SET }</c> (issue
    /// #934). <c>REBUILD</c> and <c>REORGANIZE</c> are accepted as a documented no-op — index data is derived from the
    /// rows and rebuilt from them on open, which is what REBUILD promises. <c>DISABLE</c>, <c>REENABLE</c>, <c>SET</c>
    /// and an unknown action are refused by name: there is no disabled-index state and no stored index option.
    /// </summary>
    private void ExecuteAlterIndex(string sql) =>
        IndexMaintenanceSql.ApplyAlterIndex(sql, name => this.tables.TryGetValue(name, out var table) ? table : null);

    /// <summary>
    /// Executes ALTER TABLE statement.
    /// </summary>
    private void ExecuteAlterTable(string[] parts, string sql, IWAL? wal)
    {
        EnsureMvccDdlExclusive("ALTER TABLE");

        // The table's stored CREATE TABLE text follows the statement, as SQLite's sqlite_schema.sql does. It is read
        // before the statement runs: RENAME TO may register the table under its new name as another object.
        var names = SqliteSchemaText.AlteredTableNames(sql);
        var createSql = names is { } before && this.tables.TryGetValue(before.Before, out var original) ? original.CreateSql : null;

        ExecuteAlterTableStatement(parts, sql, wal);

        if (names is { } after && this.tables.TryGetValue(after.After, out var altered))
        {
            altered.CreateSql = SqliteSchemaText.ApplyAlter(SqliteSchemaText.AlterBase(createSql, altered.CreateSql), sql);
        }
    }

    private void ExecuteAlterTableStatement(string[] parts, string sql, IWAL? wal)
    {
        var alterText = sql.AsSpan();
        if (!SqlIdentifierScanner.TrySkipKeyword(alterText, 0, "ALTER", out int alterCursor)
            || !SqlIdentifierScanner.TrySkipKeyword(alterText, alterCursor, SqlConstants.TABLE, out alterCursor)
            || !TryReadDdlIdentifier(alterText, alterCursor, out var tableName, out alterCursor))
        {
            throw new InvalidOperationException(
                $"Table {(parts.Length > 2 ? parts[2].Trim('"', '[', ']', '`', '\'') : string.Empty)} does not exist");
        }

        if (!this.tables.ContainsKey(tableName))
            throw new InvalidOperationException($"Table {tableName} does not exist");

        var table = this.tables[tableName];

        // Every branch reads its keywords and identifiers from the statement text: a quoted identifier may hold a space
        // ("t 2", "my col"), which the whitespace-split parts cut in two (issue #778).
        if (SqlIdentifierScanner.TrySkipKeyword(alterText, alterCursor, "RENAME", out int afterRename)
            && SqlIdentifierScanner.TrySkipKeyword(alterText, afterRename, "TO", out int afterRenameTo))
        {
            if (!TryReadDdlIdentifier(alterText, afterRenameTo, out var newName, out _))
                throw new InvalidOperationException("ALTER TABLE RENAME TO requires a new table name");

            // The target name arrives from the statement and becomes `<name>.dat` inside the database directory, so it
            // is quote-stripped like every other identifier and then refused if it would resolve outside that
            // directory — `..\..\x` via SQL is a real traversal sink (S2083), not a host-configured path.
            newName = TableNameRules.Validate(QualifiedName.RenameTarget(tableName, newName));
            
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
            
            // Issue #1097: the transaction's storage buffers are laid out against the data file that is about to
            // move, and an open transaction records the rename as a DDL step so ROLLBACK moves the table back.
            var createSqlBeforeRename = table.CreateSql;

            // Issue #1097: the durable DDL undo image keeps the file under its old name (a restore entry) and removes
            // the new name on recovery (a delete entry), so a process killed before COMMIT leaves the table under t.
            if (this.Database is { IsBatchUpdateActive: true } renameDdlDatabase)
            {
                renameDdlDatabase.SnapshotDdlUndoFile(oldFile);
                renameDdlDatabase.RecordDdlUndoDelete(newFile);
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

            // The children's foreign keys follow the parent to its new name, as SQLite rewrites them.
            ForeignKeyRenames.TableRenamed(this.tables.Values, tableName, newName);

            // Issue #1097: inside an open transaction the rename joins the DDL log — ROLLBACK moves the table and
            // its data file back under the old name — and the transaction buffers (buffers and batch-insert journal)
            // follow the moved data file, so an UPDATE before the rename still commits to the renamed file.
            if (this.Database is { IsBatchUpdateActive: true } renameTransaction)
            {
                renameTransaction.RenameTransactionStateForTable(tableName, newName, oldFile, newFile);
                DdlTransactionLog.For(renameTransaction).Record(undo: () =>
                {
                    this.tables.Remove(newName);
                    this.tables[tableName] = table;
                    table.Name = tableName;
                    table.DataFile = oldFile;
                    table.CreateSql = createSqlBeforeRename;

                    if (File.Exists(newFile) && !string.Equals(oldFile, newFile, StringComparison.OrdinalIgnoreCase))
                    {
                        File.Move(newFile, oldFile, overwrite: true);
                    }

                    ForeignKeyRenames.TableRenamed(this.tables.Values, newName, tableName);
                    renameTransaction.RenameTransactionStateForTable(newName, tableName, newFile, oldFile);
                });
            }

            wal?.Log(sql);
        }
        else if (TryReadAddColumn(alterText, alterCursor, out int afterAddColumn))
        {
            // Parse the column definition from SQL — the raw rest of the statement, so a quoted column name keeps its
            // spaces and its quoting for ParseColumnDefinitionFromSql to read as one token.
            var columnDefStr = sql[afterAddColumn..].Trim().TrimEnd(';');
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

            // Issue #974 (D1) + the regression the reporter measured on #975: inside a transaction the rewrite below
            // writes the transaction's own uncommitted rows into the file, and the storage transaction buffers (laid
            // out against the old file) could never undo that. Capture the exact bytes so the rollback restores them.
            byte[]? bytesBeforeAlter = this.Database is { IsBatchUpdateActive: true } &&
                rowsBeforeSchemaChange is not null &&
                !string.IsNullOrEmpty(table.DataFile) && File.Exists(table.DataFile)
                    ? File.ReadAllBytes(table.DataFile)
                    : null;

            // Add column to table (issue #1097: capture the pre-DDL data file in the durable DDL undo image first)
            this.Database?.SnapshotDdlUndoFile(table.DataFile);
            table.AddColumn(columnDef);

            if (rowsBeforeSchemaChange is not null && table is Table reshaped)
            {
                // Issue #1004: the rewrite swaps in a data file that already holds the transaction's own rows (read
                // above, overlay-aware), so the storage buffers and the batch-insert journal of the old layout are
                // stale — at COMMIT they were applied at the wrong offsets and committed rows were lost.
                // Issue #981 follow-up: drop them BEFORE the rewrite, too. The rewrite rebuilds the primary-key and
                // hash indexes from the new file; with the buffers still in place that rebuild read the old-layout
                // overwrite records (10 bytes for the old three columns) with the new four-column layout and the
                // strict decode threw InvalidDataException ("needs 15 bytes for column 'c'").
                if (bytesBeforeAlter is not null && this.Database is { } preRewriteDatabase)
                {
                    preRewriteDatabase.DiscardTransactionBuffersAfterRewrite(tableName, reshaped.DataFile);
                }

                reshaped.RewriteRecordsForSchemaChange(rowsBeforeSchemaChange);

                if (bytesBeforeAlter is not null && this.Database is { } rewriteDatabase)
                {
                    rewriteDatabase.DiscardTransactionBuffersAfterRewrite(tableName, reshaped.DataFile);
                    reshaped.RebuildPrimaryKeyIndexFromDisk();
                    reshaped.RebuildIndexesAfterRollback();
                }
            }

            // Issue #974 (D1): ALTER TABLE … ADD COLUMN inside an open transaction joins it — ROLLBACK removes the
            // column again and rewrites the records back to the old layout, as SQLite undoes it.
            if (this.Database is { IsBatchUpdateActive: true } alterTransaction)
            {
                var addedColumn = columnDef.Name;
                var rowsForUndo = rowsBeforeSchemaChange;
                DdlTransactionLog.For(alterTransaction).Record(undo: () =>
                {
                    if (table is not Table undoTable || !undoTable.Columns.Contains(addedColumn, StringComparer.OrdinalIgnoreCase))
                    {
                        return;
                    }

                    undoTable.DropColumn(addedColumn);

                    if (bytesBeforeAlter is not null)
                    {
                        // Put the exact pre-ALTER bytes back: the storage transaction buffers (the UPDATE / DELETE this
                        // transaction buffered) are laid out against that file, so the rollback that follows still
                        // applies — and discards — them. Rewriting rows instead baked the uncommitted values into the
                        // file (the regression the reporter measured on #975).
                        undoTable.InvalidateDataFileHandles();
                        File.WriteAllBytes(undoTable.DataFile, bytesBeforeAlter);
                    }
                    else if (rowsForUndo is not null)
                    {
                        undoTable.RewriteRecordsForSchemaChange(rowsForUndo);
                    }
                });
            }

            wal?.Log(sql);
        }
        else if (SqlIdentifierScanner.TrySkipKeyword(alterText, alterCursor, "RENAME", out int afterRenameColumn)
            && SqlIdentifierScanner.TrySkipKeyword(alterText, afterRenameColumn, ColumnKeyword, out afterRenameColumn)
            && TryReadDdlIdentifier(alterText, afterRenameColumn, out var oldCol, out afterRenameColumn)
            && SqlIdentifierScanner.TrySkipKeyword(alterText, afterRenameColumn, "TO", out int afterRenameOldTo)
            && TryReadDdlIdentifier(alterText, afterRenameOldTo, out var newCol, out _))
        {
            // ALTER TABLE t RENAME COLUMN old TO new
            table.RenameColumn(oldCol, newCol);

            // The table's own foreign keys and the keys that reference the column follow it to its new name.
            ForeignKeyRenames.ColumnRenamed(this.tables.Values, table, tableName, oldCol, newCol);
            DeclaredConstraintNames.Synchronize(table, oldCol, newCol);

            wal?.Log(sql);
        }
        else if (SqlIdentifierScanner.TrySkipKeyword(alterText, alterCursor, "DROP", out int afterDrop)
            && SqlIdentifierScanner.TrySkipKeyword(alterText, afterDrop, ColumnKeyword, out int afterDropColumn))
        {
            // ALTER TABLE t DROP COLUMN [IF EXISTS] colName
            bool fromColumn = TrySkipKeywordSequence(alterText, afterDropColumn, ["IF", ExistsKeyword], out int afterDropIfExists);
            if (!TryReadDdlIdentifier(alterText, fromColumn ? afterDropIfExists : afterDropColumn, out var colName, out _))
                throw new InvalidOperationException($"Unsupported ALTER TABLE operation: {string.Join(" ", parts.Skip(3))}");

            // Same positional-layout rule as ADD COLUMN, on both codecs: DROP narrows every record, so the surviving
            // rows have to be rewritten under the new column set or the next read mis-decodes them.
            var rowsBeforeDrop = table is Table shapeDropTable &&
                (shapeDropTable.StorageMode == StorageMode.Columnar || shapeDropTable.IsFixedWidthRecords)
                    ? ReadRowsForSchemaChange(shapeDropTable)
                    : null;

            // Issue #1097: inside an open transaction the rewrite replaces rows the storage transaction buffers are
            // laid out against, and the schema change needs an undo entry. Capture the pre-ALTER schema and bytes (the
            // ADD COLUMN path does the same) so ROLLBACK restores the column and its values, and the buffers of the
            // old layout are dropped instead of being re-applied at the wrong offsets at COMMIT (which left only the
            // rows this transaction had touched: UPDATE; DROP COLUMN; COMMIT kept row 1 alone).
            var dropInTransaction = this.Database is { IsBatchUpdateActive: true };
            var dropSchemaSnapshot = dropInTransaction && table is Table ? ((Table)table).CaptureDdlSchemaSnapshot() : null;
            byte[]? bytesBeforeDrop = dropInTransaction &&
                rowsBeforeDrop is not null &&
                !string.IsNullOrEmpty(table.DataFile) && File.Exists(table.DataFile)
                    ? File.ReadAllBytes(table.DataFile)
                    : null;

            // Issue #1097: capture the pre-DDL data file in the durable DDL undo image before the rewrite.
            this.Database?.SnapshotDdlUndoFile(table.DataFile);
            table.DropColumn(colName);
            DeclaredConstraintNames.Synchronize(table);

            if (rowsBeforeDrop is not null && table is Table dropped)
            {
                if (bytesBeforeDrop is not null && this.Database is { } preDropDatabase)
                {
                    preDropDatabase.DiscardTransactionBuffersAfterRewrite(tableName, dropped.DataFile);
                }

                dropped.RewriteRecordsForSchemaChange(rowsBeforeDrop);

                if (bytesBeforeDrop is not null && this.Database is { } postDropDatabase)
                {
                    postDropDatabase.DiscardTransactionBuffersAfterRewrite(tableName, dropped.DataFile);
                    dropped.RebuildPrimaryKeyIndexFromDisk();
                    dropped.RebuildIndexesAfterRollback();
                }
            }

            if (this.Database is { IsBatchUpdateActive: true } dropTransaction &&
                dropSchemaSnapshot is not null && table is Table dropUndoTable)
            {
                var bytesForUndo = bytesBeforeDrop;
                DdlTransactionLog.For(dropTransaction).Record(undo: () =>
                {
                    dropUndoTable.RestoreDdlSchemaSnapshot(dropSchemaSnapshot);
                    DeclaredConstraintNames.Synchronize(dropUndoTable);
                    if (bytesForUndo is not null)
                    {
                        // Put the exact pre-DROP bytes back: the storage transaction buffers are laid out against
                        // that file, so the storage rollback that follows still applies — and discards — them.
                        dropUndoTable.InvalidateDataFileHandles();
                        File.WriteAllBytes(dropUndoTable.DataFile, bytesForUndo);
                        dropUndoTable.RebuildPrimaryKeyIndexFromDisk();
                        dropUndoTable.RebuildIndexesAfterRollback();
                    }
                });
            }

            wal?.Log(sql);
        }
        else if (SqlIdentifierScanner.TrySkipKeyword(alterText, alterCursor, "ALTER", out int afterAlter)
            && TryReadAlterColumnName(alterText, afterAlter, out var alterColumnName, out int afterAlterColumn))
        {
            // ALTER TABLE t ALTER [COLUMN] c SET DEFAULT <value> | DROP DEFAULT
            if (SqlIdentifierScanner.TrySkipKeyword(alterText, afterAlterColumn, "SET", out int afterSet)
                && SqlIdentifierScanner.TrySkipKeyword(alterText, afterSet, DefaultKeyword, out int afterSetDefault))
            {
                SqlDefaultClause.ApplyColumnDefault(
                    table, tableName, alterColumnName, sql[afterSetDefault..].Trim().TrimEnd(';'));
            }
            else if (SqlIdentifierScanner.TrySkipKeyword(alterText, afterAlterColumn, "DROP", out int afterDropDefault)
                && SqlIdentifierScanner.TrySkipKeyword(alterText, afterDropDefault, DefaultKeyword, out _))
            {
                SqlDefaultClause.ApplyColumnDefault(table, tableName, alterColumnName, null);
            }
            else
            {
                throw new InvalidOperationException(
                    $"Unsupported ALTER TABLE operation: {string.Join(" ", parts.Skip(3))}");
            }

            wal?.Log(sql);
        }
        else if (SqlIdentifierScanner.TrySkipKeyword(alterText, alterCursor, "ADD", out int afterAddKey)
            && TableKeyAlterations.TryRead(sql[afterAddKey..], out var addedKey))
        {
            // ALTER TABLE t ADD [CONSTRAINT name] UNIQUE (…) | PRIMARY KEY (…) | FOREIGN KEY (…) REFERENCES p [(…)] …
            TableKeyAlterations.Add(this.tables, table, tableName, addedKey!);
            wal?.Log(sql);
        }
        else if (SqlIdentifierScanner.TrySkipKeyword(alterText, alterCursor, "ADD", out int afterAddConstraint))
        {
            // ALTER TABLE t ADD [CONSTRAINT name] CHECK (expr)
            if (!TryReadAddedCheckConstraint(sql[afterAddConstraint..], out var addedConstraintName, out var addedExpression))
            {
                throw new InvalidOperationException(
                    $"Unsupported ALTER TABLE operation: {string.Join(" ", parts.Skip(3))}");
            }

            TableConstraintAlterations.AddCheckConstraint(table, tableName, addedConstraintName, addedExpression);
            wal?.Log(sql);
        }
        else if (SqlIdentifierScanner.TrySkipKeyword(alterText, alterCursor, "DROP", out int afterDropConstraint)
            && SqlIdentifierScanner.TrySkipKeyword(alterText, afterDropConstraint, ConstraintKeyword, out int afterConstraintKeyword)
            && TryReadDroppedConstraint(alterText, afterConstraintKeyword, out var droppedName, out bool dropIfExists, out bool dropCascade))
        {
            // ALTER TABLE t DROP CONSTRAINT [IF EXISTS] name [CASCADE | RESTRICT]
            TableKeyAlterations.DropConstraint(this.tables, table, tableName, droppedName, dropIfExists, dropCascade);
            wal?.Log(sql);
        }
        else
        {
            throw new InvalidOperationException($"Unsupported ALTER TABLE operation: {string.Join(" ", parts.Skip(3))}");
        }
    }

    /// <summary>
    /// Reads the <c>[CONSTRAINT name] CHECK (expr)</c> tail of <c>ALTER TABLE … ADD</c>. The expression comes from the
    /// shared <see cref="SqlCheckClause"/> reader, so a nested call or a <c>')'</c> inside a string literal stays part of
    /// it (depth- and quote-aware, the same reader <c>CREATE TABLE</c> uses).
    /// </summary>
    /// <param name="definition">The text after <c>ADD</c>.</param>
    /// <param name="name">The declared constraint name, or <see langword="null"/> when unnamed.</param>
    /// <param name="expression">The expression text between the parentheses.</param>
    /// <returns><see langword="true"/> when the text is an <c>ADD [CONSTRAINT name] CHECK (…)</c>.</returns>
    private static bool TryReadAddedCheckConstraint(string definition, out string? name, out string expression)
    {
        name = null;
        expression = string.Empty;
        var text = definition.AsSpan();
        int cursor = 0;

        if (SqlIdentifierScanner.TrySkipKeyword(text, cursor, ConstraintKeyword, out int afterConstraint))
        {
            if (!TryReadDdlIdentifier(text, afterConstraint, out var declaredName, out int afterName))
            {
                return false;
            }

            name = declaredName;
            cursor = afterName;
        }

        if (!SqlIdentifierScanner.TrySkipKeyword(text, cursor, CheckKeyword, out _))
        {
            return false;
        }

        var read = SqlCheckClause.TryRead(definition[cursor..]);
        if (read is null)
        {
            return false;
        }

        expression = read;
        return true;
    }

    /// <summary>Reads the <c>[IF EXISTS] name [CASCADE | RESTRICT]</c> tail of <c>ALTER TABLE … DROP CONSTRAINT</c>.</summary>
    /// <param name="text">The statement text.</param>
    /// <param name="index">The cursor just after <c>CONSTRAINT</c>.</param>
    /// <param name="name">The constraint name, unquoted.</param>
    /// <param name="ifExists">Whether <c>IF EXISTS</c> preceded the name.</param>
    /// <param name="cascade">Whether <c>CASCADE</c> followed the name.</param>
    /// <returns><see langword="true"/> when an identifier was read.</returns>
    private static bool TryReadDroppedConstraint(ReadOnlySpan<char> text, int index, out string name, out bool ifExists, out bool cascade)
    {
        ifExists = TrySkipKeywordSequence(text, index, ["IF", ExistsKeyword], out int afterIfExists);
        cascade = false;
        if (TryReadDdlIdentifier(text, ifExists ? afterIfExists : index, out name, out int afterName))
        {
            var behavior = text[afterName..].Trim().TrimEnd(';').Trim();
            cascade = behavior.Equals("CASCADE", StringComparison.OrdinalIgnoreCase);
            return cascade || behavior.IsEmpty || behavior.Equals("RESTRICT", StringComparison.OrdinalIgnoreCase);
        }

        name = string.Empty;
        return false;
    }

    /// <summary>
    /// Reads the column named after <c>ALTER TABLE … ALTER</c>, accepting both the standard <c>ALTER COLUMN c</c> and
    /// the short <c>ALTER c</c> spelling (the optional <c>COLUMN</c> keyword is skipped when it is not there).
    /// </summary>
    /// <param name="text">The statement text.</param>
    /// <param name="index">The cursor just after the second <c>ALTER</c>.</param>
    /// <param name="columnName">The column name, unquoted.</param>
    /// <param name="next">The cursor just after the column name.</param>
    /// <returns><see langword="true"/> when an identifier was read.</returns>
    private static bool TryReadAlterColumnName(ReadOnlySpan<char> text, int index, out string columnName, out int next)
    {
        int afterColumn = SqlIdentifierScanner.TrySkipKeyword(text, index, ColumnKeyword, out int skipped)
            ? skipped
            : index;

        return TryReadDdlIdentifier(text, afterColumn, out columnName, out next);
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
    private ColumnDefinition ParseColumnDefinitionFromSql(string columnDefStr)
    {
        // The column name is an identifier and may be quoted with spaces in it ("my col" TEXT): read it as one token,
        // then the type and constraints are the words after it.
        var definition = columnDefStr.Trim();
        if (!TryReadDdlIdentifier(definition.AsSpan(), 0, out var columnName, out int afterName))
        {
            throw new InvalidOperationException("Invalid column definition");
        }

        // The type is optional, as in CREATE TABLE: `ADD c` or `ADD c DEFAULT 0` gives a column with no declared type
        // (BLOB affinity). The constraints start after the type, or at the first word when there is none.
        var parts = definition[afterName..].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        bool hasType = parts.Length > 0 && !AddedColumnConstraintWords.Contains(parts[0]);

        var column = new ColumnDefinition
        {
            Name = columnName,
            DataType = hasType ? parts[0] : string.Empty
        };

        // `ALTER TABLE … ADD COLUMN id INTEGER GENERATED ALWAYS AS IDENTITY` — the added column is a generated key, with
        // its declared seed/step and generation recorded (issue #874).
        bool allowTsqlIdentity = DialectContext.Effective(this.config?.SqlDialect ?? SqlDialectKind.Native) == SqlDialectKind.TSql;
        if (SqlIdentityClause.TryRead(definition, allowTsqlIdentity, out long identitySeed, out long identityStep))
        {
            column.IsAutoIncrement = true;
            column.AutoIncrementSeed = identitySeed;
            column.AutoIncrementStep = identityStep;
        }

        column.GenerationKind = ColumnGenerationKind.Read(definition, allowTsqlIdentity);

        // Parse constraints
        int i = hasType ? 1 : 0;
        while (i < parts.Length)
        {
            var constraint = parts[i].ToUpperInvariant();
            switch (constraint)
            {
                case PrimaryKeyword:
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
                case DefaultKeyword:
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

    /// <summary>The words that start a column constraint, so a definition that starts with one declares no type.</summary>
    private static readonly System.Collections.Frozen.FrozenSet<string> AddedColumnConstraintWords =
        System.Collections.Frozen.FrozenSet.Create(
            StringComparer.OrdinalIgnoreCase,
            PrimaryKeyword, "NOT", "NULL", DefaultKeyword, "UNIQUE", CheckKeyword, "REFERENCES", "COLLATE", ConstraintKeyword, "GENERATED", "AS");

    /// <summary>The words that open a table constraint after <c>ALTER TABLE t ADD</c>.</summary>
    private static readonly string[] AddedConstraintKeywords = [ConstraintKeyword, CheckKeyword, PrimaryKeyword, "UNIQUE", "FOREIGN"];

    /// <summary>
    /// Reads <c>ADD [COLUMN]</c> of an <c>ALTER TABLE</c> and reports where the column definition starts. COLUMN is
    /// optional, as SQLite and PostgreSQL have it (<c>ALTER TABLE t ADD c INTEGER</c>); an ADD followed by a table
    /// constraint keyword is left for the constraint branch.
    /// </summary>
    /// <param name="text">The ALTER statement text.</param>
    /// <param name="index">The index just past the table name.</param>
    /// <param name="definitionStart">The index the column definition starts at.</param>
    /// <returns><c>true</c> when the statement adds a column.</returns>
    private static bool TryReadAddColumn(ReadOnlySpan<char> text, int index, out int definitionStart)
    {
        definitionStart = 0;
        if (!SqlIdentifierScanner.TrySkipKeyword(text, index, "ADD", out int afterAdd))
        {
            return false;
        }

        if (SqlIdentifierScanner.TrySkipKeyword(text, afterAdd, ColumnKeyword, out definitionStart))
        {
            return true;
        }

        if (!SqlIdentifierScanner.TryReadIdentifier(text, afterAdd, out int nameStart, out int nameEnd))
        {
            return false;
        }

        // The token is compared whole, so `ADD CHECK(a > 0)` with no space before the parenthesis is still a constraint.
        var token = text[nameStart..nameEnd];
        foreach (var keyword in AddedConstraintKeywords)
        {
            if (token.Equals(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        definitionStart = afterAdd;
        return true;
    }

    /// <summary>
    /// Parses a foreign key constraint from a string definition.
    /// Used for CREATE TABLE parsing.
    /// </summary>
    private static ForeignKeyConstraint ParseForeignKeyFromString(string fkDef)
    {
        // Expected format: FOREIGN KEY (col [, col…]) REFERENCES table(col [, col…]) [ON DELETE action] [ON UPDATE action]
        // The column lists are read token by token (SqlForeignKeyClause), so a composite key — FOREIGN KEY (x, y)
        // REFERENCES p(a, b) — is read; the whitespace split this replaces took `(x,` for the column list and refused it.
        if (!SqlForeignKeyClause.TryReadTableConstraint(
                fkDef, out var columns, out var referencedTable, out var referencedColumns, out int clauseEnd))
        {
            throw new InvalidOperationException($"Invalid FOREIGN KEY definition: {fkDef}");
        }

        // Parse ON DELETE and ON UPDATE actions
        var onDelete = FkAction.Restrict; // Default
        var onUpdate = FkAction.Restrict; // Default

        var parts = fkDef[clauseEnd..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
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

        var foreignKey = new ForeignKeyConstraint
        {
            ReferencedTable = referencedTable,
            OnDelete = onDelete,
            OnUpdate = onUpdate
        };
        // `REFERENCES p` with no column list references the parent's primary key, resolved when the key is checked.
        if (referencedColumns.Count == 0)
        {
            foreignKey.SetColumnsReferencingPrimaryKey(columns);
        }
        else
        {
            foreignKey.SetColumns(columns, referencedColumns);
        }

        return foreignKey;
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
    /// Whether <paramref name="table"/> already declares an index under <paramref name="indexName"/> — the test
    /// <c>CREATE VECTOR INDEX IF NOT EXISTS</c> makes (issue #1056 finding 3).
    /// </summary>
    /// <param name="table">The table the statement names.</param>
    /// <param name="indexName">The index name, unquoted.</param>
    /// <returns><see langword="true"/> when a declaration with that name exists.</returns>
    /// <remarks>
    /// The declared definitions — not <see cref="ITable.HasIndex"/>, which also answers true for a column name and for
    /// the engine's automatic per-column indexes: <c>IF NOT EXISTS</c> asks about the index name the statement writes.
    /// </remarks>
    private static bool HasDeclaredIndexName(ITable table, string indexName) =>
        table.RegisteredIndexDefinitions.Any(existing =>
            existing.Name is { } declared && declared.Equals(indexName, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Executes CREATE VECTOR INDEX statement.
    /// Syntax: CREATE VECTOR INDEX [IF NOT EXISTS] idx_name ON table(column) [USING FLAT|HNSW|DISKANN[(params)]]
    /// Stores the index definition in table metadata for the VectorSearch extension module to consume.
    /// </summary>
    /// <remarks>
    /// <c>IF NOT EXISTS</c> is the idempotent form the other <c>CREATE</c> statements already accept (issue #1056
    /// finding 3): schema bootstrap that runs on every start needs it, and the alternative used to be the shape error
    /// about where a column list goes. A vector index whose name the table already declares is then a no-op; one that
    /// is missing is created. Without the clause the statement keeps its old behaviour — it registers (replacing a
    /// same-named definition) and builds.
    /// </remarks>
    private void ExecuteCreateVectorIndex(string sql, string[] parts, IWAL? wal)
    {
        if (this.isReadOnly)
            throw new ReadOnlyDatabaseException("Cannot create vector index in readonly mode");

        // Expected: CREATE VECTOR INDEX [IF NOT EXISTS] idx_name ON table(column) [USING FLAT|HNSW|DISKANN[(params)]]
        // Identifiers are read from the statement text and unquoted, like CREATE INDEX (issue #778).
        var text = sql.AsSpan();
        if (!SqlIdentifierScanner.TrySkipKeyword(text, 0, SqlConstants.CREATE, out int cursor)
            || !SqlIdentifierScanner.TrySkipKeyword(text, cursor, "VECTOR", out cursor)
            || !SqlIdentifierScanner.TrySkipKeyword(text, cursor, IndexKeyword, out cursor))
        {
            throw new InvalidOperationException(CreateVectorIndexShape);
        }

        var ifNotExists = TrySkipKeywordSequence(text, cursor, ["IF", "NOT", ExistsKeyword], out int afterIfNotExists);
        if (ifNotExists)
        {
            cursor = afterIfNotExists;
        }

        if (!TryReadDdlIdentifier(text, cursor, out var indexName, out cursor)
            || !SqlIdentifierScanner.TrySkipKeyword(text, cursor, "ON", out cursor)
            || !TryReadDdlIdentifier(text, cursor, out var tableName, out cursor))
        {
            throw new InvalidOperationException(CreateVectorIndexShape);
        }

        // table(column): the column identifier in parentheses, unquoted (a quoted one may contain spaces).
        var openParen = SqlIdentifierScanner.SkipWhitespace(text, cursor);
        int closeParen;
        if (openParen >= text.Length || text[openParen] != '('
            || !TryReadDdlIdentifier(text, openParen + 1, out var columnName, out int afterColumn)
            || (closeParen = SqlIdentifierScanner.SkipWhitespace(text, afterColumn)) >= text.Length
            || text[closeParen] != ')')
        {
            throw new InvalidOperationException("CREATE VECTOR INDEX requires column name in parentheses");
        }

        if (!this.tables.TryGetValue(tableName, out var table))
            throw new InvalidOperationException($"Table '{tableName}' does not exist");

        // Verify the column exists and is a VECTOR type
        var colIndex = table.Columns.IndexOf(columnName);
        if (colIndex < 0)
            throw new InvalidOperationException($"Column '{columnName}' does not exist in table '{tableName}'");
        if (table.ColumnTypes[colIndex] != DataType.Vector)
            throw new InvalidOperationException($"Column '{columnName}' is not a VECTOR type. CREATE VECTOR INDEX requires a VECTOR column.");

        // The USING clause names the index kind and, for DISKANN, the graph's knobs (issue #960).
        var (indexType, parameters) = ReadVectorIndexKind(text, closeParen + 1);

        // IF NOT EXISTS and the index is already declared: nothing to register or build, and no error (issue #1056
        // finding 3). The USING clause was still read first, so a typo in `USING DISKANN(…)` stays loud on a re-run.
        if (ifNotExists && HasDeclaredIndexName(table, indexName))
        {
            return;
        }

        // The vector definition is the persisted record; the definition also mirrors the three vector_index:* keys the
        // extension module consumes, so a reopened database reports the same index it declared.
        table.RegisterIndexDefinition(new PersistedIndexDto
        {
            Name = indexName,
            Columns = [columnName],
            Kind = PersistedIndexDto.VectorKind,
            Algorithm = indexType,
            Parameters = parameters,
            IsUnique = false,
            Sql = sql,
        });

        // Phase 5.4: Build live in-memory index if optimizer is registered
        // Supports DISKANN via VectorIndexManager / DiskAnnIndex
        this.VectorQueryOptimizer?.BuildIndex(table, tableName, columnName, indexType, parameters);
        this.VectorIndexBuiltCallback?.Invoke(tableName, columnName);

        wal?.Log(sql);
    }

    /// <summary>
    /// Reads the optional <c>USING &lt;FLAT|HNSW|DISKANN&gt;[( key = value, … )]</c> clause that follows the indexed
    /// column of <c>CREATE VECTOR INDEX</c> (issue #960).
    /// </summary>
    /// <param name="text">The statement text.</param>
    /// <param name="cursor">The index just past the column list's closing parenthesis.</param>
    /// <returns>
    /// The declared index kind (<c>FLAT</c> when the statement names none) and, for <c>DISKANN</c>, the canonical
    /// parameter map — <see langword="null"/> when the statement named no parameter.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// A <c>USING DISKANN</c> parameter list is unterminated, or names a key, value or bound the grammar does not
    /// accept. The statement registers nothing then.
    /// </exception>
    private static (string IndexType, SortedDictionary<string, string>? Parameters) ReadVectorIndexKind(
        ReadOnlySpan<char> text,
        int cursor)
    {
        const string Flat = "FLAT";
        const string Hnsw = "HNSW";
        const string DiskAnn = "DISKANN";

        if (!SqlIdentifierScanner.TrySkipKeyword(text, cursor, "USING", out int afterUsing) ||
            !SqlIdentifierScanner.TryReadIdentifier(text, afterUsing, out int typeStart, out int typeEnd))
        {
            return (Flat, null);
        }

        var kind = text[typeStart..typeEnd];
        if (kind.Equals(Hnsw, StringComparison.OrdinalIgnoreCase))
        {
            // `USING HNSW(M = 16, …)` keeps today's reading: the kind is honoured and a parameter list after it is not
            // interpreted here (issue #960 keeps this change to DISKANN).
            return (Hnsw, null);
        }

        if (!kind.Equals(DiskAnn, StringComparison.OrdinalIgnoreCase))
        {
            return (Flat, null);
        }

        int open = SqlIdentifierScanner.SkipWhitespace(text, typeEnd);
        if (open >= text.Length || text[open] != '(')
        {
            return (DiskAnn, null);
        }

        int close = text[open..].IndexOf(')');
        if (close < 0)
        {
            throw new InvalidOperationException(
                "USING DISKANN parameter list is missing its closing parenthesis");
        }

        var parameters = DiskAnnParameters.Parse(new string(text[(open + 1)..(open + close)]));
        return (DiskAnn, parameters.Count == 0 ? null : parameters);
    }

    /// <summary>
    /// Executes DROP VECTOR INDEX statement.
    /// Syntax: DROP VECTOR INDEX idx_name ON table
    /// </summary>
    private void ExecuteDropVectorIndex(string sql, string[] parts, IWAL? wal)
    {
        if (this.isReadOnly)
            throw new ReadOnlyDatabaseException("Cannot drop vector index in readonly mode");

        // Expected: DROP VECTOR INDEX idx_name [ON table] — read like DROP INDEX, so a quoted name resolves.
        if (!TryReadDdlObjectName(sql, ["DROP", "VECTOR", IndexKeyword], null, out var indexName, out _))
            throw new InvalidOperationException("DROP VECTOR INDEX requires an index name");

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

    /// <summary>Maps PostgreSQL's SERIAL family to the integer column type with an implicit auto-increment.</summary>
    private static bool TryMapPostgresSerial(string declaredType, out string mappedType)
    {
        switch (declaredType.Trim().ToUpperInvariant())
        {
            case "SERIAL":
            case "SERIAL4":
                mappedType = "INTEGER";
                return true;
            case "BIGSERIAL":
            case "SERIAL8":
                mappedType = "BIGINT";
                return true;
            case "SMALLSERIAL":
            case "SERIAL2":
                mappedType = "SMALLINT";
                return true;
            default:
                mappedType = declaredType;
                return false;
        }
    }
}
