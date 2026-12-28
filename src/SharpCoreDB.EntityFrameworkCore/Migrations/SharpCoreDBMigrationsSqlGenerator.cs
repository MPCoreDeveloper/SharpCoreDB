using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Update;

namespace SharpCoreDB.EntityFrameworkCore.Migrations;

/// <summary>
/// SQL generator for SharpCoreDB migrations.
/// Generates the DDL the engine reads: CREATE/DROP TABLE and INDEX, column changes and renames, key and unique
/// constraints, foreign keys, and the data operations of a migration (issue #950).
/// </summary>
public class SharpCoreDBMigrationsSqlGenerator : MigrationsSqlGenerator
{
    /// <summary>
    /// Initializes a new instance of the SharpCoreDBMigrationsSqlGenerator class.
    /// </summary>
    public SharpCoreDBMigrationsSqlGenerator(
        MigrationsSqlGeneratorDependencies dependencies,
        ICommandBatchPreparer commandBatchPreparer)
        : base(dependencies)
    {
    }

    /// <inheritdoc />
    protected override void Generate(MigrationOperation operation, IModel? model, MigrationCommandListBuilder builder)
    {
        switch (operation)
        {
            case CreateTableOperation createTableOp:
                GenerateCreateTable(createTableOp, model, builder);
                break;
            case DropTableOperation dropTableOp:
                GenerateDropTable(dropTableOp, builder);
                break;
            case CreateIndexOperation createIndexOp:
                GenerateCreateIndex(createIndexOp, model, builder);
                break;
            case DropIndexOperation dropIndexOp:
                GenerateDropIndex(dropIndexOp, builder);
                break;
            case AddColumnOperation addColumnOp:
                GenerateAddColumn(addColumnOp, model, builder);
                break;
            case DropColumnOperation dropColumnOp:
                GenerateDropColumn(dropColumnOp, builder);
                break;
            case RenameTableOperation renameTableOp:
                GenerateRenameTable(renameTableOp, builder);
                break;
            case AlterColumnOperation alterColumnOp:
                GenerateAlterColumn(alterColumnOp, model, builder);
                break;
            case InsertDataOperation insertDataOp:
                GenerateInsertOrReplace(insertDataOp, model, builder);
                break;
            case UpdateDataOperation updateDataOp:
                GenerateUpdateData(updateDataOp, model, builder);
                break;
            case AddPrimaryKeyOperation addPrimaryKeyOp:
                GenerateAddPrimaryKey(addPrimaryKeyOp, model, builder);
                break;
            case DropPrimaryKeyOperation dropPrimaryKeyOp:
                GenerateDropPrimaryKey(dropPrimaryKeyOp, builder);
                break;
            case AddForeignKeyOperation addForeignKeyOp:
                GenerateAddForeignKey(addForeignKeyOp, model, builder);
                break;
            case DropForeignKeyOperation dropForeignKeyOp:
                GenerateDropForeignKey(dropForeignKeyOp, builder);
                break;
            case AddUniqueConstraintOperation addUniqueOp:
                GenerateAddUniqueConstraint(addUniqueOp, builder);
                break;
            case DropUniqueConstraintOperation dropUniqueOp:
                GenerateDropUniqueConstraint(dropUniqueOp, builder);
                break;
            case RenameColumnOperation renameColumnOp:
                GenerateRenameColumn(renameColumnOp, builder);
                break;
            case RenameIndexOperation renameIndexOp:
                GenerateRenameIndex(renameIndexOp, model, builder);
                break;
            case EnsureSchemaOperation ensureSchemaOp:
                GenerateEnsureSchema(ensureSchemaOp, builder);
                break;
            case SqlOperation sqlOp:
                GenerateSql(sqlOp, builder);
                break;
            default:
                base.Generate(operation, model, builder);
                break;
        }
    }

