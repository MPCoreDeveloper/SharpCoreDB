// <copyright file="SqlAst.Nodes.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

/// <summary>
/// SqlAst - Query node types.
/// Contains SELECT, FROM, JOIN, WHERE, ORDER BY, GROUP BY, HAVING and expression nodes.
/// Part of the SqlAst partial class infrastructure.
/// Modern C# 15 with collection expressions and target-typed new.
/// See also: SqlAst.Core.cs, SqlAst.DML.cs
/// </summary>
public static partial class SqlAst
{
    // Marker for Nodes partial
}

/// <summary>
/// Represents a SELECT statement.
/// ✅ C# 15: Collection expressions for list initialization.
/// </summary>
public class SelectNode : SqlNode
{
    /// <summary>
    /// Gets or sets the list of selected columns.
    /// ✅ C# 15: Collection expression.
    /// </summary>
    public List<ColumnNode> Columns { get; set; } = [];

    /// <summary>
    /// Gets or sets whether SELECT uses OPTIONALLY mode.
    /// When true, result mappers should prefer Option&lt;T&gt; wrappers for projected values.
    /// </summary>
    public bool IsOptionalProjection { get; set; }

    /// <summary>
    /// Gets or sets the FROM clause.
    /// </summary>
    public FromNode? From { get; set; }

    /// <summary>
    /// Gets or sets the WHERE clause.
    /// </summary>
    public WhereNode? Where { get; set; }

    /// <summary>
    /// Gets or sets the ORDER BY clause.
    /// </summary>
    public OrderByNode? OrderBy { get; set; }

    /// <summary>
    /// Gets or sets the LIMIT value.
    /// </summary>
    public int? Limit { get; set; }

    /// <summary>
    /// Gets or sets the OFFSET value.
    /// </summary>
    public int? Offset { get; set; }

    /// <summary>
    /// Gets or sets whether <c>FETCH … WITH TIES</c> keeps rows tied with the last fetch row on the ORDER BY keys.
    /// </summary>
    public bool WithTies { get; set; }

    /// <summary>
    /// Gets or sets the <c>FETCH FIRST n PERCENT ROWS ONLY</c> percentage, or <see langword="null"/> when the row
    /// count is absolute. The count is read from the result set: SQL Server's <c>TOP n PERCENT</c> takes
    /// <c>ceiling(n × rows / 100)</c> rows, so 2 percent of ten rows is one row and 15 percent is two.
    /// </summary>
    public double? LimitPercent { get; set; }

    /// <summary>
    /// Gets or sets whether this is a DISTINCT query.
    /// </summary>
    public bool IsDistinct { get; set; }

    /// <summary>
    /// Gets or sets the GROUP BY clause.
    /// </summary>
    public GroupByNode? GroupBy { get; set; }

    /// <summary>
    /// Gets or sets the HAVING clause.
    /// </summary>
    public HavingNode? Having { get; set; }

    /// <summary>
    /// Gets or sets the windows the <c>WINDOW name AS (…)</c> clause defines, which a window function names with
    /// <c>OVER name</c> or extends with <c>OVER (name …)</c>.
    /// </summary>
    public Dictionary<string, WindowSpecification> Windows { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets the optional GRAPH_RAG clause.
    /// </summary>
    public GraphRagClauseNode? GraphRag { get; set; }

    /// <inheritdoc/>
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor) => visitor.VisitSelect(this);
}

/// <summary>
/// Represents a column in the SELECT list.
/// </summary>
public class ColumnNode : SqlNode
{
    /// <summary>
    /// Gets or sets the column name.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the original SQL text of an expression or aggregate item, used as its implicit result-column
    /// name when no alias is given, matching SQLite's expression-text naming (#1177).
    /// </summary>
    public string? SourceText { get; set; }

    /// <summary>
    /// Gets or sets the table alias.
    /// </summary>
    public string? TableAlias { get; set; }

    /// <summary>
    /// Gets or sets the column alias.
    /// </summary>
    public string? Alias { get; set; }

    /// <summary>
    /// Gets or sets whether this is a wildcard (*).
    /// </summary>
    public bool IsWildcard { get; set; }

    /// <summary>
    /// Gets or sets whether an unqualified column item was written in double quotes. SQLite reads such a name that is
    /// not a column as a string literal (<c>SELECT "xs" FROM t</c> answers 'xs').
    /// </summary>
    public bool IsDoubleQuoted { get; set; }

    /// <summary>
    /// Gets or sets the aggregate function if any.
    /// </summary>
    public string? AggregateFunction { get; set; }

