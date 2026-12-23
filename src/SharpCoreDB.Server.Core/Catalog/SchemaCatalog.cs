// <copyright file="SchemaCatalog.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Server.Core.Catalog;

using System;
using System.Collections.Generic;
using SharpCoreDB.DataStructures;
using SharpCoreDB.Interfaces;
using Proto = SharpCoreDB.Server.Protocol;

/// <summary>
/// Reads the live schema once and describes it for every protocol that needs it — the gRPC
/// <c>GetSchema</c> RPC and the REST <c>/schema</c> endpoint — so the two cannot answer differently.
/// <para>
/// It is built on the engine's client-facing contract (<see cref="IMetadataProvider"/> and
/// <see cref="ITable"/>): <c>TableInfo.PrimaryKeyColumns</c> / <c>UniqueConstraints</c> / <c>RowIdColumn</c> and
/// <c>ColumnInfo.IsPrimaryKey</c> / <c>IsUnique</c> / <c>IsNullable</c> decide the key and nullability, and the
/// index rows come from the same source the <c>information_schema.indexes</c> view reads
/// (<c>IndexCatalog.Describe</c>: the declared hash/B-tree/vector definitions, which survive a reopen).
/// Nothing is inferred: a table without a declared key reports no PRIMARY_KEY constraint, and no name is invented
/// for the schema itself — constraint identifiers are the deterministic strings documented on
/// <see cref="ConstraintDescriptor"/>.
/// </para>
/// <para>
/// A column's ordinal is its zero-based position in <see cref="TableDescriptor.Columns"/>, which is the engine's
/// storage ordinal (the protocol's <c>ColumnMetadata</c> has no ordinal field).
/// </para>
/// </summary>
public static class SchemaCatalog
{
    /// <summary>A column of a table, with its identity flags.</summary>
    /// <param name="Name">Column name.</param>
    /// <param name="Type">Engine type.</param>
    /// <param name="TypeName">The engine's type name (what <c>GetColumns</c> reports).</param>
    /// <param name="IsNullable">Whether the column accepts NULL.</param>
    /// <param name="IsPrimaryKey">Whether the column is part of the primary key.</param>
    /// <param name="IsUnique">Whether the column has a single-column UNIQUE constraint.</param>
    /// <param name="IsAutoIncrement">Whether the column is auto-generated.</param>
    /// <param name="DefaultValue">Declared literal default value, or <c>null</c>.</param>
    /// <param name="DefaultExpression">Declared default expression, or <c>null</c>.</param>
    public sealed record ColumnDescriptor(
        string Name,
        SharpCoreDB.DataType Type,
        string TypeName,
        bool IsNullable,
        bool IsPrimaryKey,
        bool IsUnique,
        bool IsAutoIncrement,
        object? DefaultValue = null,
        string? DefaultExpression = null)
    {
        /// <summary>Gets whether the column is a computed column (issue #874).</summary>
        public bool IsGenerated { get; init; }

        /// <summary>Gets the computed column's expression, or <c>null</c>.</summary>
        public string? GenerationExpression { get; init; }

        /// <summary>Gets the computed column's declared storage keyword (<c>STORED</c>/<c>VIRTUAL</c>), or <c>null</c>.</summary>
        public string? GeneratedStorage { get; init; }

        /// <summary>Gets whether the column is an identity column (issue #874).</summary>
        public bool IsIdentity { get; init; }

        /// <summary>Gets the identity generation (<c>ALWAYS</c>/<c>BY DEFAULT</c>), or <c>null</c>.</summary>
        public string? IdentityGeneration { get; init; }

        /// <summary>Gets the identity start value, or <c>null</c>.</summary>
        public long? IdentityStart { get; init; }

        /// <summary>Gets the identity increment, or <c>null</c>.</summary>
        public long? IdentityIncrement { get; init; }
    }

    /// <summary>An index of a table.</summary>
    /// <param name="Name">Index name.</param>
    /// <param name="TableName">Table the index belongs to.</param>
    /// <param name="ColumnName">Indexed column.</param>
    /// <param name="IndexType">Engine index type (<c>HASH</c>, <c>BTREE</c>, <c>HNSW</c>, <c>DISKANN</c>, <c>FLAT</c>).</param>
    /// <param name="IsUnique">Whether the index enforces uniqueness.</param>
    public sealed record IndexDescriptor(
        string Name,
        string TableName,
        string ColumnName,
        string IndexType,
        bool IsUnique);

