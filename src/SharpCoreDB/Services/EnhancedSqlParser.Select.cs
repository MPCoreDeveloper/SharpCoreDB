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
        var left = ParseQueryArm(stopBeforeOrderBy: false);

        var setOp = TryParseSetOperationType();
        if (setOp is null)
        {
            return left;
        }

        var right = ParseQueryArm(stopBeforeOrderBy: true);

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
            node.FollowingArms.Add((nextOperation, ParseQueryArm(stopBeforeOrderBy: true)));
        }

        // Outer ORDER BY applies to the combined result
        if (MatchKeyword("ORDER"))
        {
            if (!MatchKeyword("BY"))
                RecordError("Expected BY after ORDER");
            else
                node.OrderBy = ParseOrderBy();
        }

        // Outer standard paging (OFFSET … ROWS / FETCH …) applies to the combined result.
        ParsePaging(out var limit, out var offset, out var withTies, out var limitPercent);
        node.Limit = limit;
        node.Offset = offset;
        node.WithTies = withTies;
        node.LimitPercent = limitPercent;

        return node;
    }

    /// <summary>
    /// Parses one query arm of a set operation: a SELECT, or a parenthesized query expression
    /// (<c>(SELECT …)</c>, <c>(SELECT … UNION SELECT …)</c>). A nested compound is wrapped as a derived-table
    /// SELECT so the set-operation node's arms stay SELECT nodes, as every executor path expects.
    /// </summary>
    /// <param name="stopBeforeOrderBy">Whether a plain SELECT arm stops before an outer ORDER BY.</param>
    /// <returns>The arm as a SELECT node.</returns>
    private SelectNode ParseQueryArm(bool stopBeforeOrderBy)
    {
        if (!MatchToken("("))
        {
            return ParseSelect(stopBeforeOrderBy);
        }

        var inner = ParseSelectOrSetOperation();
        if (!MatchToken(")"))
        {
            RecordError("Expected ) after query expression");
        }

        if (inner is SelectNode select)
        {
            return select;
        }

        if (inner is SetOperationNode compound)
        {
            return new SelectNode
            {
                Position = compound.Position,
                Columns = [new ColumnNode { Name = "*", IsWildcard = true }],
                From = new FromNode { Position = compound.Position, CompoundSubquery = compound },
            };
        }

        RecordError("Expected a query expression inside parentheses");
        return new SelectNode();
    }

    /// <summary>
    /// Parses SQLite's LIMIT/OFFSET forms and the standard <c>OFFSET n ROW[S]</c> /
    /// <c>FETCH FIRST|NEXT [n] ROW[S] ONLY|WITH TIES</c> paging clause.
    /// </summary>
    /// <param name="limit">The row limit, or <see langword="null"/> for all rows.</param>
    /// <param name="offset">The rows to skip, or <see langword="null"/> for none.</param>
    /// <param name="withTies">Whether <c>WITH TIES</c> was requested.</param>
    /// <param name="limitPercent">The <c>PERCENT</c> of <c>FETCH FIRST n PERCENT ROWS ONLY</c>, or <see langword="null"/>.</param>
    private void ParsePaging(out int? limit, out int? offset, out bool withTies, out double? limitPercent)
    {
        limit = null;
        offset = null;
        withTies = false;
        limitPercent = null;

        if (MatchKeyword("LIMIT") && TryParsePagingExpression(out long rawLimit))
        {
            limit = rawLimit < 0 ? null : (int)Math.Min(rawLimit, int.MaxValue);
            if (MatchToken(","))
            {
                // SQLite's LIMIT offset, count form.
                offset = (int)Math.Clamp(rawLimit, 0, int.MaxValue);
                if (TryParsePagingExpression(out long rawCount))
                {
                    limit = rawCount < 0 ? null : (int)Math.Min(rawCount, int.MaxValue);
                }
                else
                {
                    limit = null;
                }
            }
            else if (MatchKeyword("OFFSET"))
            {
                offset = TryParsePagingExpression(out long rawOffset)
                    ? (int)Math.Clamp(rawOffset, 0, int.MaxValue)
                    : null;
            }
        }

        if (MatchKeyword("OFFSET"))
        {
            offset = ParseInteger();
            MatchKeyword("ROW");
            MatchKeyword("ROWS");
            if (MatchKeyword("FETCH"))
            {
                ParseFetchClause(ref limit, ref withTies, ref limitPercent);
            }
        }
        else if (MatchKeyword("FETCH"))
        {
            ParseFetchClause(ref limit, ref withTies, ref limitPercent);
        }
    }

    /// <summary>Parses <c>FIRST|NEXT [n] [PERCENT] ROW|ROWS ONLY|WITH TIES</c> after <c>FETCH</c>.</summary>
    /// <param name="limit">Receives the row count (1 when omitted).</param>
    /// <param name="withTies">Receives whether <c>WITH TIES</c> was requested.</param>
    /// <param name="limitPercent">Receives the <c>PERCENT</c> value when the count is a percentage of the result.</param>
    private void ParseFetchClause(ref int? limit, ref bool withTies, ref double? limitPercent)
    {
        if (!MatchKeyword("FIRST") && !MatchKeyword("NEXT"))
        {
            RecordError("Expected FIRST or NEXT after FETCH");
        }

        limit = ParseInteger() ?? 1;
        if (MatchKeyword("PERCENT"))
        {
            limitPercent = limit.Value;
        }

        if (!MatchKeyword("ROW") && !MatchKeyword("ROWS"))
        {
            RecordError("Expected ROW or ROWS after FETCH FIRST/NEXT");
        }

        if (MatchKeyword("WITH"))
        {
            if (!MatchKeyword("TIES"))
            {
                RecordError("Expected TIES after WITH");
            }

            withTies = true;
        }
        else if (!MatchKeyword("ONLY"))
        {
            RecordError("Expected ONLY or WITH TIES after FETCH");
        }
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
            return MatchKeyword("ALL") ? SetOperationType.IntersectAll : SetOperationType.Intersect;
        }

        if (MatchKeyword("EXCEPT"))
        {
            return MatchKeyword("ALL") ? SetOperationType.ExceptAll : SetOperationType.Except;
        }

        return null;
    }

    /// <summary>
    /// Parses <c>WITH [RECURSIVE] name [(columns)] AS [[NOT] MATERIALIZED] (query) [, …] statement</c>, where the statement
    /// is a query or, as in SQLite, an <c>INSERT</c>, <c>UPDATE</c> or <c>DELETE</c> whose CTEs are in scope. Each CTE's
    /// query may be a set operation. Only one CTE, with a column list and a SELECT or UNION body, was read before, and
    /// nothing ran the node.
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

        // The statement the CTEs are defined for: a query, or an INSERT, UPDATE or DELETE that reads them.
        SqlNode outer = PeekKeyword()?.ToUpperInvariant() switch
        {
            "INSERT" => ParseInsert(),
            "UPDATE" => ParseUpdate(),
            "DELETE" => ParseDelete(),
            _ => ParseSelectOrSetOperation(),
        };

        var with = new WithNode
        {
            Position = start,
            IsRecursive = isRecursive,
            OuterQuery = outer,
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

    /// <summary>Parses a <c>VALUES (…), (…)</c> query expression or derived table.</summary>
    /// <returns>The VALUES node.</returns>
    private ValuesNode ParseValuesNode()
    {
        var node = new ValuesNode { Position = _position };

        try
        {
            ConsumeKeyword(); // VALUES
            do
            {
                if (!MatchToken("("))
                {
                    RecordError("Expected ( after VALUES");
                    break;
                }

                var row = new List<ExpressionNode>();
                var rest = _sql.AsSpan(_position).TrimStart();
                if (rest.Length > 0 && rest[0] != ')')
                {
                    do
                    {
                        row.Add(ParseExpression());
                    }
                    while (MatchToken(","));
                }

                if (!MatchToken(")"))
                {
                    RecordError("Expected ) after VALUES row");
                }

                node.Rows.Add(row);
            }
            while (MatchToken(","));
        }
        catch (Exception ex)
        {
            RecordError($"Error parsing VALUES: {ex.Message}");
        }

        return node;
    }


    /// <summary>
    /// Parses the SELECT inside a subquery's parentheses. A set operation there (<c>IN (SELECT a FROM t UNION SELECT 9)</c>,
    /// <c>FROM (… UNION …)</c>) was refused at its UNION; it is now read whole and wrapped as <c>SELECT * FROM</c> the
    /// compound, so every place that holds a subquery's <see cref="SelectNode"/> can hold it. A WITH clause there
    /// (<c>FROM (WITH c AS (…) SELECT … FROM c)</c>) is wrapped the same way, through <c>FromNode.WithSubquery</c>.
    /// </summary>
    private SelectNode ParseSubquerySelect()
    {
        if (PeekKeyword()?.ToUpperInvariant() == "WITH")
        {
            var with = (WithNode)ParseWithCte();
            if (with.OuterQuery is not (SelectNode or SetOperationNode))
            {
                RecordError("Expected a SELECT after the WITH clause of a subquery");
            }

            return new SelectNode
            {
                Position = with.Position,
                Columns = [new ColumnNode { Name = "*", IsWildcard = true }],
                From = new FromNode { Position = with.Position, WithSubquery = with },
            };
        }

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

    /// <summary>Whether <paramref name="keyword"/> starts a query a subquery's parentheses may hold: SELECT or WITH.</summary>
    /// <param name="keyword">The keyword the parser is positioned on.</param>
    private static bool IsSubqueryStartKeyword(string? keyword) =>
        keyword is not null &&
        (keyword.Equals("SELECT", StringComparison.OrdinalIgnoreCase) || keyword.Equals("WITH", StringComparison.OrdinalIgnoreCase));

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

            // WINDOW w AS (…), …: the windows OVER w names.
            if (MatchKeyword("WINDOW"))
                node.Windows = ParseWindowClause();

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

                // Parse LIMIT/OFFSET or standard OFFSET … ROWS / FETCH FIRST|NEXT … clause
                ParsePaging(out var limit, out var offset, out var withTies, out var limitPercent);
                node.Limit = limit;
                node.Offset = offset;
                node.WithTies = withTies;
                node.LimitPercent = limitPercent;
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

    /// <summary>Parses the optional <c>FILTER (WHERE …)</c> and <c>WITHIN GROUP (ORDER BY …)</c> suffixes of an aggregate.</summary>
    /// <param name="column">The aggregate column being parsed.</param>
    private void ParseAggregateFilterAndWithinGroup(ColumnNode column)
    {
        if (MatchKeyword("FILTER"))
        {
            if (!MatchToken("(") || !MatchKeyword("WHERE"))
            {
                RecordError("Expected (WHERE after FILTER");
            }
            else
            {
                column.AggregateFilter = ParseExpression();
                if (!MatchToken(")"))
                {
                    RecordError("Expected ) after FILTER clause");
                }
            }
        }

        if (!MatchKeyword("WITHIN"))
        {
            return;
        }

        if (!MatchKeyword("GROUP") || !MatchToken("(") || !MatchKeyword("ORDER") || !MatchKeyword("BY"))
        {
            RecordError("Expected WITHIN GROUP (ORDER BY …)");
            return;
        }

        column.AggregateOrderBy = ParseOrderBy().Items;
        if (!MatchToken(")"))
        {
            RecordError("Expected ) after WITHIN GROUP");
        }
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
        int itemStart = _position;

        try
        {
            // Check for wildcard
            if (MatchToken("*"))
            {
                column.IsWildcard = true;
                return column;
            }

            // A window function (ROW_NUMBER() OVER (…), SUM(x) OVER w, id * 10 + RANK() OVER (…)) is an expression item.
            // It was read by a branch of its own that kept the function's name and window and nothing evaluated them,
            // so the item answered the plain column, or nothing, and an aggregate with OVER was refused.
            if (ItemHasWindowCall() && TryParseExpressionItem(column))
            {
                return column;
            }

            // A CASE item, or an aggregate over an expression (SUM(CASE WHEN … END), COUNT(id + 1)), is an expression
            // item too: the item paths below read one operand or a column argument only (see TryParseLeadingExpressionItem).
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
                column.Name = _sql[itemStart.._position].Trim();
                column.SourceText = column.Name;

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
                column.Name = _sql[itemStart.._position].Trim();
                column.SourceText = column.Name;

                if (MatchKeyword("AS"))
                    column.Alias = ConsumeIdentifier();

                return column;
            }

            // Check for aggregate function
            var funcMatch = Regex.Match(
                _sql.Substring(_position),
                @"^\s*(COUNT|SUM|AVG|MIN|MAX|STDDEV|STDDEV_SAMP|STDDEV_POP|VAR|VARIANCE|VAR_SAMP|VAR_POP|MEDIAN|PERCENTILE|MODE|CORR|CORRELATION|COVAR|COVARIANCE|COVAR_SAMP|COVAR_POP|GROUP_CONCAT|STRING_AGG|LISTAGG|JSON_GROUP_ARRAY|JSON_GROUP_OBJECT|TOTAL)\s*\(",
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
                    if (column.AggregateFunction == "JSON_GROUP_OBJECT")
                    {
                        // json_group_object(name, value) takes a second column reference where the other aggregates
                        // take a literal separator or percentile.
                        var valueAlias = ConsumeIdentifier();
                        if (valueAlias != null && MatchToken("."))
                        {
                            column.AggregateSecondTableAlias = valueAlias;
                            column.AggregateSecondColumn = ConsumeIdentifier();
                        }
                        else
                        {
                            column.AggregateSecondColumn = valueAlias;
                        }

                        if (string.IsNullOrEmpty(column.AggregateSecondColumn))
                        {
                            RecordError("Expected a column argument for the aggregate function");
                        }
                    }
                    else
                    {
                        // The second argument is a number for the percentile / bucket aggregates and a string for the
                        // string aggregates: `group_concat(label, ', ')` (issue #685 row 5) used to be reported as a
                        // parse error, so the whole statement was refused once parsing became strict.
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
                }

                // SQLite 3.44 allows an ORDER BY inside the aggregate's own parentheses:
                // `group_concat(label, ', ' ORDER BY id DESC)` (issue #949). The group's rows are sorted by these keys
                // before the aggregate reads them, the same rows `WITHIN GROUP (ORDER BY …)` sorts.
                if (MatchKeyword("ORDER"))
                {
                    if (!AllowsInAggregateOrderBy(column.AggregateFunction) || !MatchKeyword("BY"))
                    {
                        RecordError("Expected BY after ORDER in the aggregate");
                    }
                    else
                    {
                        column.AggregateOrderBy = ParseOrderBy().Items;
                    }
                }

                if (!MatchToken(")"))
                    RecordError("Expected ) after aggregate function");

                ParseAggregateFilterAndWithinGroup(column);
                column.SourceText = _sql[itemStart.._position].Trim();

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

            // ANSI SQL typed literal select item: DATE '…', TIME '…', TIMESTAMP '…', N'…', X'…' and INTERVAL 'n' UNIT.
            var typedLiteralItem = Regex.Match(
                remaining,
                @"^\s*(?:(?:N|X|DATE|TIME|TIMESTAMP)\s*'(?:[^']|'')*'|INTERVAL\s*'(?:[^']|'')*'\s+(?:YEAR|MONTH|DAY|HOUR|MINUTE|SECOND)S?\b)",
                RegexOptions.IgnoreCase,
                TimeSpan.FromSeconds(1));
            if (typedLiteralItem.Success)
            {
                var typedLiteral = ParseLiteral();
                if (typedLiteral is not null)
                {
                    column.Expression = typedLiteral;
                    column.Name = typedLiteralItem.Value.Trim();

                    if (MatchKeyword("AS"))
                    {
                        column.Alias = ConsumeIdentifier();
                    }

                    return column;
                }
            }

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

            // ANSI SQL UNIQUE (subquery) select item: a predicate, not a scalar function.
            if (Regex.IsMatch(
                    remaining,
                    @"^\s*UNIQUE\s*\(\s*(?:SELECT|WITH)\b",
                    RegexOptions.IgnoreCase,
                    TimeSpan.FromSeconds(1)))
            {
                column.Expression = ParsePrimaryExpression();
                column.Name = "UNIQUE";
                if (MatchKeyword("AS"))
                {
                    column.Alias = ConsumeIdentifier();
                }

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
                column.Name = _sql[itemStart.._position].Trim();
                column.SourceText = column.Name;

                if (MatchKeyword("AS"))
                    column.Alias = ConsumeIdentifier();

                return column;
            }

            bool doubleQuoted = remaining.TrimStart().StartsWith('"');
            var identifier = ConsumeIdentifier();
            if (identifier is null)
                return null;

            if (MatchToken("."))
            {
                column.TableAlias = identifier;

                // `t.*`: every column of one source. The star is no identifier, so it was left unread and the statement
                // refused as trailing content (`SELECT v.* FROM v`, a view or subquery whose list is `t.*, u.c`).
                if (MatchToken("*"))
                {
                    column.Name = "*";
                    column.IsWildcard = true;
                    return column;
                }

                column.Name = ConsumeIdentifier() ?? "";

                if (column.Name == "*")
                    column.IsWildcard = true;
            }
            else
            {
                column.Name = identifier;
                column.IsDoubleQuoted = doubleQuoted;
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
        @"^\s*(?:COUNT|SUM|AVG|MIN|MAX|TOTAL|GROUP_CONCAT|STRING_AGG|JSON_GROUP_ARRAY|JSON_GROUP_OBJECT)\s*\(",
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

    /// <summary>The character before <paramref name="index"/>, skipping white space, or <c>'\0'</c> at the start.</summary>
    private char PreviousNonSpace(int index)
    {
        for (int i = index - 1; i >= 0; i--)
        {
            if (!char.IsWhiteSpace(_sql[i]))
            {
                return _sql[i];
            }
        }

        return '\0';
    }

    private bool ItemHasOperator()
    {
        int depth = 0;
        bool atStart = true;
        int i = _position;
        while (i < _sql.Length)
        {
            char c = _sql[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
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
                i++;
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

                    // ANSI SQL x SIMILAR TO pattern: a word operator the character scan below does not see.
                    if (IsWord(rest, "SIMILAR") && IsWord(_sql.AsSpan(i + 7).TrimStart(), "TO"))
                    {
                        return true;
                    }

                    // A word operator after the first operand: `name LIKE 't%'`, `a IS NULL`, `a BETWEEN 1 AND 2`. The item
                    // was read as the bare column and the rest refused as trailing content.
                    if (!atStart && IsWordOperator(rest))
                    {
                        return true;
                    }
                }
                else if (c == '*' && PreviousNonSpace(i) == '.')
                {
                    // `t.*` names a source's columns; the star is not a multiplication.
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
            i++;
        }

        return false;

        static bool IsWord(ReadOnlySpan<char> text, string word)
            => text.StartsWith(word, StringComparison.OrdinalIgnoreCase) &&
               (text.Length == word.Length || !(char.IsLetterOrDigit(text[word.Length]) || text[word.Length] == '_'));

        static bool IsWordOperator(ReadOnlySpan<char> text)
            => IsWord(text, "LIKE") || IsWord(text, "GLOB") || IsWord(text, "REGEXP") || IsWord(text, "BETWEEN") ||
               IsWord(text, "IN") || IsWord(text, "IS") || IsWord(text, "AND") || IsWord(text, "OR") || IsWord(text, "NOT");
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
        column.SourceText = column.Name;
        if (MatchKeyword("AS"))
        {
            column.Alias = ConsumeIdentifier();
        }

        return true;
    }

    private FromNode ParseFrom()
    {
        var node = ParseTableReference(expectTableAfterFrom: true);

        try
        {
            // Parse JOINs and comma joins: `FROM a, b` is a join without a condition, as in SQLite. Every join stays a
            // direct child of this FROM node, in FROM order; parsing each joined table through ParseFrom nested the
            // second join under the first, and the executor did not run it.
            while (true)
            {
                if (!ParseFromJoin(node))
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            RecordError($"Error parsing FROM: {ex.Message}");
        }

        return node;
    }

    /// <summary>
    /// Parses the next join or comma join of a FROM clause and adds it to <paramref name="node"/>; false when no join
    /// starts at the current position.
    /// </summary>
    /// <param name="node">The FROM clause being built.</param>
    /// <returns><see langword="true"/> when a join was added.</returns>
    private bool ParseFromJoin(FromNode node)
    {
        if (MatchToken(","))
        {
            AddCommaJoin(node);
            return true;
        }

        return ParseKeywordJoin(node);
    }

    /// <summary>Adds the comma join <c>, table [alias]</c> to <paramref name="node"/>: a join without a condition.</summary>
    /// <param name="node">The FROM clause being built.</param>
    private void AddCommaJoin(FromNode node)
    {
        var comma = new JoinNode { Position = _position, Type = JoinNode.JoinType.Cross };
        comma.Table = ParseTableReference();
        node.Joins.Add(comma);
    }

    /// <summary>Adds the keyword join at the current position to <paramref name="node"/>; false when no join starts there.</summary>
    /// <param name="node">The FROM clause being built.</param>
    /// <returns><see langword="true"/> when a join was added.</returns>
    private bool ParseKeywordJoin(FromNode node)
    {
        bool isNatural = MatchKeyword("NATURAL");
        var joinType = ParseJoinType();
        if (joinType is null)
        {
            if (isNatural)
                RecordError("Expected JOIN after NATURAL");
            return false;
        }

        var join = ParseJoin(joinType.Value, isNatural);
        if (join is not null)
            node.Joins.Add(join);
        return true;
    }

    /// <summary>
    /// Parses one table reference of a FROM clause: a table name or a derived table (a subquery in parentheses), with
    /// its optional alias. The joins that follow are read by <see cref="ParseFrom"/> itself.
    /// </summary>
    /// <param name="expectTableAfterFrom">Whether the missing-name error uses the wording for the first source after FROM.</param>
    private FromNode ParseTableReference(bool expectTableAfterFrom = false)
    {
        var node = new FromNode { Position = _position };

        try
        {
            ParseTableSource(node, expectTableAfterFrom);
            ParseTableAlias(node);
        }
        catch (Exception ex)
        {
            RecordError($"Error parsing FROM: {ex.Message}");
        }

        return node;
    }

    /// <summary>Parses the table name or derived table of a table reference into <paramref name="node"/>.</summary>
    /// <param name="node">The source being built.</param>
    /// <param name="expectTableAfterFrom">Whether the missing-name error uses the wording for the first source after FROM.</param>
    private void ParseTableSource(FromNode node, bool expectTableAfterFrom)
    {
        // Issue #956: SQLite's table-valued JSON functions are FROM sources of their own, with arguments that are
        // expressions rather than a name: json_each(doc), json_tree(doc, '$.items'), json_each(t.tags).
        if (TryParseJsonTableFunction(node))
        {
            return;
        }

        if (MatchToken("("))
        {
            if (PeekKeyword()?.ToUpperInvariant() == "VALUES")
            {
                node.ValuesSubquery = ParseValuesNode();
            }
            else
            {
                node.Subquery = ParseSubquerySelect();
            }

            if (!MatchToken(")"))
                RecordError("Expected ) after subquery");
            return;
        }

        var tableName = ConsumeTableName();
        if (tableName is null)
        {
            RecordError(expectTableAfterFrom ? "Expected table name after FROM" : "Expected table name in JOIN");
            node.TableName = "";
        }
        else
        {
            node.TableName = tableName;
        }
    }

    /// <summary>
    /// Parses a table-valued JSON function as a FROM source: SQLite's <c>json_each(document[, path])</c> and
    /// <c>json_tree(document[, path])</c> (issue #956) and SQL Server's <c>OPENJSON(document[, path]) [WITH ( … )]</c>
    /// (issue #1029), whose <c>WITH</c> clause declares the columns the rows project. The arguments are expressions: a
    /// literal, a parameter, or a column of another source, which the executor evaluates for each row. Only the T-SQL
    /// profile answers <c>OPENJSON</c> — the executor refuses it elsewhere — so the parse is dialect-neutral here.
    /// </summary>
    /// <param name="node">The source being built.</param>
    /// <returns><see langword="true"/> when the source is one of the functions.</returns>
    private bool TryParseJsonTableFunction(FromNode node)
    {
        int saved = _position;
        var name = ConsumeIdentifier();
        bool openJson = TsqlOpenJson.IsTableFunction(name);
        bool jsonTable = JsonAnsiTableFunctions.IsTableFunction(name);
        if ((!openJson && !jsonTable && !JsonTableFunctions.IsTableFunction(name)) || !MatchToken("("))
        {
            _position = saved;
            return false;
        }

        node.JsonTableFunction = name;
        node.TableName = name!;
        if (!MatchToken(")"))
        {
            do
            {
                node.JsonTableArguments.Add(ParseExpression());
            }
            while (MatchToken(","));

            if (jsonTable)
            {
                // Issue #958: the ANSI row source declares its columns inside the call, after the path.
                ParseJsonTableColumns(node);
            }

            if (!MatchToken(")"))
            {
                RecordError("Expected ) after the arguments of the table-valued function");
            }
        }

        if (openJson)
        {
            ParseOpenJsonColumns(node);
        }

        return true;
    }

    /// <summary>
    /// Parses the <c>COLUMNS ( … ) [EMPTY|ERROR ON ERROR]</c> part of an ANSI <c>JSON_TABLE</c> source (issue #958):
    /// <c>name type PATH '…'</c> value columns, <c>name FOR ORDINALITY</c>, <c>name [type] EXISTS PATH '…'</c> columns
    /// and <c>NESTED PATH '…' COLUMNS ( … )</c> clauses, in declaration order.
    /// </summary>
    /// <param name="node">The source being built.</param>
    private void ParseJsonTableColumns(FromNode node)
    {
        ReadJsonTableOnError(node);
        if (!MatchKeyword("COLUMNS") || !MatchToken("("))
        {
            RecordError("Expected COLUMNS ( after the path of JSON_TABLE");
            return;
        }

        do
        {
            var column = ParseJsonTableColumn();
            if (column is null)
            {
                break;
            }

            node.JsonTableColumns.Add(column);
        }
        while (MatchToken(","));

        if (!MatchToken(")"))
        {
            RecordError("Expected ) after the column list of JSON_TABLE");
        }

        ReadJsonTableOnError(node);
    }

    /// <summary>
    /// Reads the optional <c>EMPTY ON ERROR</c> / <c>ERROR ON ERROR</c> clause of a <c>JSON_TABLE</c> source
    /// (issue #958); the standard's default is <c>EMPTY ON ERROR</c>.
    /// </summary>
    /// <param name="node">The source being built.</param>
    private void ReadJsonTableOnError(FromNode node)
    {
        int saved = _position;
        if (MatchKeyword("EMPTY") && MatchKeyword("ON") && MatchKeyword("ERROR"))
        {
            node.JsonTableOnError = JsonAnsiFunctions.ClauseEmpty;
            return;
        }

        _position = saved;
        if (MatchKeyword("ERROR") && MatchKeyword("ON") && MatchKeyword("ERROR"))
        {
            node.JsonTableOnError = JsonAnsiFunctions.ClauseError;
            return;
        }

        _position = saved;
    }

    /// <summary>
    /// Parses one column of a <c>JSON_TABLE</c> clause (issue #958): a <c>NESTED PATH '…' COLUMNS ( … )</c> clause, a
    /// <c>FOR ORDINALITY</c> counter, an <c>EXISTS PATH '…'</c> predicate column or a <c>name type PATH '…'</c> value
    /// column.
    /// </summary>
    /// <returns>The column, or <see langword="null"/> when no name was found.</returns>
    private JsonTableColumnNode? ParseJsonTableColumn()
    {
        if (MatchKeyword("NESTED"))
        {
            var nested = new JsonTableColumnNode
            {
                Kind = JsonTableColumnNode.JsonTableColumnKind.Nested,
            };
            if (!MatchKeyword("PATH"))
            {
                RecordError("Expected PATH after NESTED in JSON_TABLE");
                return nested;
            }

            nested.Path = ReadJsonTablePathText();
            if (!MatchKeyword("COLUMNS") || !MatchToken("("))
            {
                RecordError("Expected COLUMNS ( after a JSON_TABLE NESTED PATH");
                return nested;
            }

            do
            {
                var inner = ParseJsonTableColumn();
                if (inner is null)
                {
                    break;
                }

                nested.Columns.Add(inner);
            }
            while (MatchToken(","));

            if (!MatchToken(")"))
            {
                RecordError("Expected ) after the column list of a NESTED PATH");
            }

            return nested;
        }

        string? name = ConsumeIdentifier();
        if (name is null)
        {
            RecordError("Expected a column name in the JSON_TABLE column list");
            return null;
        }

        var column = new JsonTableColumnNode { Name = name, Kind = JsonTableColumnNode.JsonTableColumnKind.Path };
        if (MatchKeyword("FOR"))
        {
            if (MatchKeyword("ORDINALITY"))
            {
                column.Kind = JsonTableColumnNode.JsonTableColumnKind.Ordinality;
                return column;
            }

            RecordError("Expected ORDINALITY after FOR in JSON_TABLE");
            return column;
        }

        if (!MatchKeyword("EXISTS"))
        {
            column.TypeName = ConsumeJsonTableType();
            if (!MatchKeyword("EXISTS"))
            {
                if (!MatchKeyword("PATH"))
                {
                    RecordError($"Expected PATH for the JSON_TABLE column '{name}'");
                    return column;
                }

                column.Path = ReadJsonTablePathText();
                return column;
            }
        }

        column.Kind = JsonTableColumnNode.JsonTableColumnKind.Exists;
        MatchKeyword("PATH");
        column.Path = ReadJsonTablePathText();
        return column;
    }

    /// <summary>
    /// Reads the data type of a <c>JSON_TABLE</c> column (issue #958): a type name, an optional two-word form
    /// (<c>DOUBLE PRECISION</c>, <c>CHARACTER VARYING</c>) and an optional length, precision or scale.
    /// </summary>
    /// <returns>The type as written, trimmed; empty when there is none.</returns>
    private string ConsumeJsonTableType()
    {
        var match = Regex.Match(
            _sql[_position..],
            @"^\s*(?:[A-Za-z_]\w*(?:\s+(?:PRECISION|VARYING|OBJECT))?(?:\s*\([^)]*\))?)",
            RegexOptions.IgnoreCase,
            TimeSpan.FromSeconds(1));
        if (!match.Success)
        {
            return string.Empty;
        }

        _position += match.Length;
        return match.Value.Trim();
    }

    /// <summary>Reads the path string literal of a <c>JSON_TABLE</c> column (issue #958).</summary>
    /// <returns>The path text, unescaped.</returns>
    private string ReadJsonTablePathText()
    {
        var match = Regex.Match(
            _sql[_position..], @"^\s*'((?:[^']|'')*)'", RegexOptions.None, TimeSpan.FromSeconds(1));
        if (!match.Success)
        {
            RecordError("Expected a path string literal in JSON_TABLE");
            return string.Empty;
        }

        _position += match.Length;
        return match.Groups[1].Value.Replace("''", "'", StringComparison.Ordinal);
    }

    /// <summary>
    /// Parses the optional <c>WITH ( col type [ '$.path' ] [ AS JSON ], … )</c> clause of an <c>OPENJSON</c> source
    /// (issue #1029). SQL Server writes the path as a bare string literal after the type; the <c>PATH</c> word its
    /// grammar documents is accepted here too.
    /// </summary>
    /// <param name="node">The source being built.</param>
    private void ParseOpenJsonColumns(FromNode node)
    {
        int saved = _position;
        if (!MatchKeyword("WITH") || !MatchToken("("))
        {
            _position = saved;
            return;
        }

        do
        {
            var column = ParseOpenJsonColumn();
            if (column is null)
            {
                break;
            }

            node.OpenJsonColumns.Add(column);
        }
        while (MatchToken(","));

        if (!MatchToken(")"))
        {
            RecordError("Expected ) after the column list of OPENJSON");
        }
    }

    /// <summary>Parses one <c>col type [ '$.path' ] [ AS JSON ]</c> column definition of an <c>OPENJSON</c> clause.</summary>
    /// <returns>The column, or <see langword="null"/> when the definition could not be read.</returns>
    private OpenJsonColumnNode? ParseOpenJsonColumn()
    {
        string? name = ConsumeIdentifier();
        if (name is null)
        {
            RecordError("Expected a column name in the OPENJSON column list");
            return null;
        }

        string type = ConsumeOpenJsonType();
        if (type.Length == 0)
        {
            RecordError($"Expected a type for the OPENJSON column '{name}'");
            return null;
        }

        var column = new OpenJsonColumnNode { Name = name, TypeName = type };
        bool pathWord = MatchKeyword("PATH");
        column.Path = ConsumeOpenJsonPath();
        if (pathWord && column.Path is null)
        {
            RecordError($"Expected a JSON path after PATH for the OPENJSON column '{name}'");
            return null;
        }

        if (MatchKeyword("AS"))
        {
            if (!MatchKeyword("JSON"))
            {
                RecordError($"Expected JSON after AS for the OPENJSON column '{name}'");
                return null;
            }

            column.AsJson = true;
        }

        return column;
    }

    /// <summary>
    /// Parses the type of an <c>OPENJSON</c> column: a type name and its optional argument list
    /// (<c>nvarchar(50)</c>, <c>nvarchar(max)</c>, <c>decimal(10, 2)</c>).
    /// </summary>
    /// <returns>The type as written, or an empty string when there is none.</returns>
    private string ConsumeOpenJsonType()
    {
        string? type = ConsumeIdentifier();
        if (type is null)
        {
            return string.Empty;
        }

        int saved = _position;
        if (!MatchToken("("))
        {
            return type;
        }

        var arguments = new List<string>();
        do
        {
            string? argument = ConsumeIdentifier();
            if (argument is null)
            {
                _position = saved;
                return type;
            }

            arguments.Add(argument);
        }
        while (MatchToken(","));

        if (!MatchToken(")"))
        {
            _position = saved;
            return type;
        }

        return $"{type}({string.Join(", ", arguments)})";
    }

    /// <summary>Parses the JSON path of an <c>OPENJSON</c> column: a string literal, in either quoting.</summary>
    /// <returns>The path text, or <see langword="null"/> when no string literal follows.</returns>
    private string? ConsumeOpenJsonPath()
    {
        var match = Regex.Match(
            _sql.Substring(_position),
            @"^\s*N?'((?:[^']|'')*)'",
            RegexOptions.IgnoreCase,
            TimeSpan.FromSeconds(1));
        if (!match.Success)
        {
            return null;
        }

        _position += match.Length;
        return match.Groups[1].Value.Replace("''", "'", StringComparison.Ordinal);
    }

    /// <summary>Parses the optional alias of a table reference (<c>AS name</c> or a bare word that is not a clause keyword).</summary>
    /// <param name="node">The source being built.</param>
    private void ParseTableAlias(FromNode node)
    {
        if (MatchKeyword("AS"))
        {
            node.Alias = ConsumeIdentifier();
        }
        else
        {
            // Implicit alias
            var nextKeyword = PeekKeyword();
            if (nextKeyword is not null && !IsReservedKeyword(nextKeyword))
                node.Alias = ConsumeIdentifier();
        }

        // Optional derived-table column alias list: AS t(x, y).
        if (!MatchToken("("))
        {
            return;
        }

        do
        {
            var column = ConsumeIdentifier();
            if (column is null)
            {
                RecordError("Expected a column name in the table alias list");
                break;
            }

            node.ColumnAliases.Add(column);
        }
        while (MatchToken(","));

        if (!MatchToken(")"))
        {
            RecordError("Expected ) after the table alias list");
        }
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

    private JoinNode? ParseJoin(JoinNode.JoinType joinType, bool isNatural = false)
    {
        var node = new JoinNode { Position = _position, Type = joinType, IsNatural = isNatural };

        try
        {
            if (MatchKeyword("LATERAL"))
            {
                node.IsLateral = true;
            }

            node.Table = ParseTableReference();

            if (isNatural)
            {
                // SQLite: "a NATURAL join may not have an ON or USING clause".
                var next = PeekKeyword();
                if (next is not null &&
                    (next.Equals("ON", StringComparison.OrdinalIgnoreCase) || next.Equals("USING", StringComparison.OrdinalIgnoreCase)))
                {
                    RecordError("a NATURAL join may not have an ON or USING clause");
                }
            }
            else if (MatchKeyword("ON"))
            {
                // SQLite accepts CROSS JOIN … ON as an inner join on that condition.
                node.OnCondition = ParseExpression();
            }
            else if (MatchKeyword("USING"))
            {
                node.UsingColumns = ParseJoinUsingColumns();
            }
        }
        catch (Exception ex)
        {
            RecordError($"Error parsing JOIN: {ex.Message}");
        }

        return node;
    }

    /// <summary>
    /// Parses the column list of a USING clause, after the USING keyword: <c>USING (col, …)</c>. Each column is matched
    /// for equality between the two sides of the join by <see cref="JoinColumns"/>.
    /// </summary>
    private List<string> ParseJoinUsingColumns()
    {
        List<string> columns = [];
        try
        {
            if (!MatchToken("("))
            {
                RecordError("Expected ( after USING");
                return columns;
            }

            do
            {
                var column = ConsumeIdentifier();
                if (column is null)
                {
                    RecordError("Expected a column name in USING");
                    break;
                }

                columns.Add(column);
            }
            while (MatchToken(","));

            if (!MatchToken(")"))
                RecordError("Expected ) after USING column list");
        }
        catch (Exception ex)
        {
            RecordError($"Error parsing USING: {ex.Message}");
        }

        return columns;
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
            var termKeys = new List<string>();
            var sets = new List<List<int>> { new() };
            bool hasGroupingSets = false;

            do
            {
                // ROLLUP(…), CUBE(…) and GROUPING SETS (…) produce one result set per grouping set; a plain term is
                // grouped in every set.
                var construct = MatchGroupingConstruct();
                if (construct is not null)
                {
                    hasGroupingSets = true;
                    sets = CombineGroupingSets(sets, ParseGroupingConstructOptions(node, termKeys, construct));
                    continue;
                }

                int index = ParseGroupingTerm((column, expression) => AddGroupingTerm(node, termKeys, column, expression));
                foreach (var set in sets)
                {
                    set.Add(index);
                }
            } while (MatchToken(","));

            if (hasGroupingSets)
            {
                node.GroupingSets = sets;
            }
        }
        catch (Exception ex)
        {
            RecordError($"Error parsing GROUP BY: {ex.Message}");
        }

        return node;
    }

    /// <summary>Consumes a leading <c>ROLLUP(</c>, <c>CUBE(</c> or <c>GROUPING SETS (</c> and returns its keyword.</summary>
    private string? MatchGroupingConstruct()
    {
        var construct = Regex.Match(
            _sql.Substring(_position),
            @"^\s*(ROLLUP|CUBE|GROUPING\s+SETS)\s*\(",
            RegexOptions.IgnoreCase,
            TimeSpan.FromSeconds(1));
        if (!construct.Success)
        {
            return null;
        }

        _position += construct.Length;
        return construct.Groups[1].Value;
    }

    /// <summary>Reads the terms and options of one <c>ROLLUP</c>, <c>CUBE</c> or <c>GROUPING SETS</c> construct.</summary>
    private List<List<int>> ParseGroupingConstructOptions(GroupByNode node, List<string> termKeys, string construct)
    {
        if (construct.StartsWith("GROUPING", StringComparison.OrdinalIgnoreCase))
        {
            var options = ParseGroupingSetList((column, expression) => AddGroupingTerm(node, termKeys, column, expression));
            if (!MatchToken(")"))
            {
                throw new FormatException("Expected ')' after GROUPING SETS.");
            }

            return options;
        }

        var members = ParseGroupingMemberList((column, expression) => AddGroupingTerm(node, termKeys, column, expression));
        return construct.StartsWith("ROLLUP", StringComparison.OrdinalIgnoreCase)
            ? RollupGroupingSets(members)
            : CubeGroupingSets(members);
    }

    /// <summary>Adds a base GROUP BY term once and returns its index.</summary>
    private static int AddGroupingTerm(GroupByNode node, List<string> termKeys, ColumnReferenceNode column, ExpressionNode? expression)
    {
        var key = expression is not null
            ? "expr:" + column.ColumnName
            : "col:" + (column.TableAlias ?? "") + "." + column.ColumnName;
        int existing = termKeys.FindIndex(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0)
        {
            return existing;
        }

        node.Columns.Add(column);
        node.Expressions.Add(expression);
        termKeys.Add(key);
        return node.Columns.Count - 1;
    }

    /// <summary>Reads one GROUP BY term and returns its base-term index through <paramref name="addTerm"/>.</summary>
    private int ParseGroupingTerm(Func<ColumnReferenceNode, ExpressionNode?, int> addTerm)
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
            return addTerm(new ColumnReferenceNode { ColumnName = _sql[termStart.._position].Trim() }, expression);
        }

        return addTerm(new ColumnReferenceNode { TableAlias = qualified ? tableAlias : null, ColumnName = columnName }, null);
    }

    /// <summary>Reads the comma-separated terms of a <c>ROLLUP(…)</c> or <c>CUBE(…)</c> list, after its opening parenthesis.</summary>
    private List<int> ParseGroupingMemberList(Func<ColumnReferenceNode, ExpressionNode?, int> addTerm)
    {
        var members = new List<int>();
        if (MatchToken(")"))
        {
            return members;
        }

        do
        {
            members.Add(ParseGroupingTerm(addTerm));
        } while (MatchToken(","));

        if (!MatchToken(")"))
        {
            throw new FormatException("Expected ')' after grouping columns.");
        }

        return members;
    }

    /// <summary>
    /// Reads <c>GROUPING SETS ( (…), (…) )</c> after its opening parenthesis: each parenthesised list is one grouping
    /// set, and an empty <c>()</c> is the grand total.
    /// </summary>
    private List<List<int>> ParseGroupingSetList(Func<ColumnReferenceNode, ExpressionNode?, int> addTerm)
    {
        var options = new List<List<int>>();
        do
        {
            if (!MatchToken("("))
            {
                throw new FormatException("Expected '(' in GROUPING SETS.");
            }

            var members = new List<int>();
            if (!MatchToken(")"))
            {
                do
                {
                    members.Add(ParseGroupingTerm(addTerm));
                } while (MatchToken(","));

                if (!MatchToken(")"))
                {
                    throw new FormatException("Expected ')' in GROUPING SETS.");
                }
            }

            options.Add(members);
        } while (MatchToken(","));

        return options;
    }

    /// <summary>The grouping sets of <c>ROLLUP(a, b)</c>: (a, b), (a), ().</summary>
    private static List<List<int>> RollupGroupingSets(List<int> members)
    {
        var options = new List<List<int>>();
        for (int count = members.Count; count >= 0; count--)
        {
            options.Add([.. members.Take(count)]);
        }

        return options;
    }

    /// <summary>The grouping sets of <c>CUBE(a, b)</c>: every subset of its terms.</summary>
    private static List<List<int>> CubeGroupingSets(List<int> members)
    {
        var options = new List<List<int>> { new() };
        foreach (int member in members)
        {
            var expanded = new List<List<int>>(options.Count * 2);
            foreach (var option in options)
            {
                expanded.Add([.. option, member]);
                expanded.Add([.. option]);
            }

            options = expanded;
        }

        return options;
    }

    /// <summary>The cross product of the sets built so far and the options of the next grouping construct.</summary>
    private static List<List<int>> CombineGroupingSets(List<List<int>> current, List<List<int>> options)
    {
        var combined = new List<List<int>>(current.Count * options.Count);
        foreach (var set in current)
        {
            foreach (var option in options)
            {
                combined.Add([.. set, .. option]);
            }
        }

        return combined;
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
        int i = start;
        while (i < _sql.Length)
        {
            char c = _sql[i];
            if (c is '\'' or '"' or '`' or '[')
            {
                char close = c == '[' ? ']' : c;
                int closeIndex = _sql.IndexOf(close, i + 1);
                i = closeIndex < 0 ? _sql.Length : closeIndex + 1;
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
                     Regex.IsMatch(_sql[(i + 1)..], @"^(LIMIT|OFFSET|FETCH|UNION|INTERSECT|EXCEPT)\b", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)))
            {
                return i;
            }

            i++;
        }

        return _sql.Length;
    }

    /// <summary>Parses the optional <c>NULLS FIRST|LAST</c> suffix of an ORDER BY item.</summary>
    /// <param name="item">The item being parsed.</param>
    private void ParseOrderNulls(OrderByItem item)
    {
        if (!MatchKeyword("NULLS"))
        {
            return;
        }

        if (MatchKeyword("FIRST"))
        {
            item.NullsFirst = true;
        }
        else if (MatchKeyword("LAST"))
        {
            item.NullsFirst = false;
        }
        else
        {
            RecordError("Expected FIRST or LAST after NULLS");
        }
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
                    ParseOrderNulls(item);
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
                    ParseOrderNulls(item);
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