    /// <summary>
    /// Gets or sets the aggregate argument value (e.g., percentile).
    /// </summary>
    public double? AggregateArgument { get; set; }

    /// <summary>
    /// Gets or sets the separator for a string aggregate (<c>GROUP_CONCAT(col, 'sep')</c> / <c>STRING_AGG(col, 'sep')</c>),
    /// or <see langword="null"/> when the statement gives none (SQLite's default is a comma, issue #685 row 5).
    /// </summary>
    public string? AggregateSeparator { get; set; }

    /// <summary>
    /// Gets or sets the second column reference of a two-column aggregate (<c>json_group_object(name, value)</c>),
    /// or <see langword="null"/> when the statement gives none.
    /// </summary>
    public string? AggregateSecondColumn { get; set; }

    /// <summary>
    /// Gets or sets the table alias qualifying <see cref="AggregateSecondColumn"/>, or <see langword="null"/>.
    /// </summary>
    public string? AggregateSecondTableAlias { get; set; }

    /// <summary>
    /// Gets or sets whether the aggregate reads each distinct value once (<c>COUNT(DISTINCT col)</c>).
    /// </summary>
    public bool AggregateDistinct { get; set; }

    /// <summary>
    /// Gets or sets the aggregate's <c>FILTER (WHERE …)</c> predicate, or <see langword="null"/> when it has none.
    /// </summary>
    public ExpressionNode? AggregateFilter { get; set; }

    /// <summary>
    /// Gets or sets the <c>WITHIN GROUP (ORDER BY …)</c> key list of a string aggregate (LISTAGG), or null.
    /// </summary>
    public List<OrderByItem>? AggregateOrderBy { get; set; }

    /// <summary>
    /// Gets or sets the window function if any (ROW_NUMBER, RANK, etc.).
    /// </summary>
    public string? WindowFunction { get; set; }

    /// <summary>
    /// Gets or sets the PARTITION BY columns for window functions.
    /// </summary>
    public List<string>? WindowPartitionBy { get; set; }

    /// <summary>
    /// Gets or sets the ORDER BY specifications for window functions.
    /// </summary>
    public List<OrderByItem>? WindowOrderBy { get; set; }

    /// <summary>
    /// Gets or sets the FILTER expression for window functions.
    /// </summary>
    public ExpressionNode? WindowFilter { get; set; }

    /// <summary>
    /// Gets or sets the window FRAME clause (e.g., "ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW").
    /// </summary>
    public string? WindowFrame { get; set; }

    /// <summary>
    /// Gets or sets a parsed expression for scalar functions (e.g., COALESCE, IIF, NULLIF).
    /// When set, this expression represents the full column value computation.
    /// </summary>
    public ExpressionNode? Expression { get; set; }

    /// <inheritdoc/>
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor) => visitor.VisitColumn(this);
}

/// <summary>
/// Represents a parameter reference (e.g. @p0, :p1, ?).
/// </summary>
public class ParameterNode : ExpressionNode
{
    /// <summary>
    /// Gets or sets the parameter name (without @ or : prefix).
    /// </summary>
    public string ParameterName { get; set; } = string.Empty;

    /// <inheritdoc/>
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor) => visitor.VisitParameter(this);
}

/// <summary>
/// Represents a FROM clause with optional JOINs.
/// ✅ C# 15: Collection expression.
/// </summary>
public class FromNode : SqlNode
{
    /// <summary>
    /// Gets or sets the table name.
    /// </summary>
    public string TableName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the table alias.
    /// </summary>
    public string? Alias { get; set; }

    /// <summary>
    /// Gets or sets the list of JOINs.
    /// ✅ C# 15: Collection expression.
    /// </summary>
    public List<JoinNode> Joins { get; set; } = [];

    /// <summary>
    /// Gets or sets a subquery if this is a derived table.
    /// </summary>
    public SelectNode? Subquery { get; set; }

    /// <summary>
    /// Gets or sets a set operation read as the source rows, for a subquery that is one (<c>(SELECT a FROM t UNION
    /// SELECT b FROM u)</c>): the parser wraps it as <c>SELECT * FROM</c> this.
    /// </summary>
    public SetOperationNode? CompoundSubquery { get; set; }

    /// <summary>
    /// Gets or sets a WITH clause read as the source rows, for a subquery that has one
    /// (<c>(WITH c AS (…) SELECT …)</c>): the parser wraps it as <c>SELECT * FROM</c> this, so every place that holds
    /// a derived table holds it too.
    /// </summary>
    public WithNode? WithSubquery { get; set; }

    /// <summary>
    /// Gets or sets a <c>(VALUES …)</c> derived table source.
    /// </summary>
    public ValuesNode? ValuesSubquery { get; set; }

