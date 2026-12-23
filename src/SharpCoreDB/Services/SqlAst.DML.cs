// <copyright file="SqlAst.DML.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

/// <summary>
/// SqlAst - DML (Data Manipulation Language) nodes.
/// Contains INSERT, UPDATE, DELETE, and CREATE TABLE statement nodes.
/// Part of the SqlAst partial class infrastructure.
/// Modern C# 15 with collection expressions and target-typed new.
/// See also: SqlAst.Core.cs, SqlAst.Nodes.cs
/// </summary>
public static partial class SqlAst
{
    // Marker for DML partial
}

/// <summary>
/// INSERT conflict resolution policies.
/// </summary>
public enum InsertConflictPolicy
{
    /// <summary>
    /// No conflict resolution policy.
    /// </summary>
    None = 0,

    /// <summary>
    /// Ignore the conflict.
    /// </summary>
    Ignore,

    /// <summary>
    /// Replace the existing row.
    /// </summary>
    Replace,

    /// <summary>
    /// Fail with an error.
    /// </summary>
    Fail,

    /// <summary>
    /// Abort the statement.
    /// </summary>
    Abort,
}

/// <summary>
/// INSERT ON CONFLICT actions.
/// </summary>
public enum InsertOnConflictAction
{
    /// <summary>
    /// No ON CONFLICT clause.
    /// </summary>
    None = 0,

    /// <summary>
    /// DO NOTHING — skip the conflicting row.
    /// </summary>
    DoNothing,

    /// <summary>
    /// DO UPDATE SET — update the conflicting row with the supplied assignments.
    /// </summary>
    DoUpdate,
}

/// <summary>
/// Represents an INSERT statement.
/// ✅ C# 15: Collection expressions.
/// </summary>
public class InsertNode : SqlNode
{
    /// <summary>
    /// Gets or sets the SQLite-style conflict policy for INSERT OR ... variants.
    /// </summary>
    public InsertConflictPolicy ConflictPolicy { get; set; }

    /// <summary>
    /// Gets or sets the ON CONFLICT action.
    /// </summary>
    public InsertOnConflictAction OnConflictAction { get; set; }

    /// <summary>
    /// Gets or sets the optional ON CONFLICT target columns.
    /// </summary>
    public List<string> ConflictTargetColumns { get; set; } = [];

    /// <summary>
    /// Gets or sets the SET assignments for DO UPDATE.
    /// Key = column name, Value = raw expression string (e.g. "excluded.name" or "'literal'").
    /// </summary>
    public Dictionary<string, string> DoUpdateAssignments { get; set; } = [];

    /// <summary>
    /// Gets or sets the optional WHERE filter for DO UPDATE (as a raw SQL expression string).
    /// When set, the update is skipped if the expression evaluates to false for the conflicting row.
    /// </summary>
    public string? DoUpdateWhere { get; set; }

    /// <summary>
    /// Gets or sets the table name.
    /// </summary>
    public string TableName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the list of columns.
    /// ✅ C# 15: Collection expression.
    /// </summary>
    public List<string> Columns { get; set; } = [];

    /// <summary>
    /// Gets or sets the list of values.
    /// ✅ C# 15: Collection expression.
    /// </summary>
    public List<ExpressionNode> Values { get; set; } = [];

    /// <summary>
    /// Gets or sets a SELECT statement for INSERT INTO ... SELECT.
    /// </summary>
    public SelectNode? SelectStatement { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the statement is <c>INSERT INTO t DEFAULT VALUES</c>: one row built
    /// from the column defaults and the generated primary key.
    /// </summary>
    public bool DefaultValues { get; set; }

    /// <summary>
    /// Gets or sets the RETURNING column list.
    /// When set, the DML statement returns affected rows projected through these columns.
    /// </summary>
    public List<string> ReturningColumns { get; set; } = [];

    /// <inheritdoc/>
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor) => visitor.VisitInsert(this);
}

/// <summary>
/// Represents an UPDATE statement.
/// ✅ C# 15: Collection expression for Dictionary.
/// </summary>
public class UpdateNode : SqlNode
{
    /// <summary>
    /// Gets or sets the table name.
    /// </summary>
    public string TableName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the SET assignments.
    /// ✅ C# 15: Collection expression for Dictionary.
    /// </summary>
    public Dictionary<string, ExpressionNode> Assignments { get; set; } = [];

    /// <summary>
    /// Gets or sets the WHERE clause.
    /// </summary>
    public WhereNode? Where { get; set; }

    /// <summary>
    /// Gets or sets the RETURNING column list.
    /// </summary>
    public List<string> ReturningColumns { get; set; } = [];

    /// <inheritdoc/>
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor) => visitor.VisitUpdate(this);
}

/// <summary>
/// Represents a DELETE statement.
/// </summary>
public class DeleteNode : SqlNode
{
    /// <summary>
    /// Gets or sets the table name.
    /// </summary>
    public string TableName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the WHERE clause.
    /// </summary>
    public WhereNode? Where { get; set; }

    /// <summary>
    /// Gets or sets the RETURNING column list.
    /// </summary>
    public List<string> ReturningColumns { get; set; } = [];

    /// <inheritdoc/>
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor) => visitor.VisitDelete(this);
}

/// <summary>
/// Represents a CREATE TABLE statement.
/// ✅ C# 15: Collection expression.
/// </summary>
public class CreateTableNode : SqlNode
{
    /// <summary>
    /// Gets or sets the table name.
    /// </summary>
    public string TableName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the column definitions.
    /// ✅ C# 15: Collection expression.
    /// </summary>
    public List<ColumnDefinition> Columns { get; set; } = [];

