// <copyright file="EnhancedSqlParser.Select.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

/// <summary>
/// SELECT statement parsing methods for EnhancedSqlParser.
/// Handles SELECT, FROM, JOIN, WHERE, GROUP BY, HAVING, ORDER BY, LIMIT/OFFSET.
/// </summary>
public partial class EnhancedSqlParser
{
    /// <summary>
    /// Parses a SELECT statement and checks for a trailing set operation (UNION / UNION ALL / INTERSECT / EXCEPT).
    /// If found, wraps both arms into a <see cref="SetOperationNode"/>.
    /// </summary>
    private SqlNode ParseSelectOrSetOperation()
    {
        var left = ParseSelect();

        var setOp = TryParseSetOperationType();
        if (setOp is null)
        {
            return left;
        }

        var right = ParseSelect(stopBeforeOrderBy: true);

        var node = new SetOperationNode
        {
            Position = _position,
            Left = left,
            Right = right,
            Operation = setOp.Value,
        };

        // A third arm and more (a UNION b UNION c) were refused as trailing content.
        while (TryParseSetOperationType() is { } nextOperation)
        {
            node.FollowingArms.Add((nextOperation, ParseSelect(stopBeforeOrderBy: true)));
        }

        // Outer ORDER BY applies to the combined result
        if (MatchKeyword("ORDER"))
        {
            if (!MatchKeyword("BY"))
                RecordError("Expected BY after ORDER");
            else
                node.OrderBy = ParseOrderBy();
        }

        // Outer LIMIT/OFFSET applies to the combined result
        if (MatchKeyword("LIMIT"))
        {
            node.Limit = ParseInteger();
            if (MatchKeyword("OFFSET"))
                node.Offset = ParseInteger();
        }

        return node;
    }

    /// <summary>
    /// Attempts to consume a set operation keyword. Returns null if not found.
    /// </summary>
    private SetOperationType? TryParseSetOperationType()
    {
        if (MatchKeyword("UNION"))
        {
            return MatchKeyword("ALL") ? SetOperationType.UnionAll : SetOperationType.Union;
        }

        if (MatchKeyword("INTERSECT"))
        {
            return SetOperationType.Intersect;
        }

        if (MatchKeyword("EXCEPT"))
        {
            return SetOperationType.Except;
        }

        return null;
    }

    /// <summary>
    /// Parses <c>WITH [RECURSIVE] name [(columns)] AS [[NOT] MATERIALIZED] (query) [, …] outer_query</c>. Each query may be
    /// a set operation. Only one CTE, with a column list and a SELECT or UNION body, was read before, and nothing ran the
    /// node.
    /// </summary>
    private SqlNode ParseWithCte()
    {
        int start = _position;
        ConsumeKeyword(); // WITH
        bool isRecursive = MatchKeyword("RECURSIVE");

        var ctes = new List<CommonTableExpressionNode>();
        do
        {
            ctes.Add(ParseCommonTableExpression());
        }
        while (MatchToken(","));

        var with = new WithNode
        {
            Position = start,
            IsRecursive = isRecursive,
            OuterQuery = ParseSelectOrSetOperation(),
        };
        with.CommonTableExpressions.AddRange(ctes);
        return with;
    }

    private CommonTableExpressionNode ParseCommonTableExpression()
    {
        var name = ConsumeIdentifier();
        if (name is null)
            RecordError("Expected a name for the common table expression");

        var columns = MatchToken("(") ? ParseCteColumnList() : [];

        if (!MatchKeyword("AS"))
            RecordError("Expected AS after the common table expression's name");

        // [NOT] MATERIALIZED is a planner hint in SQLite; the answer is the same either way.
        if (MatchKeyword("NOT") && !MatchKeyword("MATERIALIZED"))
            RecordError("Expected MATERIALIZED after NOT");
        else
            MatchKeyword("MATERIALIZED");

        if (!MatchToken("("))
            RecordError("Expected ( before the common table expression's query");

        var query = ParseSelectOrSetOperation();

        if (!MatchToken(")"))
            RecordError("Expected ) after the common table expression's query");

        return new CommonTableExpressionNode { Name = name ?? string.Empty, ColumnNames = columns, Query = query };
    }

    /// <summary>A CTE's column list, after its opening parenthesis.</summary>
    private List<string> ParseCteColumnList()
    {
        List<string> columns = [];
        do
        {
            var column = ConsumeIdentifier();
            if (column is null)
                RecordError("Expected a column name in the common table expression's column list");
            else
                columns.Add(column);
        }
        while (MatchToken(","));

        if (!MatchToken(")"))
            RecordError("Expected ) after the common table expression's column list");

        return columns;
    }

    /// <summary>
    /// Parses EXPLAIN QUERY PLAN SELECT ...
    /// </summary>
    private SqlNode ParseExplainQueryPlan()
    {
        ConsumeKeyword(); // EXPLAIN
        MatchKeyword("QUERY");
        MatchKeyword("PLAN");

        var inner = ParseSelectOrSetOperation();
        return new ExplainQueryPlanNode
        {
            Position = _position,
            InnerStatement = inner,
        };
    }