    /// <summary>
    /// Gets the derived table's column aliases from <c>AS t(x, y)</c>, or an empty list when none were written.
    /// </summary>
    public List<string> ColumnAliases { get; } = [];

    /// <summary>
    /// Gets or sets the table-valued JSON function this source reads — <c>json_each</c> or <c>json_tree</c> (issue #956)
    /// — or <see langword="null"/> when the source is a table, a CTE or a derived table. <see cref="TableName"/> holds
    /// the function's name too, so a reference qualified by it (<c>json_each.value</c>) resolves as SQLite's does.
    /// </summary>
    public string? JsonTableFunction { get; set; }

    /// <summary>
    /// Gets the arguments of <see cref="JsonTableFunction"/>: the document, and the optional path. They are expressions
    /// evaluated for each row of the sources to the left (a literal, a parameter, or a column of another source), as
    /// SQLite evaluates a table-valued function's arguments.
    /// </summary>
    public List<ExpressionNode> JsonTableArguments { get; } = [];

    /// <summary>
    /// Gets the columns of a T-SQL <c>OPENJSON( … ) WITH ( … )</c> clause (issue #1029), in the order they were
    /// declared. Empty for the default <c>key</c>, <c>value</c>, <c>type</c> schema and for the SQLite table-valued
    /// JSON functions, which declare their columns themselves.
    /// </summary>
    public List<OpenJsonColumnNode> OpenJsonColumns { get; } = [];

    /// <summary>
    /// Gets the columns of an ANSI <c>JSON_TABLE( doc, path COLUMNS ( … ) )</c> clause (issue #958), in the order they
    /// were declared. Empty for every other source.
    /// </summary>
    public List<JsonTableColumnNode> JsonTableColumns { get; } = [];

    /// <summary>
    /// Gets or sets the <c>ON ERROR</c> word of a <c>JSON_TABLE</c> source (issue #958): <c>EMPTY</c> (the standard's
    /// default — a malformed document answers no rows) or <c>ERROR</c> (the statement fails).
    /// </summary>
    public string? JsonTableOnError { get; set; }

    /// <summary>
    /// Gets the columns this source declares when it is a table-valued JSON source — the <c>WITH</c> list of
    /// <c>OPENJSON</c> when it has one, the <c>COLUMNS</c> list of <c>JSON_TABLE</c> (issue #958), SQLite's eight
    /// columns for <c>json_each</c>/<c>json_tree</c>, and SQL Server's <c>key</c>, <c>value</c>, <c>type</c> for a bare
    /// <c>OPENJSON</c> (issue #1029) — or an empty list for any other source, whose columns are its table's.
    /// </summary>
    public IReadOnlyList<string> JsonTableColumnNames =>
        JsonTableFunction is null ? []
        : JsonTableColumns.Count > 0 ? [.. JsonTableColumns.SelectMany(static column => column.AllNames())]
        : OpenJsonColumns.Count > 0 ? [.. OpenJsonColumns.Select(static column => column.Name)]
        : JsonTableFunctions.IsTableFunction(JsonTableFunction) ? JsonTableFunctions.Columns
        : JsonAnsiTableFunctions.IsTableFunction(JsonTableFunction) ? []
        : TsqlOpenJson.DefaultColumns;

    /// <inheritdoc/>
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor) => visitor.VisitFrom(this);
}

/// <summary>
/// One column of a T-SQL <c>OPENJSON( … ) WITH ( col type [ '$.path' ] [ AS JSON ], … )</c> clause (issue #1029): the
/// name it projects, the SQL Server type it converts the JSON value to, the path it reads (relative to the row's own
/// value) and whether the fragment is answered as JSON text.
/// </summary>
public sealed class OpenJsonColumnNode
{
    /// <summary>Gets or sets the column name.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the declared SQL Server type as written, including its arguments (<c>nvarchar(50)</c>,
    /// <c>decimal(10, 2)</c>).
    /// </summary>
    public string TypeName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the path the column reads, or <see langword="null"/> when the clause gave none and the column name
    /// is the path (<c>$."name"</c>).
    /// </summary>
    public string? Path { get; set; }

    /// <summary>Gets or sets whether the column was declared <c>AS JSON</c> (the fragment as JSON text).</summary>
    public bool AsJson { get; set; }
}