    /// <summary>
    /// Generates CREATE TABLE SQL.
    /// </summary>
    protected virtual void GenerateCreateTable(CreateTableOperation operation, IModel? model, MigrationCommandListBuilder builder)
    {
        builder
            .Append("CREATE TABLE ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Name, operation.Schema))
            .Append(" (");

        using (builder.Indent())
        {
            for (var i = 0; i < operation.Columns.Count; i++)
            {
                var column = operation.Columns[i];
                if (i > 0)
                {
                    builder.Append(",");
                }

                builder.AppendLine();
                ColumnDefinition(column, model, builder);
            }

            if (operation.PrimaryKey != null)
            {
                builder.Append(",").AppendLine();
                PrimaryKeyConstraint(operation.PrimaryKey, model, builder);
            }

            foreach (var uniqueConstraint in operation.UniqueConstraints)
            {
                builder.Append(",").AppendLine();
                AppendConstraintName(uniqueConstraint.Name, builder);
                builder.Append("UNIQUE ");
                AppendColumnList(uniqueConstraint.Columns, builder);
            }

            foreach (var foreignKey in operation.ForeignKeys)
            {
                builder.Append(",").AppendLine();
                AppendConstraintName(foreignKey.Name, builder);
                AppendForeignKeyDefinition(foreignKey, builder);
            }

            builder.AppendLine();
        }

        builder.Append(")");
        builder.AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
        builder.EndCommand();

        // A temporal entity (issue #802) also needs its history table, with the same column shape and no key.
        if (IsTemporalTable(operation, model))
        {
            GenerateHistoryTable(operation, model, builder);
        }
    }

    /// <summary>
    /// Whether the table a migration operation creates belongs to a temporal entity (<c>HasPeriodStart()</c> /
    /// <c>HasPeriodEnd()</c>).
    /// </summary>
    private static bool IsTemporalTable(CreateTableOperation operation, IModel? model)
    {
        if (model is null)
        {
            return false;
        }

        var entityType = model.GetEntityTypes()
            .FirstOrDefault(candidate => string.Equals(
                candidate.GetTableName(), operation.Name, StringComparison.OrdinalIgnoreCase));
        return entityType?.FindAnnotation(SharpCoreDBTemporalPropertyExtensions.TemporalAnnotation)?.Value is true;
    }

    /// <summary>Generates the <c>CREATE TABLE &lt;name&gt;_History</c> command of a temporal entity.</summary>
    protected virtual void GenerateHistoryTable(
        CreateTableOperation operation, IModel? model, MigrationCommandListBuilder builder)
    {
        builder
            .Append("CREATE TABLE ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(
                operation.Name + SharpCoreDBTemporalPropertyExtensions.HistoryTableSuffix, operation.Schema))
            .Append(" (");

        using (builder.Indent())
        {
            for (var i = 0; i < operation.Columns.Count; i++)
            {
                if (i > 0)
                {
                    builder.Append(",");
                }

                builder.AppendLine();
                ColumnDefinition(operation.Columns[i], model, builder);
            }

            builder.AppendLine();
        }

        builder.Append(")");
        builder.AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
        builder.EndCommand();
    }

    /// <summary>
    /// Generates CREATE INDEX SQL. A vector index (<c>HasVectorIndex</c>, issue #946) is a real EF index carrying the
    /// algorithm annotation, so the operation the migrations model differ derives from it declares the engine's
    /// <c>CREATE VECTOR INDEX … USING &lt;algorithm&gt;</c> instead (issue #1035) — the same statement
    /// <c>EnsureCreated</c> emits.
    /// </summary>
    protected virtual void GenerateCreateIndex(CreateIndexOperation operation, IModel? model, MigrationCommandListBuilder builder)
    {
        if (VectorIndexAlgorithm(operation, model) is { } algorithm)
        {
            GenerateCreateVectorIndex(operation, algorithm, builder);
            return;
        }

        if (JsonIndexPath(operation, model) is { } jsonPath)
        {
            GenerateCreateJsonIndex(operation, jsonPath, builder);
            return;
        }

        builder.Append("CREATE ");

        if (operation.IsUnique)
        {
            builder.Append("UNIQUE ");
        }

        builder
            .Append("INDEX ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Name))
            .Append(" ON ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Table, operation.Schema))
            .Append(" (");

        for (var i = 0; i < operation.Columns.Length; i++)
        {
            if (i > 0)
            {
                builder.Append(", ");
            }

            builder.Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Columns[i]));
        }

        builder.Append(")");
        builder.AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
        builder.EndCommand();
    }

    /// <summary>
    /// Generates the engine's <c>CREATE VECTOR INDEX name ON table(column) USING &lt;algorithm&gt;</c> for a vector
    /// index (issue #1035), the statement <c>EnsureCreated</c> emits for <c>HasVectorIndex</c>. A vector index covers
    /// exactly one column; an operation naming several cannot be one and is refused by name instead of emitting DDL
    /// the engine would read as something else.
    /// </summary>
    /// <param name="operation">The create-index operation carrying the vector index's algorithm.</param>
    /// <param name="algorithm">The declared algorithm (<c>FLAT</c>, <c>HNSW</c> or <c>DISKANN</c>).</param>
    /// <param name="builder">The command list builder.</param>
    /// <exception cref="InvalidOperationException">The operation names more than one column.</exception>
    protected virtual void GenerateCreateVectorIndex(
        CreateIndexOperation operation, string algorithm, MigrationCommandListBuilder builder)
    {
        if (operation.Columns.Length != 1)
        {
            throw new InvalidOperationException(
                $"The vector index '{operation.Name}' on table '{operation.Table}' covers " +
                $"{operation.Columns.Length} columns: SharpCoreDB's CREATE VECTOR INDEX takes exactly one " +
                "VECTOR column.");
        }

        AppendVectorIndexCommand(
            builder, operation.Name, operation.Table, operation.Schema, operation.Columns[0], algorithm);
    }