    /// <summary>
    /// Parses BEGIN [DEFERRED|IMMEDIATE|EXCLUSIVE] [TRANSACTION].
    /// </summary>
    private SqlNode ParseBeginTransaction()
    {
        ConsumeKeyword(); // BEGIN
        var mode = "DEFERRED";

        var next = PeekKeyword()?.ToUpperInvariant();
        if (next is "IMMEDIATE" or "EXCLUSIVE" or "DEFERRED")
        {
            mode = next;
            ConsumeKeyword();
        }

        MatchKeyword("TRANSACTION"); // optional

        return new BeginTransactionNode
        {
            Position = _position,
            Mode = mode,
        };
    }

    /// <summary>
    /// Parses SAVEPOINT name.
    /// </summary>
    private SqlNode ParseSavepointStatement()
    {
        ConsumeKeyword(); // SAVEPOINT
        var name = ConsumeIdentifier() ?? "";
        return new SavepointNode
        {
            Position = _position,
            Name = name,
            Action = SavepointAction.Save,
        };
    }

    /// <summary>
    /// Parses RELEASE [SAVEPOINT] name.
    /// </summary>
    private SqlNode ParseReleaseStatement()
    {
        ConsumeKeyword(); // RELEASE
        MatchKeyword("SAVEPOINT"); // optional
        var name = ConsumeIdentifier() ?? "";
        return new SavepointNode
        {
            Position = _position,
            Name = name,
            Action = SavepointAction.Release,
        };
    }

    /// <summary>
    /// Parses ROLLBACK [TO [SAVEPOINT] name].
    /// </summary>
    private SqlNode ParseRollbackStatement()
    {
        ConsumeKeyword(); // ROLLBACK
        if (MatchKeyword("TO"))
        {
            MatchKeyword("SAVEPOINT"); // optional
            var name = ConsumeIdentifier() ?? "";
            return new SavepointNode
            {
                Position = _position,
                Name = name,
                Action = SavepointAction.RollbackTo,
            };
        }

        // Plain ROLLBACK (no savepoint)
        return new BeginTransactionNode
        {
            Position = _position,
            Mode = "ROLLBACK",
        };
    }

    /// <summary>
    /// Parses the SELECT inside a subquery's parentheses. A set operation there (<c>IN (SELECT a FROM t UNION SELECT 9)</c>,
    /// <c>FROM (… UNION …)</c>) was refused at its UNION; it is now read whole and wrapped as <c>SELECT * FROM</c> the
    /// compound, so every place that holds a subquery's <see cref="SelectNode"/> can hold it.
    /// </summary>
    private SelectNode ParseSubquerySelect()
    {
        var parsed = ParseSelectOrSetOperation();
        if (parsed is not SetOperationNode compound)
        {
            return (SelectNode)parsed;
        }

        return new SelectNode
        {
            Position = compound.Position,
            Columns = [new ColumnNode { Name = "*", IsWildcard = true }],
            From = new FromNode { Position = compound.Position, CompoundSubquery = compound },
        };
    }

    private SelectNode ParseSelect(bool stopBeforeOrderBy = false)
    {
        var node = new SelectNode { Position = _position };

        try
        {
            ConsumeKeyword(); // SELECT

            if (MatchKeyword("DISTINCT"))
                node.IsDistinct = true;

            // Parse columns
            node.Columns = ParseSelectColumns();

            // Parse optional OPTIONALLY keyword after select list
            if (MatchKeyword("OPTIONALLY"))
                node.IsOptionalProjection = true;

            // Parse FROM clause
            if (MatchKeyword("FROM"))
                node.From = ParseFrom();

            // Parse optional top-level GRAPH_RAG clause
            if (MatchKeyword("GRAPH_RAG"))
                node.GraphRag = ParseGraphRagClause();

            // Parse WHERE clause
            if (MatchKeyword("WHERE"))
                node.Where = ParseWhere();

            // Parse GROUP BY clause
            if (MatchKeyword("GROUP"))
            {
                if (!MatchKeyword("BY"))
                    RecordError("Expected BY after GROUP");
                else
                    node.GroupBy = ParseGroupBy();
            }

            // Parse HAVING clause
            if (MatchKeyword("HAVING"))
                node.Having = ParseHaving();

            if (!stopBeforeOrderBy)
            {
                // Parse ORDER BY clause
                if (MatchKeyword("ORDER"))
                {
                    if (!MatchKeyword("BY"))
                        RecordError("Expected BY after ORDER");
                    else
                        node.OrderBy = ParseOrderBy();
                }

                // Parse LIMIT/OFFSET clause
                if (MatchKeyword("LIMIT"))
                {
                    node.Limit = ParseInteger();
                    if (MatchKeyword("OFFSET"))
                        node.Offset = ParseInteger();
                }
            }
        }
        catch (Exception ex)
        {
            RecordError($"Error parsing SELECT: {ex.Message}");
        }

        return node;
    }