/// <summary>
/// One column of an ANSI SQL:2023 <c>JSON_TABLE( doc, path COLUMNS ( … ) )</c> clause (issue #958): a value column
/// with a data type and a <c>PATH</c>, a <c>FOR ORDINALITY</c> counter, an <c>EXISTS</c> predicate column, or a
/// <c>NESTED PATH</c> whose own <c>COLUMNS</c> add their values to the same row.
/// </summary>
public sealed class JsonTableColumnNode
{
    /// <summary>The kind of column a <c>JSON_TABLE</c> clause declares.</summary>
    public enum JsonTableColumnKind
    {
        /// <summary>A value column: <c>name type PATH '…'</c>.</summary>
        Path,

        /// <summary>A <c>FOR ORDINALITY</c> column: the 1-based position of the row inside the array.</summary>
        Ordinality,

        /// <summary>An <c>EXISTS PATH '…'</c> column: 1 when the nested path selects an item, 0 when not.</summary>
        Exists,

        /// <summary>A <c>NESTED PATH '…' COLUMNS ( … )</c> clause: one output row per item it selects.</summary>
        Nested,
    }

    /// <summary>Gets or sets the column name; empty for a <see cref="JsonTableColumnKind.Nested"/> clause.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the kind of column.</summary>
    public JsonTableColumnKind Kind { get; set; }

    /// <summary>Gets or sets the declared data type as written (<c>INT</c>, <c>VARCHAR(20)</c>), empty for the non-value kinds.</summary>
    public string TypeName { get; set; } = string.Empty;

    /// <summary>Gets or sets the <c>PATH</c> the column reads, relative to the row's own item.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>Gets the columns of a <see cref="JsonTableColumnKind.Nested"/> clause, in declaration order.</summary>
    public List<JsonTableColumnNode> Columns { get; } = [];

    /// <summary>Gets every column name this node contributes to the row, the nested ones included.</summary>
    /// <returns>The column names.</returns>
    public IEnumerable<string> AllNames() => Kind == JsonTableColumnKind.Nested
        ? Columns.SelectMany(static column => column.AllNames())
        : [Name];
}

/// <summary>
/// Represents a JOIN clause.
/// ✅ C# 15: Target-typed new for default instance.
/// </summary>
public class JoinNode : SqlNode
{
    /// <summary>
    /// JOIN type enumeration.
    /// </summary>
    public enum JoinType
    {
        /// <summary>INNER JOIN.</summary>
        Inner,

        /// <summary>LEFT OUTER JOIN.</summary>
        Left,

        /// <summary>RIGHT OUTER JOIN.</summary>
        Right,

        /// <summary>FULL OUTER JOIN.</summary>
        Full,

        /// <summary>CROSS JOIN.</summary>
        Cross
    }

    /// <summary>
    /// Gets or sets the join type.
    /// </summary>
    public JoinType Type { get; set; }

    /// <summary>
    /// Gets or sets the table to join.
    /// ✅ C# 15: Target-typed new.
    /// </summary>
    public FromNode Table { get; set; } = new();

    /// <summary>
    /// Gets or sets the ON condition.
    /// </summary>
    public ExpressionNode? OnCondition { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the join is NATURAL: every column the two sides share is matched for
    /// equality, with no ON or USING clause.
    /// </summary>
    public bool IsNatural { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the right source is <c>LATERAL</c>: its subquery is evaluated for each
    /// left row and may reference the left row's columns.
    /// </summary>
    public bool IsLateral { get; set; }

    /// <summary>
    /// Gets or sets the columns a USING clause names: each must exist on both sides and is matched for equality.
    /// </summary>
    public List<string> UsingColumns { get; set; } = [];

    /// <inheritdoc/>
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor) => visitor.VisitJoin(this);
}

/// <summary>
/// Represents a WHERE clause.
/// ✅ C# 15: Target-typed new.
/// </summary>
public class WhereNode : SqlNode
{
    /// <summary>
    /// Gets or sets the condition expression.
    /// ✅ C# 15: Target-typed new.
    /// </summary>
    public ExpressionNode Condition { get; set; } = new BinaryExpressionNode();

    /// <inheritdoc/>
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor) => visitor.VisitWhere(this);
}

/// <summary>
/// Represents a binary expression (e.g., a = b, a AND b).
/// </summary>
public class BinaryExpressionNode : ExpressionNode
{
    /// <summary>
    /// Gets or sets the left operand.
    /// </summary>
    public ExpressionNode? Left { get; set; }

    /// <summary>
    /// Gets or sets the operator.
    /// </summary>
    public string Operator { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the right operand.
    /// </summary>
    public ExpressionNode? Right { get; set; }

    /// <inheritdoc/>
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor) => visitor.VisitBinaryExpression(this);
}

/// <summary>
/// Represents a literal value.
/// </summary>
public class LiteralNode : ExpressionNode
{
    /// <summary>
    /// Gets or sets the literal value.
    /// </summary>
    public object? Value { get; set; }