    /// <summary>A stored procedure with its declared parameters (issue #658).</summary>
    /// <param name="Name">Procedure name.</param>
    /// <param name="Body">The SQL body between <c>BEGIN</c> and <c>END</c>.</param>
    /// <param name="Parameters">Declared parameters, in declaration order.</param>
    public sealed record ProcedureDescriptor(
        string Name,
        string Body,
        IReadOnlyList<ProcedureParameterInfo> Parameters);

    /// <summary>A table with its columns, constraints and indexes.</summary>
    /// <param name="Name">Table name.</param>
    /// <param name="Columns">Columns in storage-ordinal order.</param>
    /// <param name="Constraints">Constraints (empty when the caller did not ask for them).</param>
    /// <param name="Indexes">Indexes (empty when the caller did not ask for them).</param>
    /// <param name="RowIdColumn">Stable row locator for a table without a declared key, else <c>null</c>.</param>
    /// <param name="Type">Object type — <c>TABLE</c> or <c>VIEW</c> (issue #570).</param>
    public sealed record TableDescriptor(
        string Name,
        IReadOnlyList<ColumnDescriptor> Columns,
        IReadOnlyList<ConstraintDescriptor> Constraints,
        IReadOnlyList<IndexDescriptor> Indexes,
        string? RowIdColumn = null,
        string Type = "TABLE");

    /// <summary>
    /// Builds the gRPC <c>SchemaResponse</c> for a table (or every table).
    /// </summary>
    /// <param name="database">The live database.</param>
    /// <param name="tableName">Optional table filter; <c>null</c> or empty means every table.</param>
    /// <param name="includeIndexes">Whether to fill <c>SchemaResponse.Indexes</c>.</param>
    /// <param name="includeConstraints">Whether to fill <c>TableSchema.Constraints</c>.</param>
    /// <param name="includeCreateTableScript">
    /// Whether to fill <c>TableSchema.create_table_script</c> with the round-trip DDL (issue #574). It is opt-in
    /// because the script is built per table and most clients only want the metadata.
    /// </param>
    /// <param name="includeProcedures">
    /// Whether to fill <c>SchemaResponse.procedures</c> (issue #658). Opt-in for the same reason as the script: the
    /// procedure bodies are not needed by a client that only wants tables.
    /// </param>
    /// <param name="includeSequences">Whether to fill <c>SchemaResponse.sequences</c> (issue #874). Opt-in, like the procedures.</param>
    /// <returns>The response; an unknown table yields no tables.</returns>
    public static Proto.SchemaResponse BuildSchemaResponse(
        IDatabase database,
        string? tableName,
        bool includeIndexes,
        bool includeConstraints,
        bool includeCreateTableScript = false,
        bool includeProcedures = false,
        bool includeSequences = false)
    {
        ArgumentNullException.ThrowIfNull(database);

        var metadata = includeCreateTableScript ? database as IMetadataProvider : null;

        var response = new Proto.SchemaResponse();
        foreach (var table in ReadTables(database, tableName, includeIndexes, includeConstraints))
        {
            var schema = new Proto.TableSchema
            {
                Name = table.Name,
                RowIdColumn = table.RowIdColumn ?? string.Empty,
                Type = table.Type,
                SchemaName = SchemaOf(table.Name),
            };

            if (metadata?.GetCreateTableScript(table.Name) is { } script)
            {
                schema.CreateTableScript = script;
            }

            for (int i = 0; i < table.Columns.Count; i++)
            {
                var column = table.Columns[i];
                var columnMetadata = new Proto.ColumnMetadata
                {
                    Name = column.Name,
                    Type = ToProtocolType(column.Type),
                    Nullable = column.IsNullable,
                    Ordinal = i,
                    // Issue #559: surface the identity/default flags the embedded ColumnInfo already exposes,
                    // so a remote schema consumer matches the local one instead of guessing.
                    IsUnique = column.IsUnique,
                    IsAutoIncrement = column.IsAutoIncrement,
                    DefaultExpression = column.DefaultExpression ?? string.Empty,
                    // Issue #874: computed and identity columns.
                    IsGenerated = column.IsGenerated,
                    GenerationExpression = column.GenerationExpression ?? string.Empty,
                    GeneratedStorage = column.GeneratedStorage ?? string.Empty,
                    IsIdentity = column.IsIdentity,
                    IdentityGeneration = column.IdentityGeneration ?? string.Empty,
                    IdentityStart = column.IdentityStart ?? 0,
                    IdentityIncrement = column.IdentityIncrement ?? 0,
                };

                if (column.DefaultValue is not null && column.DefaultExpression is null)
                {
                    columnMetadata.DefaultValue = ToParameterValue(column.DefaultValue);
                }

                schema.Columns.Add(columnMetadata);
            }

            foreach (var constraint in table.Constraints)
            {
                var entry = new Proto.ConstraintSchema
                {
                    Name = constraint.Name,
                    Type = ToProtocolConstraintType(constraint.Kind),
                    // Issue #574: the foreign-key target and its referential actions, so a client can script or
                    // compare the constraint instead of marking its DDL approximate.
                    ReferencedTable = constraint.ReferencedTable ?? string.Empty,
                    ReferencedConstraint = constraint.ReferencedConstraint ?? string.Empty,
                    OnUpdate = constraint.OnUpdate,
                    OnDelete = constraint.OnDelete,
                };

                foreach (var column in constraint.Columns)
                {
                    entry.Columns.Add(column);
                }

                foreach (var referencedColumn in constraint.ReferencedColumns)
                {
                    if (!string.IsNullOrWhiteSpace(referencedColumn))
                    {
                        entry.ReferencedColumns.Add(referencedColumn);
                    }
                }

                if (constraint.Expression is not null)
                {
                    entry.Expression = constraint.Expression;
                }

                schema.Constraints.Add(entry);
            }

            response.Tables.Add(schema);

            foreach (var index in table.Indexes)
            {
                var entry = new Proto.IndexSchema
                {
                    Name = index.Name,
                    TableName = index.TableName,
                    IsUnique = index.IsUnique,
                    Type = ToProtocolIndexType(index.IndexType),
                };

                entry.Columns.Add(index.ColumnName);
                response.Indexes.Add(entry);
            }
        }

        response.Schemas.AddRange(ReadSchemas(database));

        if (includeProcedures)
        {
            foreach (var procedure in ReadProcedures(database))
            {
                var entry = new Proto.ProcedureSchema
                {
                    Name = procedure.Name,
                    Body = procedure.Body,
                };

                foreach (var parameter in procedure.Parameters)
                {
                    entry.Parameters.Add(new Proto.ProcedureParameterSchema
                    {
                        Name = parameter.Name,
                        TypeName = parameter.TypeName,
                        Mode = ToProtocolParameterMode(parameter.Mode),
                    });
                }

                response.Procedures.Add(entry);
            }
        }

        AddSequences(response, database, includeSequences);
        return response;
    }