    private GraphRagClauseNode ParseGraphRagClause()
    {
        var clause = new GraphRagClauseNode { Position = _position };

        string? question = TryConsumeGraphRagQuestionLiteral();
        if (string.IsNullOrWhiteSpace(question))
        {
            RecordError("GRAPH_RAG requires a non-empty string question literal");
            return clause;
        }

        clause.Question = question;

        bool continueParsing = true;
        while (continueParsing)
        {
            if (MatchKeyword("LIMIT"))
            {
                var limit = ParseInteger();
                if (limit is null || limit <= 0)
                    RecordError("GRAPH_RAG LIMIT must be a positive integer");
                else
                    clause.Limit = limit;

                continue;
            }

            if (MatchKeyword("TOP_K"))
            {
                var topK = ParseInteger();
                if (topK is null || topK <= 0)
                    RecordError("GRAPH_RAG TOP_K must be a positive integer");
                else
                    clause.TopK = topK;

                continue;
            }

            if (MatchKeyword("WITH"))
            {
                if (MatchKeyword("CONTEXT"))
                {
                    clause.IncludeContext = true;
                    continue;
                }

                if (MatchKeyword("SCORE"))
                {
                    if (!MatchToken(">"))
                    {
                        RecordError("GRAPH_RAG WITH SCORE requires '>' comparator");
                        continue;
                    }

                    var scoreLiteral = ParseLiteral();
                    if (scoreLiteral?.Value is int i)
                    {
                        clause.MinScore = i;
                    }
                    else if (scoreLiteral?.Value is double d)
                    {
                        clause.MinScore = d;
                    }
                    else
                    {
                        RecordError("GRAPH_RAG WITH SCORE requires numeric literal");
                    }

                    if (clause.MinScore is < 0 or > 1)
                    {
                        RecordError("GRAPH_RAG WITH SCORE must be between 0 and 1");
                    }

                    continue;
                }

                RecordError("GRAPH_RAG WITH supports only SCORE > <number> or CONTEXT");
                continue;
            }

            continueParsing = false;
        }

        return clause;
    }