    /// <summary>
    /// Gets or sets the foreign key constraints.
    /// ✅ C# 15: Collection expression.
    /// </summary>
    public List<ForeignKeyDefinition> ForeignKeys { get; set; } = [];

    /// <summary>
    /// Gets or sets the CHECK constraints.
    /// ✅ C# 15: Collection expression.
    /// </summary>
    public List<string> CheckConstraints { get; set; } = [];

    /// <summary>
    /// Gets or sets whether to use IF NOT EXISTS.
    /// </summary>
    public bool IfNotExists { get; set; }

    /// <inheritdoc/>
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor) => visitor.VisitCreateTable(this);
}

/// <summary>
/// Represents a column definition in CREATE TABLE.
/// </summary>
public class ColumnDefinition
{
    /// <summary>
    /// Gets or sets the column name.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the data type.
    /// </summary>
    public string DataType { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets whether this is a primary key.
    /// </summary>
    public bool IsPrimaryKey { get; set; }

    /// <summary>
    /// Gets or sets whether this is auto-increment.
    /// </summary>
    public bool IsAutoIncrement { get; set; }

    /// <summary>
    /// Gets or sets whether this is NOT NULL.
    /// </summary>
    public bool IsNotNull { get; set; }

    /// <summary>
    /// Gets or sets whether this is UNIQUE.
    /// </summary>
    public bool IsUnique { get; set; }

    /// <summary>
    /// Gets or sets the default value.
    /// </summary>
    public object? DefaultValue { get; set; }

    /// <summary>
    /// Gets or sets the default expression (for functions like CURRENT_TIMESTAMP).
    /// </summary>
    public string? DefaultExpression { get; set; }

    /// <summary>
    /// Gets or sets the CHECK constraint expression for this column.
    /// </summary>
    public string? CheckExpression { get; set; }

    /// <summary>
    /// Gets or sets the computed-column expression of <c>GENERATED ALWAYS AS (expr) [STORED|VIRTUAL]</c>, when the
    /// column is a generated column (issue #789, item D2).
    /// </summary>
    public string? GeneratedExpression { get; set; }

    /// <summary>
    /// Gets or sets the column's generation kind (issue #874): <c>IDENTITY ALWAYS</c> / <c>IDENTITY BY DEFAULT</c> for an
    /// identity column, <c>STORED</c> / <c>VIRTUAL</c> for a computed column that declares its storage, or null.
    /// </summary>
    public string? GenerationKind { get; set; }

    /// <summary>Gets or sets the identity/auto-increment seed (<c>START WITH</c>; 1 when not declared).</summary>
    public long AutoIncrementSeed { get; set; } = 1;

    /// <summary>Gets or sets the identity/auto-increment step (<c>INCREMENT BY</c>; 1 when not declared).</summary>
    public long AutoIncrementStep { get; set; } = 1;

    /// <summary>
    /// Gets or sets the vector dimensions for VECTOR(N) columns.
    /// Null for non-vector columns.
    /// </summary>
    public int? Dimensions { get; set; }

    /// <summary>
    /// Gets or sets the collation type for this column.
    /// Defaults to <see cref="CollationType.Binary"/> (case-sensitive).
    /// Set via COLLATE clause in DDL: <c>Name TEXT COLLATE NOCASE</c>.
    /// </summary>
    public CollationType Collation { get; set; } = CollationType.Binary;

    /// <summary>
    /// Gets or sets the locale name for <see cref="CollationType.Locale"/> collations.
    /// ✅ Phase 9: Set via COLLATE LOCALE("locale_name") in DDL.
    /// Only meaningful when Collation is <see cref="CollationType.Locale"/>.
    /// </summary>
    public string? LocaleName { get; set; }
}

/// <summary>
/// Represents a foreign key constraint definition.
/// </summary>
public class ForeignKeyDefinition
{
    /// <summary>
    /// Gets or sets the column name in this table.
    /// </summary>
    public string ColumnName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the referenced table name.
    /// </summary>
    public string ReferencedTable { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the referenced column name.
    /// </summary>
    public string ReferencedColumn { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the ON DELETE action.
    /// </summary>
    public FkAction OnDelete { get; set; }

    /// <summary>
    /// Gets or sets the ON UPDATE action.
    /// </summary>
    public FkAction OnUpdate { get; set; }
}

/// <summary>
/// Represents an ALTER TABLE statement.
/// </summary>
public class AlterTableNode : SqlNode
{
    /// <summary>
    /// Gets or sets the table name.
    /// </summary>
    public string TableName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the ALTER TABLE operation.
    /// </summary>
    public AlterTableOperation Operation { get; set; }

    /// <summary>
    /// Gets or sets the column definition for ADD COLUMN.
    /// </summary>
    public ColumnDefinition? Column { get; set; }

    /// <inheritdoc/>
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor) => visitor.VisitAlterTable(this);
}

/// <summary>
/// ALTER TABLE operation types.
/// </summary>
public enum AlterTableOperation
{
    /// <summary>Add a column.</summary>
    AddColumn,

    /// <summary>Drop a column.</summary>
    DropColumn,

    /// <summary>Modify a column.</summary>
    ModifyColumn,

    /// <summary>Rename a column.</summary>
    RenameColumn,

    /// <summary>Add a constraint.</summary>
    AddConstraint,

    /// <summary>Drop a constraint.</summary>
    DropConstraint
}