    /// <inheritdoc/>
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor) => visitor.VisitLiteral(this);
}

/// <summary>
/// Represents a column reference in an expression.
/// </summary>
public class ColumnReferenceNode : ExpressionNode
{
    /// <summary>
    /// Gets or sets the table alias.
    /// </summary>
    public string? TableAlias { get; set; }

    /// <summary>
    /// Gets or sets the column name.
    /// </summary>
    public string ColumnName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets whether the name was written in double quotes. SQLite reads a double-quoted name that is not a
    /// column as a string literal, so such a name is never reported as "no such column".
    /// </summary>
    public bool IsDoubleQuoted { get; set; }

    /// <inheritdoc/>
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor) => visitor.VisitColumnReference(this);
}

/// <summary>
/// Represents an IN expression.
/// ✅ C# 15: Collection expression.
/// </summary>
public class InExpressionNode : ExpressionNode
{
    /// <summary>
    /// Gets or sets the expression to test.
    /// </summary>
    public ExpressionNode? Expression { get; set; }

    /// <summary>
    /// Gets or sets the list of values.
    /// ✅ C# 15: Collection expression.
    /// </summary>
    public List<ExpressionNode> Values { get; set; } = [];

    /// <summary>
    /// Gets or sets whether this is a NOT IN expression.
    /// </summary>
    public bool IsNot { get; set; }

    /// <summary>
    /// Gets or sets a subquery for IN (SELECT ...).
    /// </summary>
    public SelectNode? Subquery { get; set; }

    /// <inheritdoc/>
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor) => visitor.VisitInExpression(this);
}

/// <summary>
/// Represents an ORDER BY clause.
/// ✅ C# 15: Collection expression.
/// </summary>
public class OrderByNode : SqlNode
{
    /// <summary>
    /// Gets or sets the list of order by items.
    /// ✅ C# 15: Collection expression.
    /// </summary>
    public List<OrderByItem> Items { get; set; } = [];

    /// <inheritdoc/>
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor) => visitor.VisitOrderBy(this);
}

/// <summary>
/// Represents an item in the ORDER BY clause.
/// ✅ C# 15: Target-typed new.
/// </summary>
public class OrderByItem
{
    /// <summary>
    /// Gets or sets the column reference.
    /// ✅ C# 15: Target-typed new.
    /// </summary>
    public ColumnReferenceNode Column { get; set; } = new();

    /// <summary>
    /// Gets or sets whether this is ascending (default true).
    /// </summary>
    public bool IsAscending { get; set; } = true;

    /// <summary>
    /// Gets or sets whether NULLs sort first (<see langword="true"/>) or last (<see langword="false"/>); null when
    /// the key has no explicit <c>NULLS FIRST|LAST</c> clause.
    /// </summary>
    public bool? NullsFirst { get; set; }

    /// <summary>
    /// Gets or sets the 1-based ordinal column position (e.g., ORDER BY 2).
    /// Null when ordering by column name.
    /// </summary>
    public int? OrdinalPosition { get; set; }

    /// <summary>
    /// Gets or sets the key's expression text when the key is an expression rather than a column
    /// (<c>ORDER BY LENGTH(name)</c>, <c>ORDER BY price * qty</c>); null for a column or an ordinal.
    /// </summary>
    public string? Expression { get; set; }

    /// <summary>
    /// Gets or sets the key parsed as an expression of the statement when the scalar reader does not read its text
    /// (<c>ORDER BY CASE WHEN … END</c>); null otherwise. The executor evaluates it for each row.
    /// </summary>
    public ExpressionNode? Node { get; set; }
}

/// <summary>
/// Represents a GROUP BY clause.
/// ✅ C# 15: Collection expression.
/// </summary>
public class GroupByNode : SqlNode
{
    /// <summary>
    /// Gets or sets the list of grouping columns.
    /// ✅ C# 15: Collection expression.
    /// </summary>
    public List<ColumnReferenceNode> Columns { get; set; } = [];

    /// <summary>
    /// Gets or sets, for each entry of <see cref="Columns"/>, the term's expression when it is not a column
    /// (<c>GROUP BY CASE WHEN … END</c>, <c>GROUP BY id % 2</c>), else null. The column entry then holds the term's text.
    /// </summary>
    public List<ExpressionNode?> Expressions { get; set; } = [];