    /// <summary>
    /// Fills <c>SchemaResponse.sequences</c> from the metadata contract (issue #874) when the caller asked for them. A
    /// database that is not an <see cref="IMetadataProvider"/> carries none.
    /// </summary>
    /// <param name="response">The response to fill.</param>
    /// <param name="database">The live database.</param>
    /// <param name="includeSequences">Whether the caller asked for sequences.</param>
    private static void AddSequences(Proto.SchemaResponse response, IDatabase database, bool includeSequences)
    {
        if (!includeSequences || database is not IMetadataProvider metadata)
        {
            return;
        }

        foreach (var sequence in metadata.GetSequences())
        {
            var entry = new Proto.SequenceSchema
            {
                Schema = sequence.Schema,
                Name = sequence.Name,
                StartWith = sequence.StartWith,
                IncrementBy = sequence.IncrementBy,
                CreateScript = sequence.GetCreateScript(),
            };

            if (sequence.CurrentValue is { } current)
            {
                entry.CurrentValue = current;
            }

            response.Sequences.Add(entry);
        }
    }

    /// <summary>
    /// Reads the stored procedures of a database (issue #658) from the metadata contract, so gRPC and REST describe
    /// them from one source. A database that is not an <see cref="IMetadataProvider"/> carries none.
    /// </summary>
    /// <param name="database">The live database.</param>
    /// <returns>One descriptor per procedure, ordered by name.</returns>
    public static IReadOnlyList<ProcedureDescriptor> ReadProcedures(IDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);

        if (database is not IMetadataProvider metadata)
        {
            return [];
        }

        var procedures = metadata.GetProcedures();
        var descriptors = new List<ProcedureDescriptor>(procedures.Count);
        foreach (var procedure in procedures)
        {
            descriptors.Add(new ProcedureDescriptor(procedure.Name, procedure.Body, procedure.Parameters));
        }