    private string? TryConsumeGraphRagQuestionLiteral()
    {
        var sqlSlice = _sql.Substring(_position);

        // Standard SQL string literal: '...'
        var standard = Regex.Match(sqlSlice, @"^\s*'([^']*(?:''[^']*)*)'", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (standard.Success)
        {
            _position += standard.Length;
            return standard.Groups[1].Value.Replace("''", "'", StringComparison.Ordinal);
        }

        // Sanitized form produced by SQL sanitizer: ''...''
        var doubled = Regex.Match(sqlSlice, @"^\s*''([^']*(?:''[^']*)*)''", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (doubled.Success)
        {
            _position += doubled.Length;
            return doubled.Groups[1].Value.Replace("''", "'", StringComparison.Ordinal);
        }

        return null;
    }

    private List<ColumnNode> ParseSelectColumns()
    {
        List<ColumnNode> columns = [];

        try
        {
            do
            {
                var column = ParseColumn();
                if (column is not null)
                    columns.Add(column);
                else
                    break;
            } while (MatchToken(","));
        }
        catch (Exception ex)
        {
            RecordError($"Error parsing columns: {ex.Message}");
        }

        return columns;
    }

    private ColumnNode? ParseColumn()
    {
        var column = new ColumnNode { Position = _position };

        try
        {
            // Check for wildcard
            if (MatchToken("*"))
            {
                column.IsWildcard = true;
                return column;
            }

            if (TryParseLeadingExpressionItem(column))
            {
                return column;
            }

            // ✅ Issue #685 row 4: a CASE expression in the select list. Before this it reached the column path below,
            // which read `CASE` as a column name.
            if (MatchKeyword("CASE"))
            {
                var caseExpression = ParseCaseExpression();
                column.Expression = caseExpression;
                column.Name = "(case)";

                if (MatchKeyword("AS"))
                    column.Alias = ConsumeIdentifier();

                return column;
            }

            // Scalar MIN/MAX with 2+ arguments — parse as function expression before aggregate check
            var scalarMinMaxCheck = Regex.Match(
                _sql.Substring(_position),
                @"^\s*(MIN|MAX)\s*\(\s*[a-zA-Z_]\w*\s*,",
                RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
            if (scalarMinMaxCheck.Success)
            {
                var funcExpr = ParseFunctionCall();
                column.Expression = funcExpr;
                column.Name = funcExpr.FunctionName;

                if (MatchKeyword("AS"))
                    column.Alias = ConsumeIdentifier();

                return column;
            }

            // Check for aggregate function
            var funcMatch = Regex.Match(
                _sql.Substring(_position),
                @"^\s*(COUNT|SUM|AVG|MIN|MAX|STDDEV|STDDEV_SAMP|STDDEV_POP|VAR|VARIANCE|VAR_SAMP|VAR_POP|MEDIAN|PERCENTILE|MODE|CORR|CORRELATION|COVAR|COVARIANCE|COVAR_SAMP|COVAR_POP|GROUP_CONCAT|STRING_AGG|TOTAL)\s*\(",
                RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

            if (funcMatch.Success)
            {
                column.AggregateFunction = funcMatch.Groups[1].Value.ToUpperInvariant();
                _position += funcMatch.Length;

                // COUNT(DISTINCT b.aid) reads each value once; the keyword used to be read and dropped, so it counted
                // every row.
                column.AggregateDistinct = MatchKeyword("DISTINCT");

                if (MatchToken("*"))
                {
                    column.Name = "*";
                }
                else
                {
                    var tableAlias = ConsumeIdentifier();
                    if (tableAlias != null && MatchToken("."))
                    {
                        var columnName = ConsumeIdentifier();
                        if (columnName != null)
                        {
                            column.TableAlias = tableAlias;
                            column.Name = columnName;
                        }
                        else
                        {
                            column.Name = tableAlias;
                        }
                    }
                    else
                    {
                        column.Name = tableAlias ?? "";
                    }
                }

                if (MatchToken(","))
                {
                    // The second argument is a number for the percentile / bucket aggregates and a string for the
                    // string aggregates: `group_concat(label, ', ')` (issue #685 row 5) used to be reported as a parse
                    // error, so the whole statement was refused once parsing became strict.
                    var literal = ParseLiteral();
                    if (literal?.Value is string separator)
                    {
                        column.AggregateSeparator = separator;
                    }
                    else if (literal?.Value is double doubleValue)
                    {
                        column.AggregateArgument = doubleValue;
                    }
                    else if (literal?.Value is int intValue)
                    {
                        column.AggregateArgument = intValue;
                    }
                    else
                    {
                        RecordError("Expected a literal argument for the aggregate function");
                    }
                }

                if (!MatchToken(")"))
                    RecordError("Expected ) after aggregate function");

                if (MatchKeyword("AS"))
                    column.Alias = ConsumeIdentifier();

                return column;
            }

            // Check for window function
            var windowFuncMatch = Regex.Match(
                _sql.Substring(_position),
                @"^\s*(ROW_NUMBER|RANK|DENSE_RANK|LAG|LEAD|FIRST_VALUE|LAST_VALUE|NTILE|PERCENT_RANK|CUME_DIST)\s*\(",
                RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
            if (windowFuncMatch.Success)
            {
                column.WindowFunction = windowFuncMatch.Groups[1].Value.ToUpperInvariant();
                _position += windowFuncMatch.Length;

                // Parse function arguments
                if (column.WindowFunction is "LAG" or "LEAD")
                {
                    // LAG/LEAD take column and optional offset
                    var tableAlias = ConsumeIdentifier();
                    if (tableAlias != null && MatchToken("."))
                    {
                        var columnName = ConsumeIdentifier();
                        if (columnName != null)
                        {
                            column.TableAlias = tableAlias;
                            column.Name = columnName;
                        }
                        else
                        {
                            column.Name = tableAlias;
                        }
                    }
                    else
                    {
                        column.Name = tableAlias ?? "";
                    }

                    if (MatchToken(","))
                    {
                        var offsetLiteral = ParseLiteral();
                        if (offsetLiteral?.Value is int offset)
                        {
                            column.AggregateArgument = offset;
                        }
                        else
                        {
                            RecordError("Expected integer offset for LAG/LEAD");
                        }
                    }
                }
                else if (column.WindowFunction is "NTILE")
                {
                    // NTILE takes an integer bucket count
                    var literal = ParseLiteral();
                    if (literal?.Value is int n)
                    {
                        column.AggregateArgument = n;
                    }
                    else
                    {
                        RecordError("Expected integer argument for NTILE");
                    }
                    column.Name = "";
                }
                else if (column.WindowFunction is "PERCENT_RANK" or "CUME_DIST")
                {
                    // No arguments
                    column.Name = "";
                }
                else
                {
                    // Other window functions take a column
                    var tableAlias = ConsumeIdentifier();
                    if (tableAlias != null && MatchToken("."))
                    {
                        var columnName = ConsumeIdentifier();
                        if (columnName != null)
                        {
                            column.TableAlias = tableAlias;
                            column.Name = columnName;
                        }
                        else
                        {
                            column.Name = tableAlias;
                        }
                    }
                    else
                    {
                        column.Name = tableAlias ?? "";
                    }
                }

                if (!MatchToken(")"))
                    RecordError("Expected ) after window function");

                // Parse OVER clause
                if (!MatchKeyword("OVER"))
                    RecordError("Expected OVER clause for window function");

                if (!MatchToken("("))
                    RecordError("Expected ( after OVER");

                // Parse PARTITION BY
                if (MatchKeyword("PARTITION"))
                {
                    if (!MatchKeyword("BY"))
                        RecordError("Expected BY after PARTITION");

                    column.WindowPartitionBy = [];
                    do
                    {
                        var partCol = ConsumeIdentifier();
                        if (partCol != null)
                        {
                            column.WindowPartitionBy.Add(partCol);
                        }
                    } while (MatchToken(","));
                }

                // Parse ORDER BY
                if (MatchKeyword("ORDER"))
                {
                    if (!MatchKeyword("BY"))
                        RecordError("Expected BY after ORDER");

                    column.WindowOrderBy = [];
                    do
                    {
                        var orderCol = ConsumeIdentifier();
                        if (orderCol != null)
                        {
                            var isDescending = MatchKeyword("DESC");
                            if (!isDescending && !MatchKeyword("ASC"))
                            {
                                // Default to ASC
                            }
                            column.WindowOrderBy.Add(new OrderByItem
                            {
                                Column = new ColumnReferenceNode { ColumnName = orderCol },
                                IsAscending = !isDescending
                            });
                        }
                    } while (MatchToken(","));
                }

                // Parse optional FRAME clause (ROWS BETWEEN ... AND ... / RANGE BETWEEN ... AND ...)
                if (MatchKeyword("ROWS") || MatchKeyword("RANGE"))
                {
                    var frameType = _sql.Substring(_position - 5, 5).Trim().ToUpperInvariant().StartsWith("RANG") ? "RANGE" : "ROWS";
                    var frameParts = new System.Text.StringBuilder(frameType);
                    frameParts.Append(' ');

                    if (MatchKeyword("BETWEEN"))
                    {
                        frameParts.Append("BETWEEN ");
                        // Parse start bound
                        frameParts.Append(ConsumeFrameBound());
                        frameParts.Append(' ');
                        if (MatchKeyword("AND"))
                        {
                            frameParts.Append("AND ");
                            frameParts.Append(ConsumeFrameBound());
                        }
                    }
                    else
                    {
                        // Single bound like ROWS UNBOUNDED PRECEDING
                        frameParts.Append(ConsumeFrameBound());
                    }
                    column.WindowFrame = frameParts.ToString();
                }

                if (!MatchToken(")"))
                    RecordError("Expected ) after OVER clause");

                // Parse optional FILTER clause
                if (MatchKeyword("FILTER"))
                {
                    if (!MatchToken("("))
                        RecordError("Expected ( after FILTER");

                    if (!MatchKeyword("WHERE"))
                        RecordError("FILTER clause must use WHERE");

                    column.WindowFilter = ParseExpression();

                    if (!MatchToken(")"))
                        RecordError("Expected ) after FILTER clause");
                }

                if (MatchKeyword("AS"))
                    column.Alias = ConsumeIdentifier();

                return column;
            }

            // An item with an operator after its first operand (id + 1, name || 'x', id = 1, -id, (id + 1) * 2) is an
            // expression. The paths below read one operand only, so the rest was "Unexpected trailing content".
            if (ItemHasOperator() && TryParseExpressionItem(column))
            {
                return column;
            }

            // Parse table.column or column
            // First check for parenthesized expression (scalar subquery or grouped expression)
            var remaining = _sql.Substring(_position);

            // A SELECT-list item that is a literal is a value, not a column reference: EF Core projects `1` for an EXISTS
            // check and `NULL`/`TRUE` appear the same way. It used to reach the column path below, where it projected NULL
            // — and once the "no such column" rule landed it threw instead, because `1` is not a column of any row.
            var literalItem = Regex.Match(
                remaining,
                @"^\s*(-?\d+(\.\d+)?([eE][+-]?\d+)?|'([^']|'')*'|NULL|TRUE|FALSE)(?![A-Za-z0-9_])",
                RegexOptions.IgnoreCase,
                TimeSpan.FromSeconds(1));
            if (literalItem.Success)
            {
                var literal = ParseLiteral();
                if (literal is not null)
                {
                    column.Expression = literal;
                    column.Name = literal.Value?.ToString() ?? "NULL";

                    if (MatchKeyword("AS"))
                    {
                        column.Alias = ConsumeIdentifier();
                    }

                    return column;
                }
            }

            if (remaining.TrimStart().StartsWith('('))
            {
                // Named by its own text, as SQLite names an unaliased expression: two scalar subqueries were both
                // "(subquery)", so the second overwrote the first and `SELECT (SELECT …), (SELECT …)` had one column.
                int start = _position + (remaining.Length - remaining.TrimStart().Length);
                var expr = ParsePrimaryExpression();
                column.Expression = expr;
                column.Name = _sql[start.._position].Trim();

                if (MatchKeyword("AS"))
                    column.Alias = ConsumeIdentifier();

                return column;
            }

            // Check for scalar function calls (COALESCE, IIF, NULLIF, etc.)
            var scalarFuncMatch = Regex.Match(
                remaining,
                @"^\s*(\w+)\s*\(",
                RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
            if (scalarFuncMatch.Success)
            {
                // This is a scalar function — parse as expression
                var funcExpr = ParseFunctionCall();
                column.Expression = funcExpr;
                column.Name = funcExpr.FunctionName;

                if (MatchKeyword("AS"))
                    column.Alias = ConsumeIdentifier();

                return column;
            }

            var identifier = ConsumeIdentifier();
            if (identifier is null)
                return null;

            if (MatchToken("."))
            {
                column.TableAlias = identifier;
                column.Name = ConsumeIdentifier() ?? "";

                if (column.Name == "*")
                    column.IsWildcard = true;
            }
            else
            {
                column.Name = identifier;
            }

            // Parse alias
            if (MatchKeyword("AS"))
                column.Alias = ConsumeIdentifier();
        }
        catch (Exception ex)
        {
            RecordError($"Error parsing column: {ex.Message}");
        }

        return column;
    }

    /// <summary>
    /// Whether the select item that starts here holds an arithmetic, concatenation or comparison operator outside
    /// quotes and parentheses, before the next top-level comma, <c>AS</c> or <c>FROM</c>. A cheap test, so a plain item
    /// is not parsed twice.
    /// </summary>
    private static readonly Regex ColumnAggregateArgument = new(
        @"^\s*(?:DISTINCT\s+)?(?:\*|(?:(?:[A-Za-z_]\w*|""[^""]+""|\[[^\]]+\]|`[^`]+`)\s*\.\s*)?(?:[A-Za-z_]\w*|""[^""]+""|\[[^\]]+\]|`[^`]+`))\s*[,)]",
        RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    private static readonly Regex AggregateCallHead = new(
        @"^\s*(?:COUNT|SUM|AVG|MIN|MAX|TOTAL|GROUP_CONCAT|STRING_AGG)\s*\(",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        TimeSpan.FromSeconds(1));

    /// <summary>
    /// Reads a select item that starts as an expression the item paths below do not read whole, named by its text as
    /// SQLite names it. A CASE item was read up to its END, so `CASE … END || '!'` left "|| '!'" as trailing content,
    /// and every CASE was named "(case)", so `SELECT CASE …, CASE …` kept only the last. An aggregate over an expression
    /// (SUM(CASE WHEN … END), COUNT(id + 1)) was refused: the aggregate path reads a column or * as its argument.
    /// Returns <c>false</c>, with the position restored, for any other item.
    /// </summary>
    private bool TryParseLeadingExpressionItem(ColumnNode column)
    {
        bool startsWithCase = PeekKeyword()?.ToUpperInvariant() == "CASE";
        var aggregate = startsWithCase ? Match.Empty : AggregateCallHead.Match(_sql[_position..]);
        return (startsWithCase || (aggregate.Success && !AggregateArgumentIsColumn(aggregate.Length))) &&
               TryParseExpressionItem(column);
    }

    /// <summary>
    /// Whether the aggregate call whose name and opening parenthesis take <paramref name="headLength"/> characters from
    /// here has a column or <c>*</c> as its argument (<c>COUNT(*)</c>, <c>SUM(DISTINCT b.aid)</c>), the form the aggregate
    /// column reads. A CASE keyword is not a column.
    /// </summary>
    private bool AggregateArgumentIsColumn(int headLength)
    {
        var argument = _sql.AsSpan(_position + headLength);
        var trimmed = argument.TrimStart();
        if (trimmed.StartsWith("CASE", StringComparison.OrdinalIgnoreCase) &&
            (trimmed.Length == 4 || !(char.IsLetterOrDigit(trimmed[4]) || trimmed[4] == '_')))
        {
            return false;
        }

        return ColumnAggregateArgument.IsMatch(_sql[(_position + headLength)..]);
    }

    private bool ItemHasOperator()
    {
        int depth = 0;
        bool atStart = true;
        for (int i = _position; i < _sql.Length; i++)
        {
            char c = _sql[i];
            if (char.IsWhiteSpace(c))
            {
                continue;
            }

            if (c is '\'' or '"' or '`' or '[')
            {
                var close = c == '[' ? ']' : c;
                i = _sql.IndexOf(close, i + 1);
                if (i < 0)
                {
                    return false;
                }

                atStart = false;
                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                if (--depth < 0)
                {
                    return false;
                }
            }
            else if (depth == 0)
            {
                if (c == ',')
                {
                    return false;
                }

                if (char.IsLetter(c) && (i == 0 || !(char.IsLetterOrDigit(_sql[i - 1]) || _sql[i - 1] == '_')))
                {
                    var rest = _sql.AsSpan(i);
                    if (IsWord(rest, "FROM") || IsWord(rest, "AS"))
                    {
                        return false;
                    }
                }
                else if (c is '+' or '*' or '/' or '%' or '|' or '=' or '<' or '>' or '!' || (c == '-' && !atStart))
                {
                    return true;
                }
                else if (c == '-' && atStart && i + 1 < _sql.Length && !char.IsDigit(_sql[i + 1]) && _sql[i + 1] != '.')
                {
                    return true;    // -id
                }
            }

            atStart = false;
        }

        return false;

        static bool IsWord(ReadOnlySpan<char> text, string word)
            => text.StartsWith(word, StringComparison.OrdinalIgnoreCase) &&
               (text.Length == word.Length || !(char.IsLetterOrDigit(text[word.Length]) || text[word.Length] == '_'));
    }

    /// <summary>
    /// Parses the select item as one expression, named by its text as SQLite names it, with an optional alias.
    /// Returns <c>false</c>, with the position and errors restored, when the parse fails.
    /// </summary>
    private bool TryParseExpressionItem(ColumnNode column)
    {
        int start = _position;
        int errors = _errors.Count;
        var expression = ParseExpression();
        if (_errors.Count != errors)
        {
            _errors.RemoveRange(errors, _errors.Count - errors);
            _position = start;
            return false;
        }

        column.Expression = expression;
        column.Name = _sql[start.._position].Trim();
        if (MatchKeyword("AS"))
        {
            column.Alias = ConsumeIdentifier();
        }

        return true;
    }

    private FromNode ParseFrom()
    {
        var node = new FromNode { Position = _position };

        try
        {
            // Check for subquery
            if (MatchToken("("))
            {
                node.Subquery = ParseSubquerySelect();
                if (!MatchToken(")"))
                    RecordError("Expected ) after subquery");
            }
            else
            {
                var tableName = ConsumeIdentifier();
                if (tableName is null)
                {
                    RecordError("Expected table name after FROM");
                    node.TableName = "";
                }
                else
                {
                    node.TableName = tableName;
                }
            }

            // Parse alias
            if (MatchKeyword("AS"))
                node.Alias = ConsumeIdentifier();
            else
            {
                // Implicit alias
                var nextKeyword = PeekKeyword();
                if (nextKeyword is not null && !IsReservedKeyword(nextKeyword))
                    node.Alias = ConsumeIdentifier();
            }

            // Parse JOINs
            while (true)
            {
                var joinType = ParseJoinType();
                if (joinType is null)
                    break;

                var join = ParseJoin(joinType.Value);
                if (join is not null)
                    node.Joins.Add(join);
            }
        }
        catch (Exception ex)
        {
            RecordError($"Error parsing FROM: {ex.Message}");
        }

        return node;
    }

    private JoinNode.JoinType? ParseJoinType()
    {
        if (MatchKeyword("CROSS"))
        {
            if (!MatchKeyword("JOIN"))
                RecordError("Expected JOIN after CROSS");
            return JoinNode.JoinType.Cross;
        }

        if (MatchKeyword("INNER"))
        {
            if (!MatchKeyword("JOIN"))
                RecordError("Expected JOIN after INNER");
            return JoinNode.JoinType.Inner;
        }

        if (MatchKeyword("LEFT"))
        {
            MatchKeyword("OUTER"); // Optional
            if (!MatchKeyword("JOIN"))
                RecordError("Expected JOIN after LEFT [OUTER]");
            return JoinNode.JoinType.Left;
        }

        if (MatchKeyword("RIGHT"))
        {
            MatchKeyword("OUTER"); // Optional
            if (!MatchKeyword("JOIN"))
                RecordError("Expected JOIN after RIGHT [OUTER]");
            return JoinNode.JoinType.Right;
        }

        if (MatchKeyword("FULL"))
        {
            MatchKeyword("OUTER"); // Optional
            if (!MatchKeyword("JOIN"))
                RecordError("Expected JOIN after FULL [OUTER]");
            return JoinNode.JoinType.Full;
        }

        if (MatchKeyword("JOIN"))
        {
            return JoinNode.JoinType.Inner;
        }

        return null;
    }

    private JoinNode? ParseJoin(JoinNode.JoinType joinType)
    {
        var node = new JoinNode { Position = _position, Type = joinType };

        try
        {
            node.Table = ParseFrom();

            if (joinType != JoinNode.JoinType.Cross && MatchKeyword("ON"))
            {
                node.OnCondition = ParseExpression();
            }
        }
        catch (Exception ex)
        {
            RecordError($"Error parsing JOIN: {ex.Message}");
        }

        return node;
    }

    private WhereNode ParseWhere()
    {
        var node = new WhereNode { Position = _position };

        try
        {
            node.Condition = ParseExpression();
        }
        catch (Exception ex)
        {
            RecordError($"Error parsing WHERE: {ex.Message}");
        }

        return node;
    }

    private GroupByNode ParseGroupBy()
    {
        var node = new GroupByNode { Position = _position };

        try
        {
            do
            {
                int termStart = _position;
                var tableAlias = ConsumeIdentifier();
                bool qualified = tableAlias is not null && MatchToken(".");
                var columnName = qualified ? ConsumeIdentifier() ?? "" : tableAlias;

                // A term that is not a column (CASE … END, id % 2, upper(name)) is an expression: only the column was
                // read, so the rest was refused as trailing content.
                bool isCase = !qualified && tableAlias is not null && tableAlias.Equals("CASE", StringComparison.OrdinalIgnoreCase);
                if (columnName is null || isCase || ContinuesAsExpression())
                {
                    _position = termStart;
                    var expression = ParseExpression();
                    node.Columns.Add(new ColumnReferenceNode { ColumnName = _sql[termStart.._position].Trim() });
                    node.Expressions.Add(expression);
                    continue;
                }

                node.Columns.Add(new ColumnReferenceNode { TableAlias = qualified ? tableAlias : null, ColumnName = columnName });
                node.Expressions.Add(null);
            } while (MatchToken(","));
        }
        catch (Exception ex)
        {
            RecordError($"Error parsing GROUP BY: {ex.Message}");
        }

        return node;
    }

    private HavingNode ParseHaving()
    {
        var node = new HavingNode { Position = _position };

        try
        {
            node.Condition = ParseExpression();
        }
        catch (Exception ex)
        {
            RecordError($"Error parsing HAVING: {ex.Message}");
        }

        return node;
    }

    /// <summary>Returns <c>true</c> when the text after the current position continues an expression (a call, an operator).</summary>
    private bool ContinuesAsExpression()
    {
        int i = _position;
        while (i < _sql.Length && char.IsWhiteSpace(_sql[i]))
        {
            i++;
        }

        return i < _sql.Length && _sql[i] is '(' or '+' or '-' or '*' or '/' or '%' or '|';
    }

    /// <summary>
    /// Reads one ORDER BY key from <paramref name="itemStart"/> as an expression, up to the next top-level comma or the end
    /// of the ORDER BY list, with its ASC/DESC.
    /// </summary>
    private bool TryParseExpressionOrderItem(int itemStart, out OrderByItem item)
    {
        item = null!;
        int end = FindOrderItemEnd(itemStart);
        var text = _sql[itemStart..end].Trim();
        bool ascending = true;
        var direction = Regex.Match(text, @"\s+(ASC|DESC)$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (direction.Success)
        {
            ascending = direction.Groups[1].Value.Equals("ASC", StringComparison.OrdinalIgnoreCase);
            text = text[..direction.Index].TrimEnd();
        }

        // An aggregate call (ORDER BY COUNT(*) DESC) is a key of a grouped SELECT that the executor answers per group; the
        // scalar parser does not read one, so the statement was refused with "Unexpected trailing content: '(*) …'".
        if (text.Length == 0)
        {
            return false;
        }

        // A key the scalar reader does not read (CASE, an aggregate inside an expression) is parsed as an expression of
        // the statement, which the executor evaluates.
        ExpressionNode? node = null;
        if (!SqlScalarExpression.TryParse(text, out _) && !AstExecutor.TryReadAggregateCall(text, out _) &&
            !TryParseWholeExpression(itemStart, text, out node))
        {
            return false;
        }

        item = new OrderByItem
        {
            Column = new ColumnReferenceNode { ColumnName = text },
            Expression = node is null ? text : null,
            Node = node,
            IsAscending = ascending,
        };
        _position = end;
        return true;
    }

    /// <summary>
    /// Parses <paramref name="text"/>, which starts at or after <paramref name="start"/>, as one expression of the
    /// statement. Returns <c>false</c>, with the position and errors restored, unless the parse reads exactly the text.
    /// </summary>
    private bool TryParseWholeExpression(int start, string text, out ExpressionNode? node)
    {
        int position = _position;
        int errors = _errors.Count;
        _position = _sql.IndexOf(text, start, StringComparison.Ordinal);
        int textStart = _position;
        node = _position < 0 ? null : ParseExpression();
        bool whole = node is not null && _errors.Count == errors &&
                     _sql[textStart.._position].Trim().Length == text.Length;
        if (_errors.Count > errors)
        {
            _errors.RemoveRange(errors, _errors.Count - errors);
        }

        _position = position;
        if (!whole)
        {
            node = null;
        }

        return whole;
    }

    /// <summary>The end of the ORDER BY key starting at <paramref name="start"/>: a top-level comma, a closing parenthesis
    /// that ends a subquery, LIMIT/OFFSET/a set operator, a semicolon or the end of the statement.</summary>
    private int FindOrderItemEnd(int start)
    {
        int depth = 0;
        for (int i = start; i < _sql.Length; i++)
        {
            char c = _sql[i];
            if (c is '\'' or '"' or '`' or '[')
            {
                char close = c == '[' ? ']' : c;
                for (i++; i < _sql.Length && _sql[i] != close; i++)
                {
                }

                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                if (depth == 0)
                {
                    return i;
                }

                depth--;
            }
            else if (depth == 0 && (c is ',' or ';'))
            {
                return i;
            }
            else if (depth == 0 && char.IsWhiteSpace(c) &&
                     Regex.IsMatch(_sql[(i + 1)..], @"^(LIMIT|OFFSET|UNION|INTERSECT|EXCEPT)\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
            {
                return i;
            }
        }

        return _sql.Length;
    }

    private OrderByNode ParseOrderBy()
    {
        var node = new OrderByNode { Position = _position };

        try
        {
            do
            {
                // Peek ahead to check if it's a numeric column position
                var numMatch = Regex.Match(_sql[_position..], @"^\s*(\d+)", RegexOptions.None, TimeSpan.FromSeconds(1));
                if (numMatch.Success && int.TryParse(numMatch.Groups[1].Value, out var ordinal))
                {
                    _position += numMatch.Length;
                    var item = new OrderByItem
                    {
                        Column = new ColumnReferenceNode { ColumnName = ordinal.ToString() },
                        OrdinalPosition = ordinal,
                        IsAscending = !MatchKeyword("DESC")
                    };
                    MatchKeyword("ASC");
                    node.Items.Add(item);
                }
                else
                {
                    int itemStart = _position;
                    var tableAlias = ConsumeIdentifier();

                    // ORDER BY CASE … END: the keyword was read as a column named CASE and the rest refused.
                    if (tableAlias is not null && tableAlias.Equals("CASE", StringComparison.OrdinalIgnoreCase) &&
                        _sql[itemStart.._position].Trim().Equals("CASE", StringComparison.OrdinalIgnoreCase))
                    {
                        _position = itemStart;
                        tableAlias = null;
                    }

                    if (tableAlias is null)
                    {
                        if (TryParseExpressionOrderItem(itemStart, out var startsWithExpression))
                        {
                            node.Items.Add(startsWithExpression);
                            continue;
                        }

                        break;
                    }

                    string columnName;
                    if (MatchToken("."))
                    {
                        columnName = ConsumeIdentifier() ?? "";
                    }
                    else
                    {
                        columnName = tableAlias;
                        tableAlias = null;
                    }

                    // A key that continues past the column name — LENGTH(name), price * qty — is an expression. Up to
                    // 2.1.4 only the name was read: `ORDER BY LENGTH(name)` left "(name)" as unparsed trailing content and
                    // the rows came back unsorted.
                    if (ContinuesAsExpression() && TryParseExpressionOrderItem(itemStart, out var expressionItem))
                    {
                        node.Items.Add(expressionItem);
                        continue;
                    }

                    var item = new OrderByItem
                    {
                        Column = new ColumnReferenceNode { TableAlias = tableAlias, ColumnName = columnName },
                        IsAscending = !MatchKeyword("DESC")
                    };

                    MatchKeyword("ASC");
                    node.Items.Add(item);
                }
            } while (MatchToken(","));
        }
        catch (Exception ex)
        {
            RecordError($"Error parsing ORDER BY: {ex.Message}");
        }

        return node;
    }
}