    /// <summary>
    /// Gets or sets, for <c>ROLLUP</c>, <c>CUBE</c> and <c>GROUPING SETS</c>, the grouping sets as lists of indices into
    /// <see cref="Columns"/>, else null. A set lists the terms grouped in that set; a term outside it is set to NULL
    /// in the set's output and makes <c>GROUPING(term)</c> return 1.
    /// </summary>
    public List<List<int>>? GroupingSets { get; set; }

    /// <inheritdoc/>
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor) => visitor.VisitGroupBy(this);
}

/// <summary>
/// Represents a HAVING clause.
/// ✅ C# 15: Target-typed new.
/// </summary>
public class HavingNode : SqlNode
{
    /// <summary>
    /// Gets or sets the condition expression.
    /// ✅ C# 15: Target-typed new.
    /// </summary>
    public ExpressionNode Condition { get; set; } = new BinaryExpressionNode();

    /// <inheritdoc/>
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor) => visitor.VisitHaving(this);
}

/// <summary>
/// Represents a <c>CASE</c> expression in either form: <c>CASE operand WHEN value THEN result … ELSE fallback END</c>
/// or the searched form without an operand, <c>CASE WHEN condition THEN result … END</c>.
/// <para>
/// Issue #685 row 4: the select list had no <c>CASE</c> at all, so the statement was answered with every column of the
/// table and the <c>CASE</c> ignored — a wrong answer with no error.
/// </para>
/// </summary>
public class CaseExpressionNode : ExpressionNode
{
    /// <summary>
    /// Gets or sets the operand compared against each <c>WHEN</c> value, or <see langword="null"/> for the searched form
    /// (each <c>WHEN</c> then holds a boolean condition instead of a value to compare).
    /// </summary>
    public ExpressionNode? Operand { get; set; }

    /// <summary>
    /// Gets or sets the <c>WHEN … THEN …</c> branches, in order.
    /// ✅ C# 15: Collection expression.
    /// </summary>
    public List<CaseWhenNode> Whens { get; set; } = [];

    /// <summary>
    /// Gets or sets the <c>ELSE</c> result, or <see langword="null"/> when the expression has none (which yields NULL).
    /// </summary>
    public ExpressionNode? Else { get; set; }

    /// <inheritdoc/>
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor) => visitor.VisitCase(this);
}

/// <summary>
/// One <c>WHEN … THEN …</c> branch of a <see cref="CaseExpressionNode"/>.
/// </summary>
public class CaseWhenNode
{
    /// <summary>
    /// Gets or sets the value to compare with the operand (simple form) or the condition to test (searched form).
    /// </summary>
    public ExpressionNode Condition { get; set; } = new LiteralNode();

    /// <summary>
    /// Gets or sets the value produced when the branch matches.
    /// </summary>
    public ExpressionNode Result { get; set; } = new LiteralNode();
}

/// <summary>
/// Represents a function call.
/// ✅ C# 15: Collection expression.
/// </summary>
public class FunctionCallNode : ExpressionNode
{
    /// <summary>
    /// Gets or sets the function name.
    /// </summary>
    public string FunctionName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the function arguments.
    /// ✅ C# 15: Collection expression.
    /// </summary>
    public List<ExpressionNode> Arguments { get; set; } = [];

    /// <summary>
    /// Gets or sets whether this is a DISTINCT aggregate.
    /// </summary>
    public bool IsDistinct { get; set; }

    /// <summary>
    /// Gets or sets the <c>ORDER BY</c> key list written inside the call's parentheses
    /// (<c>group_concat(v, ',' ORDER BY id DESC)</c>, SQLite 3.44, issue #949), or <see langword="null"/> when the call
    /// gives none. The rows of the group (or window frame) are sorted by these keys before the aggregate reads them.
    /// </summary>
    public List<OrderByItem>? OrderBy { get; set; }

    /// <inheritdoc/>
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor) => visitor.VisitFunctionCall(this);
}

/// <summary>
/// Represents a GRAPH_TRAVERSE expression for index-free graph traversal.
/// ✅ GraphRAG Phase 1: Core graph traversal support via ROWREF adjacency.
/// </summary>
public class GraphTraverseNode : ExpressionNode
{
    /// <summary>
    /// Gets or sets the table name or expression to traverse.
    /// </summary>
    public string TableName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the starting node ID expression.
    /// </summary>
    public ExpressionNode? StartNode { get; set; }

    /// <summary>
    /// Gets or sets the ROWREF relationship column name.
    /// </summary>
    public string RelationshipColumn { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the maximum traversal depth expression.
    /// </summary>
    public ExpressionNode? MaxDepth { get; set; }

    /// <summary>
    /// Gets or sets the optional traversal strategy (BFS/DFS).
    /// Default is BFS if not specified.
    /// </summary>
    public string Strategy { get; set; } = "BFS";

    /// <inheritdoc/>
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor) => visitor.VisitGraphTraverse(this);
}