        return descriptors;
    }

    /// <summary>
    /// Reads the schemas of a database (issue #874) — built-in, created and implied by a table name — so gRPC and REST
    /// list the same ones. A database that is not an <see cref="IMetadataProvider"/> reports none.
    /// </summary>
    /// <param name="database">The live database.</param>
    /// <returns>The schema names, built-in first.</returns>
    public static IReadOnlyList<string> ReadSchemas(IDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);
        return database is IMetadataProvider metadata ? metadata.GetSchemas() : [];
    }

    /// <summary>
    /// The schema a table lives in (issue #874): the prefix of its registered name, or <c>public</c> when it is
    /// unqualified — the split <c>information_schema</c> and <see cref="TableInfo.Schema"/> report.
    /// </summary>
    /// <param name="tableName">The name the table is registered under.</param>
    /// <returns>The schema.</returns>
    public static string SchemaOf(string tableName) => QualifiedName.Split(tableName).Schema;

    /// <summary>Maps a parameter direction to the wire spelling (<c>IN</c>, <c>OUT</c>, <c>INOUT</c>).</summary>
    /// <param name="mode">The parameter direction.</param>
    /// <returns>The wire value.</returns>
    public static string ToProtocolParameterMode(SharpCoreDB.Services.ParameterMode mode) => mode switch
    {
        SharpCoreDB.Services.ParameterMode.Out => "OUT",
        SharpCoreDB.Services.ParameterMode.InOut => "INOUT",
        _ => "IN",
    };

    /// <summary>
    /// Reads the schema of a table (or of every table).
    /// </summary>
    /// <param name="database">The live database.</param>
    /// <param name="tableName">Optional table filter; <c>null</c> or empty means every table.</param>
    /// <param name="includeIndexes">Whether to read indexes (otherwise the list is empty).</param>
    /// <param name="includeConstraints">Whether to read constraints (otherwise the list is empty).</param>
    /// <returns>One descriptor per matching table.</returns>
    public static IReadOnlyList<TableDescriptor> ReadTables(
        IDatabase database,
        string? tableName = null,
        bool includeIndexes = true,
        bool includeConstraints = true)
    {
        ArgumentNullException.ThrowIfNull(database);

        var tables = new List<TableDescriptor>();
        var catalog = database.GetTables();
        foreach (var info in catalog)
        {
            if (!string.IsNullOrWhiteSpace(tableName) &&
                !info.Name.Equals(tableName.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            tables.Add(DescribeTable(database, info, catalog, includeIndexes, includeConstraints));
        }

        return tables;
    }

    /// <summary>Describes one catalog entry of <see cref="ReadTables"/>.</summary>
    private static TableDescriptor DescribeTable(
        IDatabase database, TableInfo info, IReadOnlyList<TableInfo> catalog, bool includeIndexes, bool includeConstraints)
    {
        ITable? table = database.TryGetTable(info.Name, out var found) ? found : null;
        var rawColumns = database.GetColumns(info.Name);

        IReadOnlyList<ConstraintDescriptor> constraints = [];
        if (includeConstraints)
        {
            constraints = TableConstraints.Read(
                info,
                rawColumns,
                table,
                catalog,
                name => database.TryGetTable(name, out var referenced) ? referenced : null);
        }

        return new TableDescriptor(
            info.Name,
            ProjectColumns(rawColumns),
            constraints,
            includeIndexes && table is not null ? ReadIndexes(info.Name, table) : [],
            info.RowIdColumn,
            info.Type);
    }

    private static IReadOnlyList<ColumnDescriptor> ProjectColumns(IReadOnlyList<ColumnInfo> columns)
    {
        var descriptors = new List<ColumnDescriptor>(columns.Count);
        foreach (var column in columns)
        {
            var type = Enum.TryParse<SharpCoreDB.DataType>(column.DataType, ignoreCase: true, out var parsed)
                ? parsed
                : SharpCoreDB.DataType.String;

            descriptors.Add(new ColumnDescriptor(
                column.Name,
                type,
                column.DataType,
                column.IsNullable,
                column.IsPrimaryKey,
                column.IsUnique,
                column.IsAutoIncrement,
                column.DefaultValue,
                column.DefaultExpression)
            {
                IsGenerated = column.IsGenerated,
                GenerationExpression = column.GenerationExpression,
                GeneratedStorage = column.GeneratedStorage,
                IsIdentity = column.IsIdentity,
                IdentityGeneration = column.IdentityGeneration,
                IdentityStart = column.IdentityStart,
                IdentityIncrement = column.IdentityIncrement,
            });
        }

        return descriptors;
    }

    private static IReadOnlyList<IndexDescriptor> ReadIndexes(string tableName, ITable table)
    {
        var indexes = new List<IndexDescriptor>();

        // The same reader information_schema.indexes uses, so the two views cannot drift: the declared definitions,
        // which survive a reopen in both storage layouts.
        foreach (var (indexName, columnName, indexType, isUnique) in IndexCatalog.Describe(table))
        {
            indexes.Add(new IndexDescriptor(indexName, tableName, columnName, indexType, isUnique));
        }

        return indexes;
    }

    /// <summary>Maps a CLR default value to a protocol <see cref="Proto.ParameterValue"/> (issue #559).</summary>
    /// <param name="value">The CLR value stored on the column.</param>
    /// <returns>The protocol value.</returns>
    public static Proto.ParameterValue ToParameterValue(object? value)
    {
        var parameterValue = new Proto.ParameterValue();
        switch (value)
        {
            case null:
                break;
            case int intValue:
                parameterValue.IntValue = intValue;
                break;
            case long longValue:
                parameterValue.LongValue = longValue;
                break;
            case double doubleValue:
                parameterValue.DoubleValue = doubleValue;
                break;
            case float floatValue:
                parameterValue.DoubleValue = floatValue;
                break;
            case decimal decimalValue:
                parameterValue.DoubleValue = (double)decimalValue;
                break;
            case bool boolValue:
                parameterValue.BoolValue = boolValue;
                break;
            case string stringValue:
                parameterValue.StringValue = stringValue;
                break;
            case DateTime dateTimeValue:
                parameterValue.TimestampValue = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTime(
                    DateTime.SpecifyKind(dateTimeValue, DateTimeKind.Utc));
                break;
            case Guid guidValue:
                parameterValue.GuidValue = guidValue.ToString();
                break;
            default:
                parameterValue.StringValue = value.ToString() ?? string.Empty;
                break;
        }

        return parameterValue;
    }

    /// <summary>Maps an engine column type to the protocol enum.</summary>
    /// <param name="type">The engine type.</param>
    /// <returns>The protocol type.</returns>
    public static Proto.DataType ToProtocolType(SharpCoreDB.DataType type) => type switch
    {
        SharpCoreDB.DataType.Integer => Proto.DataType.Integer,
        SharpCoreDB.DataType.Long => Proto.DataType.Long,
        SharpCoreDB.DataType.Real => Proto.DataType.Real,
        SharpCoreDB.DataType.Decimal => Proto.DataType.Decimal,
        SharpCoreDB.DataType.Blob => Proto.DataType.Blob,
        SharpCoreDB.DataType.Boolean => Proto.DataType.Boolean,
        SharpCoreDB.DataType.DateTime => Proto.DataType.Datetime,
        SharpCoreDB.DataType.Guid => Proto.DataType.Guid,
        SharpCoreDB.DataType.Ulid => Proto.DataType.Ulid,
        SharpCoreDB.DataType.RowRef => Proto.DataType.Rowref,
        SharpCoreDB.DataType.Vector => Proto.DataType.Vector,
        _ => Proto.DataType.String,
    };

    /// <summary>Maps an engine constraint kind to the protocol enum.</summary>
    /// <param name="kind">The constraint kind.</param>
    /// <returns>The protocol constraint type.</returns>
    public static Proto.ConstraintType ToProtocolConstraintType(ConstraintKind kind) => kind switch
    {
        ConstraintKind.PrimaryKey => Proto.ConstraintType.PrimaryKey,
        ConstraintKind.Unique => Proto.ConstraintType.Unique,
        ConstraintKind.ForeignKey => Proto.ConstraintType.ForeignKey,
        ConstraintKind.Check => Proto.ConstraintType.Check,
        _ => Proto.ConstraintType.NotNull,
    };

    /// <summary>
    /// Maps an engine index type to the protocol enum. <c>FLAT</c> and <c>DISKANN</c> have their own protocol values
    /// since the schema RPC was implemented (issue #546); an unknown engine type reports <c>HASH</c>, which is what
    /// this engine creates by default.
    /// </summary>
    /// <param name="indexType">The engine index type name.</param>
    /// <returns>The protocol index type.</returns>
    public static Proto.IndexType ToProtocolIndexType(string indexType) => indexType.ToUpperInvariant() switch
    {
        "BTREE" => Proto.IndexType.Btree,
        "FULLTEXT" or "FTS" or "LEXICAL" => Proto.IndexType.Fulltext,
        "HNSW" or "VECTOR" or "VECTOR_HNSW" => Proto.IndexType.VectorHnsw,
        "FLAT" => Proto.IndexType.Flat,
        "DISKANN" => Proto.IndexType.Diskann,
        _ => Proto.IndexType.Hash,
    };
}