    /// <summary>
    /// Appends the engine's <c>CREATE VECTOR INDEX name ON table(column) USING &lt;algorithm&gt;</c> command (issue
    /// #1035) — the statement both the create and the rename path of a vector index emit.
    /// </summary>
    /// <param name="builder">The command list builder.</param>
    /// <param name="name">The index name.</param>
    /// <param name="table">The table the index is on.</param>
    /// <param name="schema">The table's schema, when it has one.</param>
    /// <param name="column">The single VECTOR column the index covers.</param>
    /// <param name="algorithm">The declared algorithm (<c>FLAT</c>, <c>HNSW</c> or <c>DISKANN</c>).</param>
    private void AppendVectorIndexCommand(
        MigrationCommandListBuilder builder,
        string name,
        string? table,
        string? schema,
        string column,
        string algorithm)
    {
        builder
            .Append("CREATE VECTOR INDEX ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(name))
            .Append(" ON ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(table, schema))
            .Append("(")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(column))
            .Append(") USING ")
            .Append(algorithm);

        builder.AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
        builder.EndCommand();
    }

    /// <summary>
    /// Issue #1035: the vector index algorithm a create-index operation declares, or <see langword="null"/> when the
    /// operation is an ordinary index. An annotation on the model's <c>IIndex</c> does not reach the relational model
    /// (<c>ITableIndex</c> carries none of it), so the algorithm is read from the operation itself when a hand-written
    /// migration puts it there, and otherwise from the target model's index of the same table and name — the way EF
    /// Core's own providers read their model annotations in the SQL generator.
    /// </summary>
    /// <param name="operation">The create-index operation.</param>
    /// <param name="model">The target model, when the caller has one.</param>
    /// <returns>The algorithm (<c>FLAT</c>, <c>HNSW</c> or <c>DISKANN</c>), or <see langword="null"/>.</returns>
    private static string? VectorIndexAlgorithm(CreateIndexOperation operation, IModel? model)
    {
        if (operation.FindAnnotation(SharpCoreDBVectorIndexExtensions.VectorIndexAlgorithmAnnotation)?.Value
            is string declared)
        {
            return declared;
        }

        return FindIndex(operation.Table, operation.Name, model)?
            .FindAnnotation(SharpCoreDBVectorIndexExtensions.VectorIndexAlgorithmAnnotation)?.Value as string;
    }

    /// <summary>
    /// Generates the engine's <c>CREATE JSON INDEX name ON table(column) FOR ('$.path')</c> for a JSON path index
    /// (issue #1078) — the statement <c>EnsureCreated</c> emits for <c>HasJsonIndex</c>, and the one the engine reads
    /// for a path index (issue #957). A path index covers exactly one column and one path; an operation naming several
    /// columns cannot be one and is refused by name instead of emitting DDL the engine would read as something else.
    /// </summary>
    /// <param name="operation">The create-index operation carrying the JSON path.</param>
    /// <param name="path">The declared JSON path (<c>$.Address.City</c>).</param>
    /// <param name="builder">The command list builder.</param>
    /// <exception cref="InvalidOperationException">The operation names more than one column, or is unique.</exception>
    protected virtual void GenerateCreateJsonIndex(
        CreateIndexOperation operation, string path, MigrationCommandListBuilder builder)
    {
        if (operation.Columns.Length != 1)
        {
            throw new InvalidOperationException(
                $"The JSON index '{operation.Name}' on table '{operation.Table}' covers " +
                $"{operation.Columns.Length} columns: SharpCoreDB's CREATE JSON INDEX takes exactly one " +
                "document column.");
        }

        AppendJsonIndexCommand(builder, operation.Name, operation.Table, operation.Schema, operation.Columns[0], path);
    }

    /// <summary>
    /// Appends the engine's <c>CREATE JSON INDEX name ON table(column) FOR ('$.path')</c> command (issue #1078) — the
    /// statement both the create and the rename path of a JSON path index emit.
    /// </summary>
    /// <param name="builder">The command list builder.</param>
    /// <param name="name">The index name.</param>
    /// <param name="table">The table the index is on.</param>
    /// <param name="schema">The table's schema, when it has one.</param>
    /// <param name="column">The single document column the index covers.</param>
    /// <param name="path">The declared JSON path.</param>
    private void AppendJsonIndexCommand(
        MigrationCommandListBuilder builder,
        string name,
        string? table,
        string? schema,
        string column,
        string path)
    {
        builder
            .Append("CREATE JSON INDEX ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(name))
            .Append(" ON ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(table, schema))
            .Append("(")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(column))
            .Append(") FOR ('")
            .Append(path.Replace("'", "''", StringComparison.Ordinal))
            .Append("')");

        builder.AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
        builder.EndCommand();
    }

    /// <summary>
    /// Issue #1078: the JSON path a create-index operation declares, or <see langword="null"/> when the operation is
    /// an ordinary index. The path is read from the operation itself when a hand-written migration puts it there, and
    /// otherwise from the target model's index of the same table and name — the way the vector index's algorithm is
    /// read (<see cref="VectorIndexAlgorithm"/>).
    /// </summary>
    /// <param name="operation">The create-index operation.</param>
    /// <param name="model">The target model, when the caller has one.</param>
    /// <returns>The JSON path, or <see langword="null"/>.</returns>
    private static string? JsonIndexPath(CreateIndexOperation operation, IModel? model)
    {
        if (operation.FindAnnotation(SharpCoreDBJsonIndexExtensions.JsonIndexPathAnnotation)?.Value
            is string declared)
        {
            return declared;
        }

        return FindIndex(operation.Table, operation.Name, model)?
            .FindAnnotation(SharpCoreDBJsonIndexExtensions.JsonIndexPathAnnotation)?.Value as string;
    }

    /// <summary>
    /// Generates INSERT OR REPLACE (UPSERT) SQL for SharpCoreDB.
    /// </summary>
    protected virtual void GenerateInsertOrReplace(InsertDataOperation operation, IModel? model, MigrationCommandListBuilder builder)
    {
        builder
            .Append("INSERT OR REPLACE INTO ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Table, operation.Schema))
            .Append(" (");

        for (var i = 0; i < operation.Columns.Length; i++)
        {
            if (i > 0)
            {
                builder.Append(", ");
            }

            builder.Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Columns[i]));
        }

        builder.Append(") VALUES ");

        for (var i = 0; i < operation.Values.GetLength(0); i++)
        {
            if (i > 0)
            {
                builder.Append(", ");
            }

            builder.Append("(");

            for (var j = 0; j < operation.Values.GetLength(1); j++)
            {
                if (j > 0)
                {
                    builder.Append(", ");
                }

                var value = operation.Values[i, j];
                builder.Append(GenerateLiteral(value));
            }

            builder.Append(")");
        }

        builder.AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
        builder.EndCommand();
    }

    /// <summary>
    /// Generates one <c>UPDATE … SET … WHERE …</c> statement per key row of an <see cref="UpdateDataOperation"/>,
    /// which is how a migration edits rows that already exist (issue #950).
    /// </summary>
    protected virtual void GenerateUpdateData(
        UpdateDataOperation operation, IModel? model, MigrationCommandListBuilder builder)
    {
        // An update without a value column has nothing to set; EF never emits one and an empty statement is noise.
        if (operation.Columns.Length == 0)
        {
            return;
        }

        for (var row = 0; row < operation.KeyValues.GetLength(0); row++)
        {
            builder
                .Append("UPDATE ")
                .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Table, operation.Schema))
                .Append(" SET ");

            for (var i = 0; i < operation.Columns.Length; i++)
            {
                if (i > 0)
                {
                    builder.Append(", ");
                }

                builder
                    .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Columns[i]))
                    .Append(" = ")
                    .Append(GenerateLiteral(
                        row < operation.Values.GetLength(0) ? operation.Values[row, i] : null));
            }

            builder.Append(" WHERE ");

            for (var i = 0; i < operation.KeyColumns.Length; i++)
            {
                if (i > 0)
                {
                    builder.Append(" AND ");
                }

                var key = operation.KeyValues[row, i];
                builder.Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.KeyColumns[i]));

                // A NULL key part is only equal to another NULL through IS NULL, never through = NULL.
                if (key == null)
                {
                    builder.Append(" IS NULL");
                }
                else
                {
                    builder.Append(" = ").Append(GenerateLiteral(key));
                }
            }

            builder.AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
            builder.EndCommand();
        }
    }

    /// <summary>
    /// Generates <c>ALTER TABLE … ADD [CONSTRAINT name] PRIMARY KEY (…)</c> (issue #950). The engine reads it as
    /// the table key it is, the same key a <c>CREATE TABLE … PRIMARY KEY (…)</c> declares.
    /// </summary>
    protected virtual void GenerateAddPrimaryKey(
        AddPrimaryKeyOperation operation, IModel? model, MigrationCommandListBuilder builder)
    {
        builder
            .Append("ALTER TABLE ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Table, operation.Schema))
            .Append(" ADD ");

        AppendConstraintName(operation.Name, builder);
        builder.Append("PRIMARY KEY ");
        AppendColumnList(operation.Columns, builder);

        builder.AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
        builder.EndCommand();
    }

    /// <summary>
    /// Generates <c>ALTER TABLE … DROP CONSTRAINT name</c> for a primary key (issue #950). Without a name the
    /// engine's deterministic name (<c>PRIMARY_KEY:&lt;table&gt;</c>) is dropped, which is what it reports for an
    /// unnamed key.
    /// </summary>
    protected virtual void GenerateDropPrimaryKey(
        DropPrimaryKeyOperation operation, MigrationCommandListBuilder builder)
    {
        GenerateDropConstraint(
            operation.Schema,
            operation.Table,
            operation.Name ?? $"PRIMARY_KEY:{operation.Table}",
            builder);
    }

    /// <summary>
    /// Generates <c>ALTER TABLE … ADD [CONSTRAINT name] FOREIGN KEY (…) REFERENCES …</c> with the referential
    /// actions the engine models (issue #950).
    /// </summary>
    protected virtual void GenerateAddForeignKey(
        AddForeignKeyOperation operation, IModel? model, MigrationCommandListBuilder builder)
    {
        builder
            .Append("ALTER TABLE ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Table, operation.Schema))
            .Append(" ADD ");

        AppendConstraintName(operation.Name, builder);
        AppendForeignKeyDefinition(operation, builder);

        builder.AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
        builder.EndCommand();
    }

    /// <summary>
    /// Generates <c>ALTER TABLE … DROP CONSTRAINT name</c> for a foreign key (issue #950). The engine addresses a
    /// constraint by its name, so an operation that carries none becomes a documented no-op command.
    /// </summary>
    protected virtual void GenerateDropForeignKey(
        DropForeignKeyOperation operation, MigrationCommandListBuilder builder)
    {
        GenerateDropNamedConstraint(operation.Schema, operation.Table, operation.Name, "foreign key", builder);
    }

    /// <summary>
    /// Generates <c>ALTER TABLE … ADD [CONSTRAINT name] UNIQUE (…)</c> (issue #950).
    /// </summary>
    protected virtual void GenerateAddUniqueConstraint(
        AddUniqueConstraintOperation operation, MigrationCommandListBuilder builder)
    {
        builder
            .Append("ALTER TABLE ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Table, operation.Schema))
            .Append(" ADD ");

        AppendConstraintName(operation.Name, builder);
        builder.Append("UNIQUE ");
        AppendColumnList(operation.Columns, builder);

        builder.AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
        builder.EndCommand();
    }

    /// <summary>
    /// Generates <c>ALTER TABLE … DROP CONSTRAINT name</c> for a unique constraint (issue #950); see
    /// <see cref="GenerateDropForeignKey"/> for an operation that carries no name.
    /// </summary>
    protected virtual void GenerateDropUniqueConstraint(
        DropUniqueConstraintOperation operation, MigrationCommandListBuilder builder)
    {
        GenerateDropNamedConstraint(operation.Schema, operation.Table, operation.Name, "unique constraint", builder);
    }

    /// <summary>
    /// Generates <c>ALTER TABLE … RENAME COLUMN old TO new</c> (issue #950). The engine carries the rename into the
    /// table's constraints and indexes, so nothing else has to be re-stated.
    /// </summary>
    protected virtual void GenerateRenameColumn(RenameColumnOperation operation, MigrationCommandListBuilder builder)
    {
        builder
            .Append("ALTER TABLE ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Table, operation.Schema))
            .Append(" RENAME COLUMN ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Name))
            .Append(" TO ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.NewName));

        builder.AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
        builder.EndCommand();
    }

    /// <summary>
    /// Emits EnsureSchema as a comment-only command (issue #950): the provider maps no schemas into migrations, so
    /// there is no schema for a migration to create and an empty command keeps the migration's shape intact.
    /// </summary>
    protected virtual void GenerateEnsureSchema(EnsureSchemaOperation operation, MigrationCommandListBuilder builder)
    {
        builder.Append(Dependencies.SqlGenerationHelper.GenerateComment(
            $"EnsureSchema \"{operation.Name}\" is a no-op: SharpCoreDB migrations do not carry schemas."));
        builder.EndCommand();
    }

    /// <summary>
    /// Passes a <see cref="SqlOperation"/>'s SQL through unchanged (issue #950); it is already SharpCoreDB SQL.
    /// </summary>
    protected virtual void GenerateSql(SqlOperation operation, MigrationCommandListBuilder builder)
    {
        builder.Append(operation.Sql);
        builder.AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
        builder.EndCommand(operation.SuppressTransaction);
    }

    /// <summary>
    /// Generates the DROP and CREATE of a renamed index (issue #950). SharpCoreDB has no
    /// <c>ALTER INDEX … RENAME TO</c>, so the index is dropped and recreated under its new name from the definition
    /// the target model holds. When the model has no such index the operation becomes a documented no-op command
    /// instead of guessing a column list.
    /// </summary>
    protected virtual void GenerateRenameIndex(
        RenameIndexOperation operation, IModel? model, MigrationCommandListBuilder builder)
    {
        var index = FindIndex(operation, model);

        if (index is null)
        {
            builder.Append(Dependencies.SqlGenerationHelper.GenerateComment(
                $"SharpCoreDB cannot rename index \"{operation.Name}\" to \"{operation.NewName}\" on " +
                $"\"{operation.Table}\": the model holds no index definition to recreate it from."));
            builder.EndCommand();
            return;
        }

        builder
            .Append("DROP INDEX IF EXISTS ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Name))
            .AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
        builder.EndCommand();

        // An index over a complex property has no column of its own; only the scalar properties are columns.
        var columns = index.Properties
            .OfType<IReadOnlyProperty>()
            .Select(static property => property.GetColumnName())
            .ToList();

        // Issue #1035: a renamed vector index is still a vector index — recreated with the algorithm the model's index
        // carries, not as a plain CREATE INDEX over a VECTOR column.
        if (columns.Count == 1
            && index.FindAnnotation(SharpCoreDBVectorIndexExtensions.VectorIndexAlgorithmAnnotation)?.Value
                is string algorithm)
        {
            AppendVectorIndexCommand(
                builder, operation.NewName, operation.Table, operation.Schema, columns[0], algorithm);
            return;
        }

        // Issue #1078: a renamed JSON path index is still a JSON path index — recreated with the path the model's
        // index carries, not as a plain CREATE INDEX over a document column.
        if (columns.Count == 1
            && index.FindAnnotation(SharpCoreDBJsonIndexExtensions.JsonIndexPathAnnotation)?.Value is string jsonPath)
        {
            AppendJsonIndexCommand(
                builder, operation.NewName, operation.Table, operation.Schema, columns[0], jsonPath);
            return;
        }

        builder.Append("CREATE ");

        if (index.IsUnique)
        {
            builder.Append("UNIQUE ");
        }

        builder
            .Append("INDEX ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.NewName))
            .Append(" ON ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Table, operation.Schema))
            .Append(" ");

        AppendColumnList(columns, builder);

        builder.AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
        builder.EndCommand();
    }

    /// <summary>
    /// Generates <c>ALTER TABLE … DROP CONSTRAINT name</c>, the form the engine reads for every constraint kind
    /// it can drop.
    /// </summary>
    private void GenerateDropConstraint(
        string? schema, string table, string name, MigrationCommandListBuilder builder)
    {
        builder
            .Append("ALTER TABLE ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(table, schema))
            .Append(" DROP CONSTRAINT ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(name));

        builder.AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
        builder.EndCommand();
    }

    /// <summary>
    /// Generates <c>ALTER TABLE … DROP CONSTRAINT name</c> for a constraint the engine can only address by its
    /// declared name; an operation without one is emitted as a comment-only command naming the constraint kind.
    /// </summary>
    private void GenerateDropNamedConstraint(
        string? schema, string table, string? name, string kind, MigrationCommandListBuilder builder)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            builder.Append(Dependencies.SqlGenerationHelper.GenerateComment(
                $"Cannot drop the unnamed {kind} of table \"{table}\": " +
                "SharpCoreDB addresses a constraint by its name."));
            builder.EndCommand();
            return;
        }

        GenerateDropConstraint(schema, table, name, builder);
    }

    /// <summary>
    /// Appends the <c>CONSTRAINT name </c> prefix of a constraint definition, which is omitted when the constraint has
    /// no name.
    /// </summary>
    private void AppendConstraintName(string? name, MigrationCommandListBuilder builder)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return;
        }

        builder
            .Append("CONSTRAINT ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(name))
            .Append(" ");
    }

    /// <summary>
    /// Appends a parenthesised, delimited column list.
    /// </summary>
    private void AppendColumnList(IReadOnlyList<string> columns, MigrationCommandListBuilder builder)
    {
        builder.Append("(");

        for (var i = 0; i < columns.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(", ");
            }

            builder.Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(columns[i]));
        }

        builder.Append(")");
    }

    /// <summary>
    /// Appends the body of a foreign key constraint — <c>FOREIGN KEY (…) REFERENCES p [(…)]</c> plus the referential
    /// actions the engine models. <see cref="ReferentialAction.SetDefault"/> is not one of them and is left out
    /// rather than written as a clause the engine would ignore.
    /// </summary>
    private void AppendForeignKeyDefinition(AddForeignKeyOperation operation, MigrationCommandListBuilder builder)
    {
        builder.Append("FOREIGN KEY ");
        AppendColumnList(operation.Columns, builder);
        builder
            .Append(" REFERENCES ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(
                operation.PrincipalTable, operation.PrincipalSchema));

        if (operation.PrincipalColumns is { Length: > 0 } principalColumns)
        {
            builder.Append(" ");
            AppendColumnList(principalColumns, builder);
        }

        if (ReferentialActionSql(operation.OnDelete) is { } onDelete)
        {
            builder.Append(" ON DELETE ").Append(onDelete);
        }

        if (ReferentialActionSql(operation.OnUpdate) is { } onUpdate)
        {
            builder.Append(" ON UPDATE ").Append(onUpdate);
        }
    }

    /// <summary>
    /// The SQL spelling of a referential action, or <see langword="null"/> when there is nothing to emit: no action, or
    /// an action the engine does not model.
    /// </summary>
    private static string? ReferentialActionSql(ReferentialAction action) => action switch
    {
        ReferentialAction.Cascade => "CASCADE",
        ReferentialAction.Restrict => "RESTRICT",
        ReferentialAction.SetNull => "SET NULL",
        _ => null,
    };

    /// <summary>
    /// The index a renamed index operation recreates, read from the target model; <see langword="null"/> when the model
    /// does not describe it.
    /// </summary>
    private static IIndex? FindIndex(RenameIndexOperation operation, IModel? model) =>
        FindIndex(operation.Table, operation.NewName, model);

    /// <summary>
    /// The model's index of a table and database name, or <see langword="null"/> when the model does not describe it.
    /// </summary>
    /// <param name="table">The table the index is on.</param>
    /// <param name="name">The index's database name.</param>
    /// <param name="model">The model to look the index up in.</param>
    /// <returns>The index, or <see langword="null"/>.</returns>
    private static IIndex? FindIndex(string? table, string? name, IModel? model)
    {
        if (model is null || table is null || string.IsNullOrEmpty(name))
        {
            return null;
        }

        foreach (var entityType in model.GetEntityTypes())
        {
            if (!string.Equals(entityType.GetTableName(), table, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var index = entityType.GetIndexes().FirstOrDefault(candidate => string.Equals(
                candidate.GetDatabaseName(), name, StringComparison.OrdinalIgnoreCase));

            if (index is not null)
            {
                return index;
            }
        }

        return null;
    }

    /// <summary>
    /// The SQL literal of a data-migration value: <c>NULL</c> for a null, the mapped literal otherwise.
    /// </summary>
    private string GenerateLiteral(object? value)
    {
        return value == null
            ? "NULL"
            : Dependencies.TypeMappingSource.GetMapping(value.GetType()).GenerateSqlLiteral(value);
    }

    /// <inheritdoc />
    /// <summary>
    /// Generates column definition SQL with support for COLLATE clause and AUTOINCREMENT.
    /// </summary>
    protected override void ColumnDefinition(AddColumnOperation operation, IModel? model, MigrationCommandListBuilder builder)
    {
        builder
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Name))
            .Append(" ")
            .Append(operation.ColumnType ?? GetColumnType(operation.Schema, operation.Table, operation.Name, operation, model));

        // ✅ EF Core COLLATE Phase 1: Emit COLLATE clause if specified
        if (!string.IsNullOrWhiteSpace(operation.Collation))
        {
            builder
                .Append(" COLLATE ")
                .Append(operation.Collation);
        }

        if (!operation.IsNullable)
        {
            builder.Append(" NOT NULL");
        }

        // Support for server-generated integer keys (matches SQLite behavior)
        // We add AUTOINCREMENT for all integer/long columns (the model customizer
        // ensures only PKs get ValueGeneratedOnAdd, so this is safe).
        if (operation.ClrType == typeof(int) || operation.ClrType == typeof(long))
        {
            builder.Append(" AUTOINCREMENT");
        }

        if (operation.DefaultValue != null)
        {
            builder
                .Append(" DEFAULT ")
                .Append(Dependencies.TypeMappingSource.GetMapping(operation.DefaultValue.GetType()).GenerateSqlLiteral(operation.DefaultValue));
        }
        else if (!string.IsNullOrWhiteSpace(operation.DefaultValueSql))
        {
            builder
                .Append(" DEFAULT ")
                .Append(operation.DefaultValueSql);
        }
    }

    /// <summary>
    /// Generates DROP TABLE SQL.
    /// </summary>
    protected virtual void GenerateDropTable(DropTableOperation operation, MigrationCommandListBuilder builder)
    {
        builder
            .Append("DROP TABLE IF EXISTS ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Name, operation.Schema));

        builder.AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
        builder.EndCommand();
    }

    /// <summary>
    /// Generates DROP INDEX SQL.
    /// </summary>
    protected virtual void GenerateDropIndex(DropIndexOperation operation, MigrationCommandListBuilder builder)
    {
        builder
            .Append("DROP INDEX IF EXISTS ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Name));

        builder.AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
        builder.EndCommand();
    }

    /// <summary>
    /// Generates ALTER TABLE ADD COLUMN SQL.
    /// </summary>
    protected virtual void GenerateAddColumn(AddColumnOperation operation, IModel? model, MigrationCommandListBuilder builder)
    {
        builder
            .Append("ALTER TABLE ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Table, operation.Schema))
            .Append(" ADD COLUMN ");

        ColumnDefinition(operation, model, builder);

        builder.AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
        builder.EndCommand();
    }

    /// <summary>
    /// Generates ALTER TABLE DROP COLUMN SQL.
    /// </summary>
    protected virtual void GenerateDropColumn(DropColumnOperation operation, MigrationCommandListBuilder builder)
    {
        builder
            .Append("ALTER TABLE ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Table, operation.Schema))
            .Append(" DROP COLUMN ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Name));

        builder.AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
        builder.EndCommand();
    }

    /// <summary>
    /// Generates ALTER TABLE RENAME SQL.
    /// </summary>
    protected virtual void GenerateRenameTable(RenameTableOperation operation, MigrationCommandListBuilder builder)
    {
        builder
            .Append("ALTER TABLE ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Name, operation.Schema))
            .Append(" RENAME TO ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.NewName, operation.NewSchema));

        builder.AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
        builder.EndCommand();
    }

    /// <summary>
    /// Generates ALTER TABLE ALTER COLUMN SQL.
    /// SharpCoreDB recreates the column with the new type since ALTER COLUMN is limited.
    /// </summary>
    protected virtual void GenerateAlterColumn(AlterColumnOperation operation, IModel? model, MigrationCommandListBuilder builder)
    {
        // SharpCoreDB doesn't support ALTER COLUMN natively — use ADD + copy + DROP pattern
        // For now, emit ALTER TABLE ALTER COLUMN which the engine can handle for type changes
        builder
            .Append("ALTER TABLE ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Table, operation.Schema))
            .Append(" ALTER COLUMN ")
            .Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Name))
            .Append(" ")
            .Append(operation.ColumnType ?? GetColumnType(operation.Schema, operation.Table, operation.Name, operation, model));

        if (!operation.IsNullable)
        {
            builder.Append(" NOT NULL");
        }

        builder.AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
        builder.EndCommand();
    }

    /// <summary>
    /// Gets the column type for SharpCoreDB.
    /// </summary>
    protected virtual string GetColumnType(string? schema, string table, string name, AddColumnOperation operation, IModel? model)
    {
        var clrType = Nullable.GetUnderlyingType(operation.ClrType) ?? operation.ClrType;

        return clrType switch
        {
            Type t when t == typeof(int) => "INTEGER",
            Type t when t == typeof(long) => "LONG",
            Type t when t == typeof(string) => "TEXT",
            Type t when t == typeof(bool) => "BOOLEAN",
            Type t when t == typeof(double) => "REAL",
            Type t when t == typeof(float) => "REAL",
            Type t when t == typeof(decimal) => "DECIMAL",
            Type t when t == typeof(DateTime) => "DATETIME",
            Type t when t == typeof(DateTimeOffset) => "DATETIME",
            Type t when t == typeof(Guid) => "GUID",
            Type t when t == typeof(byte[]) => "BLOB",
            Type t when t == typeof(byte) => "INTEGER",
            Type t when t == typeof(short) => "INTEGER",
            Type t when t == typeof(sbyte) => "INTEGER",
            Type t when t == typeof(ushort) => "INTEGER",
            Type t when t == typeof(uint) => "INTEGER",
            Type t when t == typeof(ulong) => "LONG",
            Type t when t == typeof(char) => "TEXT",
            // Issue #948: Half is the engine's REAL, UInt128 the zero-padded 39-digit TEXT its mapping stores.
            Type t when t == typeof(Half) => "REAL",
            Type t when t == typeof(UInt128) => "TEXT",
            Type t when t == typeof(TimeSpan) => "TEXT",
            Type t when t == typeof(DateOnly) => "TEXT",
            Type t when t == typeof(TimeOnly) => "TEXT",
            _ => "TEXT"
        };
    }

    /// <summary>
    /// Generates primary key constraint SQL.
    /// </summary>
    protected override void PrimaryKeyConstraint(AddPrimaryKeyOperation operation, IModel? model, MigrationCommandListBuilder builder)
    {
        builder
            .Append("PRIMARY KEY (");

        for (var i = 0; i < operation.Columns.Length; i++)
        {
            if (i > 0)
            {
                builder.Append(", ");
            }

            builder.Append(Dependencies.SqlGenerationHelper.DelimitIdentifier(operation.Columns[i]));
        }

        builder.Append(")");
    }
}