/// <summary>
/// Represents a GRAPH_RAG clause attached to a SELECT statement.
/// </summary>
public class GraphRagClauseNode : SqlNode
{
    /// <summary>
    /// Gets or sets the natural-language question prompt.
    /// </summary>
    public string Question { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the optional score threshold.
    /// </summary>
    public double? MinScore { get; set; }

    /// <summary>
    /// Gets or sets whether enriched context should be included in result rows.
    /// </summary>
    public bool IncludeContext { get; set; }

    /// <summary>
    /// Gets or sets the optional TOP_K value for candidate retrieval.
    /// </summary>
    public int? TopK { get; set; }

    /// <summary>
    /// Gets or sets the optional limit override scoped to GRAPH_RAG output.
    /// </summary>
    public int? Limit { get; set; }

    /// <inheritdoc/>
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor)
        => throw new NotSupportedException("GRAPH_RAG clause does not participate in SQL visitor traversal directly.");
}

/// <summary>
/// Defines the type of set operation between two SELECT arms.
/// </summary>
public enum SetOperationType
{
    /// <summary>UNION — deduplicated.</summary>
    Union,

    /// <summary>UNION ALL — no deduplication.</summary>
    UnionAll,

    /// <summary>INTERSECT — rows present in both arms.</summary>
    Intersect,

    /// <summary>EXCEPT — rows in left arm but not in right arm.</summary>
    Except,

    /// <summary>INTERSECT ALL — multiset intersection (minimum multiplicity per row).</summary>
    /// <remarks>Declared after <see cref="Except"/> so the members shipped in 2.3.14 keep their numeric values.</remarks>
    IntersectAll,

    /// <summary>EXCEPT ALL — multiset difference (left multiplicity minus right multiplicity).</summary>
    ExceptAll,
}

/// <summary>
/// Represents a standalone <c>VALUES (…), (…)</c> query expression: its rows are evaluated expressions and its column
/// names are the first row's <c>column1</c>… defaults unless a derived table supplies an alias column list.
/// </summary>
public class ValuesNode : SqlNode
{
    /// <summary>Gets the rows of the VALUES expression; every row has the same width.</summary>
    public List<List<ExpressionNode>> Rows { get; } = [];

    /// <inheritdoc/>
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor)
        => throw new NotSupportedException("VALUES does not participate in SQL visitor traversal directly.");
}

/// <summary>
/// Represents a set operation (UNION / UNION ALL / INTERSECT / EXCEPT) combining two SELECT arms.
/// The outer ORDER BY and LIMIT/OFFSET apply to the combined result.
/// </summary>
public class SetOperationNode : SqlNode
{
    /// <summary>
    /// Gets or sets the left SELECT arm.
    /// </summary>
    public required SelectNode Left { get; set; }

    /// <summary>
    /// Gets or sets the right SELECT arm.
    /// </summary>
    public required SelectNode Right { get; set; }

    /// <summary>
    /// Gets or sets the set operation type.
    /// </summary>
    public SetOperationType Operation { get; set; }

    /// <summary>
    /// Gets the arms after <see cref="Right"/>, each with the operation that joins it to the result so far
    /// (<c>a UNION b EXCEPT c</c>): SQLite applies compound operators left to right, all at the same precedence.
    /// </summary>
    public List<(SetOperationType Operation, SelectNode Arm)> FollowingArms { get; } = [];

    /// <summary>
    /// Gets or sets the optional outer ORDER BY clause applied to the combined result.
    /// </summary>
    public OrderByNode? OrderBy { get; set; }

    /// <summary>
    /// Gets or sets the optional outer LIMIT.
    /// </summary>
    public int? Limit { get; set; }

    /// <summary>
    /// Gets or sets the optional outer OFFSET.
    /// </summary>
    public int? Offset { get; set; }

    /// <summary>
    /// Gets or sets whether <c>FETCH … WITH TIES</c> keeps rows tied with the last fetch row on the ORDER BY keys.
    /// </summary>
    public bool WithTies { get; set; }

    /// <summary>
    /// Gets or sets the <c>FETCH FIRST n PERCENT ROWS ONLY</c> percentage over the combined result, or
    /// <see langword="null"/> when the row count is absolute.
    /// </summary>
    public double? LimitPercent { get; set; }

    /// <inheritdoc/>
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor) => visitor.VisitSetOperation(this);
}

/// <summary>
/// Represents a WITH RECURSIVE CTE (Common Table Expression).
/// </summary>
public class WithRecursiveNode : SqlNode
{
    /// <summary>
    /// Gets or sets the CTE name.
    /// </summary>
    public string CteName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the optional CTE column list.
    /// </summary>
    public List<string> ColumnNames { get; set; } = [];

    /// <summary>
    /// Gets or sets whether this is a RECURSIVE CTE.
    /// </summary>
    public bool IsRecursive { get; set; }

    /// <summary>
    /// Gets or sets the anchor (base case) SELECT.
    /// </summary>
    public required SelectNode AnchorSelect { get; set; }

    /// <summary>
    /// Gets or sets the recursive SELECT arm (after UNION ALL).
    /// </summary>
    public SelectNode? RecursiveSelect { get; set; }

    /// <summary>
    /// Gets or sets the outer query that references the CTE.
    /// </summary>
    public required SqlNode OuterQuery { get; set; }

    /// <summary>
    /// Gets or sets the maximum iteration limit for cycle detection.
    /// </summary>
    public int MaxIterations { get; set; } = 1000;

    /// <inheritdoc/>
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor) => visitor.VisitSelect(
        (SelectNode)OuterQuery); // Delegate to outer query execution
}

/// <summary>
/// One common table expression of a <see cref="WithNode"/>: <c>name [(columns)] AS [[NOT] MATERIALIZED] (query)</c>.
/// </summary>
public sealed class CommonTableExpressionNode
{
    /// <summary>Gets or sets the name the statement reads the CTE by.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Gets or sets the column list; empty when the query's own column names are used.</summary>
    public List<string> ColumnNames { get; set; } = [];

    /// <summary>Gets or sets the query: a <see cref="SelectNode"/> or a <see cref="SetOperationNode"/>.</summary>
    public required SqlNode Query { get; set; }
}

/// <summary>
/// A statement with a WITH clause: its common table expressions, in order, and the query that reads them. A CTE whose
/// query reads its own name is evaluated as SQLite evaluates a recursive CTE, with or without RECURSIVE.
/// </summary>
public sealed class WithNode : SqlNode
{
    /// <summary>Gets or sets a value indicating whether the clause is WITH RECURSIVE.</summary>
    public bool IsRecursive { get; set; }

    /// <summary>Gets the common table expressions, in the order they are written.</summary>
    public List<CommonTableExpressionNode> CommonTableExpressions { get; } = [];

    /// <summary>
    /// Gets or sets the statement that reads the CTEs: a <see cref="SelectNode"/> or a <see cref="SetOperationNode"/>, or,
    /// as in SQLite, an <see cref="InsertNode"/>, <see cref="UpdateNode"/> or <see cref="DeleteNode"/>.
    /// </summary>
    public required SqlNode OuterQuery { get; set; }

    /// <inheritdoc/>
    /// <remarks>A visitor sees the outer query; <see cref="AstExecutor.ExecuteWith"/> runs the whole statement.</remarks>
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor) => OuterQuery.Accept(visitor);
}

/// <summary>
/// Represents an EXPLAIN QUERY PLAN statement.
/// </summary>
public class ExplainQueryPlanNode : SqlNode
{
    /// <summary>
    /// Gets or sets the inner statement being explained.
    /// </summary>
    public required SqlNode InnerStatement { get; set; }

    /// <inheritdoc/>
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor) =>
        throw new NotSupportedException("EXPLAIN QUERY PLAN is handled directly by the executor.");
}

/// <summary>
/// Represents a BEGIN TRANSACTION statement.
/// </summary>
public class BeginTransactionNode : SqlNode
{
    /// <summary>
    /// Gets or sets the transaction mode (DEFERRED, IMMEDIATE, EXCLUSIVE).
    /// </summary>
    public string Mode { get; set; } = "DEFERRED";

    /// <inheritdoc/>
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor) =>
        throw new NotSupportedException("BEGIN TRANSACTION is handled directly by the executor.");
}

/// <summary>
/// Represents a SAVEPOINT statement.
/// </summary>
public class SavepointNode : SqlNode
{
    /// <summary>
    /// Gets or sets the savepoint name.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the savepoint action (Save, Release, RollbackTo).
    /// </summary>
    public SavepointAction Action { get; set; }

    /// <inheritdoc/>
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor) =>
        throw new NotSupportedException("SAVEPOINT is handled directly by the executor.");
}

/// <summary>
/// Savepoint action types.
/// </summary>
public enum SavepointAction
{
    /// <summary>Create a savepoint.</summary>
    Save,

    /// <summary>Release (commit) a savepoint.</summary>
    Release,

    /// <summary>Rollback to a savepoint.</summary>
    RollbackTo,
}
