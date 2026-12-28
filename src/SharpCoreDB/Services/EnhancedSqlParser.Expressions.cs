// <copyright file="EnhancedSqlParser.Expressions.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

/// <summary>
/// Expression, literal, and operator parsing methods for EnhancedSqlParser.
/// Handles complex expressions, literals, operators, function calls, IN clauses, and subqueries.
/// ✅ C# 15: is patterns, collection expressions.
/// </summary>
public partial class EnhancedSqlParser
{
    private const string ExpectedCloseAfterFunctionArguments = "Expected ) after function arguments";

    private ExpressionNode ParseExpression()
    {
        return ParseOrExpression();
    }

    private ExpressionNode ParseOrExpression()
    {
        var left = ParseAndExpression();

        while (MatchKeyword("OR"))
        {
            var right = ParseAndExpression();
            left = new BinaryExpressionNode
            {
                Position = _position,
                Left = left,
                Operator = "OR",
                Right = right
            };
        }

        return left;
    }

    private ExpressionNode ParseAndExpression()
    {
        var left = ParseNotExpression();

        while (MatchKeyword("AND"))
        {
            var right = ParseNotExpression();
            left = new BinaryExpressionNode
            {
                Position = _position,
                Left = left,
                Operator = "AND",
                Right = right
            };
        }

        return left;
    }

    /// <summary>
    /// Parses a unary <c>NOT</c> above a comparison and below <c>AND</c>, which is SQL's precedence: in
    /// <c>NOT a = 1 AND b = 2</c> the <c>NOT</c> applies to <c>a = 1</c> only.
    /// <para>
    /// Issue #685 row 2: <c>WHERE NOT EXISTS (…)</c> used to stop the parser at <c>NOT</c> — it read that token as a
    /// column reference — and the statement ran with the whole clause dropped.
    /// </para>
    /// </summary>
    /// <returns>The parsed expression.</returns>
    private ExpressionNode ParseNotExpression()
    {
        if (!MatchKeyword("NOT"))
        {
            return ParseComparisonExpression();
        }

        var operand = ParseComparisonExpression();
        return new BinaryExpressionNode
        {
            Position = _position,
            Operator = "NOT",
            Left = operand
        };
    }

    private ExpressionNode ParseComparisonExpression()
    {
        var left = ParseBitwiseExpression();

        // Check for IS NULL / IS NOT NULL / IS SOME / IS NONE
        if (MatchKeyword("IS"))
        {
            bool isNot = MatchKeyword("NOT");
            // ANSI SQL: x IS [NOT] DISTINCT FROM y — equality that never yields UNKNOWN.
            if (MatchKeyword("DISTINCT"))
            {
                if (!MatchKeyword("FROM"))
                {
                    RecordError("Expected FROM after IS DISTINCT");
                }

                return new BinaryExpressionNode
                {
                    Position = _position,
                    Left = left,
                    Operator = isNot ? "IS NOT DISTINCT FROM" : "IS DISTINCT FROM",
                    Right = ParseBitwiseExpression()
                };
            }

            // SQL:2016: x IS [NOT] JSON [VALUE|SCALAR|ARRAY|OBJECT] [WITH|WITHOUT UNIQUE KEYS].
            if (MatchKeyword("JSON"))
            {
                string predicate = isNot ? "IS NOT JSON" : "IS JSON";
                if (MatchKeyword("VALUE"))
                {
                    predicate += " VALUE";
                }
                else if (MatchKeyword("SCALAR"))
                {
                    predicate += " SCALAR";
                }
                else if (MatchKeyword("ARRAY"))
                {
                    predicate += " ARRAY";
                }
                else if (MatchKeyword("OBJECT"))
                {
                    predicate += " OBJECT";
                }

                if (MatchKeyword("WITH"))
                {
                    if (!MatchKeyword("UNIQUE") || !MatchKeyword("KEYS"))
                    {
                        RecordError("Expected UNIQUE KEYS after WITH");
                    }

                    predicate += " WITH UNIQUE KEYS";
                }
                else if (MatchKeyword("WITHOUT"))
                {
                    if (!MatchKeyword("UNIQUE") || !MatchKeyword("KEYS"))
                    {
                        RecordError("Expected UNIQUE KEYS after WITHOUT");
                    }

                    predicate += " WITHOUT UNIQUE KEYS";
                }

                return new BinaryExpressionNode { Position = _position, Left = left, Operator = predicate };
            }

            // SQL standard / SQLite: x IS [NOT] TRUE | FALSE | UNKNOWN — never UNKNOWN.
            if (MatchKeyword("TRUE"))
            {
                return new BinaryExpressionNode
                {
                    Position = _position,
                    Left = left,
                    Operator = isNot ? "IS NOT TRUE" : "IS TRUE",
                    Right = new LiteralNode { Position = _position, Value = true }
                };
            }

            if (MatchKeyword("FALSE"))
            {
                return new BinaryExpressionNode
                {
                    Position = _position,
                    Left = left,
                    Operator = isNot ? "IS NOT FALSE" : "IS FALSE",
                    Right = new LiteralNode { Position = _position, Value = false }
                };
            }

            if (MatchKeyword("UNKNOWN"))
            {
                return new BinaryExpressionNode
                {
                    Position = _position,
                    Left = left,
                    Operator = isNot ? "IS NOT UNKNOWN" : "IS UNKNOWN",
                    Right = new LiteralNode { Position = _position, Value = null }
                };
            }

            if (MatchKeyword("NULL"))
            {
                return new BinaryExpressionNode
                {
                    Position = _position,
                    Left = left,
                    Operator = isNot ? "IS NOT NULL" : "IS NULL",
                    Right = new LiteralNode { Position = _position, Value = null }
                };
            }

            if (MatchKeyword("SOME"))
            {
                return new BinaryExpressionNode
                {
                    Position = _position,
                    Left = left,
                    Operator = isNot ? "IS NOT SOME" : "IS SOME",
                    Right = new LiteralNode { Position = _position, Value = true }
                };
            }

            if (MatchKeyword("NONE"))
            {
                return new BinaryExpressionNode
                {
                    Position = _position,
                    Left = left,
                    Operator = isNot ? "IS NOT NONE" : "IS NONE",
                    Right = new LiteralNode { Position = _position, Value = true }
                };
            }

            // SQLite's general IS comparison (x IS y): equality that treats NULL as a value (NULL IS NULL is 1).
            // A non-keyword right operand (b IS X'FF') was not read at all and refused as trailing content.
            return new BinaryExpressionNode
            {
                Position = _position,
                Left = left,
                Operator = isNot ? "IS NOT" : "IS",
                Right = ParseBitwiseExpression()
            };
        }

        // Check for IN expression
        if (MatchKeyword("IN"))
        {
            return ParseInExpression(left);
        }

        if (MatchKeyword("BETWEEN"))
        {
            return ParseBetweenExpression(left, isNot: false, MatchKeyword("SYMMETRIC"));
        }

        // S1066 fix: merge nested if — save position to restore if NOT is not followed by IN
        var posBeforeNot = _position;
        if (MatchKeyword("NOT"))
        {
            if (MatchKeyword("IN"))
            {
                return ParseInExpression(left, isNot: true);
            }

            if (MatchKeyword("BETWEEN"))
            {
                return ParseBetweenExpression(left, isNot: true, MatchKeyword("SYMMETRIC"));
            }

            if (MatchKeyword("SIMILAR"))
            {
                if (!MatchKeyword("TO"))
                {
                    RecordError("Expected TO after SIMILAR");
                }

                return new BinaryExpressionNode
                {
                    Position = _position,
                    Left = left,
                    Operator = "NOT SIMILAR TO",
                    Right = ParseBitwiseExpression()
                };
            }

            // NOT was consumed but next token isn't IN — restore so ParseComparisonOperator can match "NOT GLOB" etc.
            _position = posBeforeNot;
        }

        // ANSI SQL: x SIMILAR TO pattern.
        if (MatchKeyword("SIMILAR"))
        {
            if (!MatchKeyword("TO"))
            {
                RecordError("Expected TO after SIMILAR");
            }

            return new BinaryExpressionNode
            {
                Position = _position,
                Left = left,
                Operator = "SIMILAR TO",
                Right = ParseBitwiseExpression()
            };
        }

        // Check for comparison operators
        var op = ParseComparisonOperator();
        if (op is not null)
        {
            // ANSI SQL quantified comparison: x op ANY/SOME/ALL (SELECT …). ANY and SOME are synonyms.
            if (Regex.IsMatch(
                    _sql.Substring(_position),
                    @"^\s*(?:ANY|SOME|ALL)\s*\(\s*(?:SELECT|WITH)\b",
                    RegexOptions.IgnoreCase,
                    TimeSpan.FromSeconds(1)))
            {
                var quantifier = ReadQuantifierKeyword();
                if (!MatchToken("("))
                {
                    RecordError("Expected ( after quantifier");
                }

                var quantifiedSubquery = ParseSubquerySelect();
                if (!MatchToken(")"))
                {
                    RecordError("Expected ) after quantified subquery");
                }

                return new BinaryExpressionNode
                {
                    Position = _position,
                    Left = left,
                    Operator = $"{op} {quantifier}",
                    Right = new SubqueryExpressionNode { Position = _position, Query = quantifiedSubquery }
                };
            }

            var right = ParseBitwiseExpression();
            return new BinaryExpressionNode
            {
                Position = _position,
                Left = left,
                Operator = op,
                Right = right
            };
        }

        return left;
    }

    private string? ReadQuantifierKeyword()
    {
        if (MatchKeyword("ANY") || MatchKeyword("SOME"))
        {
            return "ANY";
        }

        return MatchKeyword("ALL") ? "ALL" : null;
    }

    /// <summary>
    /// <c>x [NOT] BETWEEN low AND high</c>, read as SQLite defines it: <c>x &gt;= low AND x &lt;= high</c>, under
    /// <c>NOT</c> when negated. The three-valued AND and NOT of the condition evaluator then give SQLite's NULL answers
    /// (a NULL operand, or a NULL bound that the other bound does not already make false, is no match either way).
    /// The bounds are read at the additive level, so BETWEEN's own AND is not taken as a conjunction. BETWEEN was not
    /// parsed here at all: <c>WHERE id BETWEEN 2 AND 7</c> in a statement with a subquery failed with "Unexpected
    /// trailing content".
    /// </summary>
    private BinaryExpressionNode ParseBetweenExpression(ExpressionNode value, bool isNot, bool symmetric = false)
    {
        var low = ParseAdditiveExpression();
        if (!MatchKeyword("AND"))
        {
            RecordError("Expected AND in BETWEEN");
        }

        var high = ParseAdditiveExpression();
        BinaryExpressionNode range;
        if (symmetric)
        {
            // ANSI SQL: x BETWEEN SYMMETRIC a AND b is (x >= a AND x <= b) OR (x >= b AND x <= a).
            var forward = new BinaryExpressionNode
            {
                Position = _position,
                Left = new BinaryExpressionNode { Position = _position, Left = value, Operator = ">=", Right = low },
                Operator = "AND",
                Right = new BinaryExpressionNode { Position = _position, Left = value, Operator = "<=", Right = high },
            };
            var reversed = new BinaryExpressionNode
            {
                Position = _position,
                Left = new BinaryExpressionNode { Position = _position, Left = value, Operator = ">=", Right = high },
                Operator = "AND",
                Right = new BinaryExpressionNode { Position = _position, Left = value, Operator = "<=", Right = low },
            };
            range = new BinaryExpressionNode { Position = _position, Left = forward, Operator = "OR", Right = reversed };
        }
        else
        {
            range = new BinaryExpressionNode
            {
                Position = _position,
                Left = new BinaryExpressionNode { Position = _position, Left = value, Operator = ">=", Right = low },
                Operator = "AND",
                Right = new BinaryExpressionNode { Position = _position, Left = value, Operator = "<=", Right = high },
            };
        }

        return isNot ? new BinaryExpressionNode { Position = _position, Operator = "NOT", Left = range } : range;
    }

    /// <summary>
    /// <c>+</c> and <c>-</c>, left to right. With the layers below it this is SQLite's precedence: <c>||</c> binds
    /// tightest, then <c>*</c>, <c>/</c> and <c>%</c>, then <c>+</c> and <c>-</c>, then the comparisons. The comparison
    /// layer read its operands as primaries, so <c>id + 1</c>, <c>name || 'x'</c> and <c>-id</c> were syntax errors.
    /// </summary>
    private ExpressionNode ParseAdditiveExpression()
    {
        var left = ParseMultiplicativeExpression();
        while (MatchArithmeticOperator("+", "-") is { } op)
        {
            left = new BinaryExpressionNode { Position = _position, Left = left, Operator = op, Right = ParseMultiplicativeExpression() };
        }

        return left;
    }

    private ExpressionNode ParseMultiplicativeExpression()
    {
        var left = ParseConcatenationExpression();
        while (MatchArithmeticOperator("*", "/", "%") is { } op)
        {
            left = new BinaryExpressionNode { Position = _position, Left = left, Operator = op, Right = ParseConcatenationExpression() };
        }

        return left;
    }

    private ExpressionNode ParseConcatenationExpression()
    {
        var left = ParseUnaryExpression();
        while (MatchArithmeticOperator("||") is { } op)
        {
            left = new BinaryExpressionNode { Position = _position, Left = left, Operator = op, Right = ParseUnaryExpression() };
        }

        return left;
    }

    /// <summary>
    /// SQLite's bitwise operators <c>&amp;</c>, <c>|</c>, <c>&lt;&lt;</c> and <c>&gt;&gt;</c>, left to right: they bind
    /// tighter than the comparisons and looser than <c>+</c> and <c>-</c>.
    /// </summary>
    private ExpressionNode ParseBitwiseExpression()
    {
        var left = ParseAdditiveExpression();
        while (MatchBitwiseOperator() is { } op)
        {
            left = new BinaryExpressionNode
            {
                Position = _position,
                Left = left,
                Operator = op,
                Right = ParseAdditiveExpression()
            };
        }

        return left;
    }

    private string? MatchBitwiseOperator()
    {
        int at = _position;
        while (at < _sql.Length && char.IsWhiteSpace(_sql[at]))
        {
            at++;
        }

        if (at + 1 < _sql.Length &&
            ((_sql[at] == '<' && _sql[at + 1] == '<') || (_sql[at] == '>' && _sql[at + 1] == '>')))
        {
            _position = at + 2;
            return _sql.Substring(at, 2);
        }

        if (at < _sql.Length && _sql[at] == '&')
        {
            _position = at + 1;
            return "&";
        }

        // A single '|' is bitwise OR; '||' is concatenation and was already read by the tighter level.
        if (at < _sql.Length && _sql[at] == '|' && (at + 1 >= _sql.Length || _sql[at + 1] != '|'))
        {
            _position = at + 1;
            return "|";
        }

        return null;
    }

    /// <summary>
    /// A sign before an operand. Before a number it is the literal's own (<see cref="ParseLiteral"/> reads
    /// <c>-1.5</c>); before anything else <c>-x</c> is <c>0 - x</c> and <c>+x</c> is <c>x</c>. A leading <c>~</c> is
    /// SQLite's bitwise complement, and a trailing <c>COLLATE name</c> wraps the operand in a comparison collation
    /// (<c>NOCASE</c> compares text case-insensitively).
    /// </summary>
    private ExpressionNode ParseUnaryExpression()
    {
        int at = _position;
        while (at < _sql.Length && char.IsWhiteSpace(_sql[at]))
        {
            at++;
        }

        if (at + 1 < _sql.Length && _sql[at] is '-' or '+' && _sql[at + 1] is not ('-' or '.') && !char.IsDigit(_sql[at + 1]))
        {
            var sign = _sql[at];
            _position = at + 1;
            var operand = ParseUnaryExpression();
            return sign == '+'
                ? operand
                : new BinaryExpressionNode
                {
                    Position = _position,
                    Left = new LiteralNode { Position = at, Value = 0L },
                    Operator = "-",
                    Right = operand,
                };
        }

        if (at + 1 < _sql.Length && _sql[at] == '~')
        {
            _position = at + 1;
            var complement = new FunctionCallNode { Position = _position, FunctionName = "BITNOT" };
            complement.Arguments.Add(ParseUnaryExpression());
            return complement;
        }

        var primary = ParsePrimaryExpression();
        if (MatchKeyword("COLLATE"))
        {
            var collation = ConsumeIdentifier() ?? string.Empty;
            if (collation.Equals("NOCASE", StringComparison.OrdinalIgnoreCase))
            {
                // The comparison operators read a NOCASE operand case-insensitively; BINARY (the default) and other
                // collations leave the value as it is.
                var nocase = new FunctionCallNode { Position = _position, FunctionName = "NOCASE" };
                nocase.Arguments.Add(primary);
                return nocase;
            }
        }

        return primary;
    }

    /// <summary>
    /// Consumes the first of <paramref name="operators"/> that comes next, skipping whitespace, and returns it. A
    /// <c>-</c> that opens a <c>--</c> comment, a <c>/</c> that opens <c>/*</c>, and a single <c>|</c> are not operators.
    /// </summary>
    private string? MatchArithmeticOperator(params string[] operators)
    {
        int at = _position;
        while (at < _sql.Length && char.IsWhiteSpace(_sql[at]))
        {
            at++;
        }

        foreach (var op in operators)
        {
            if (string.CompareOrdinal(_sql, at, op, 0, op.Length) != 0)
            {
                continue;
            }

            var next = at + op.Length < _sql.Length ? _sql[at + op.Length] : '\0';
            if ((op == "-" && next == '-') || (op == "/" && next == '*'))
            {
                return null;
            }

            _position = at + op.Length;
            return op;
        }

        return null;
    }

    private string? ParseComparisonOperator()
    {
        var match = Regex.Match(_sql.Substring(_position), @"^\s*(<=|>=|<>|!=|==|=|<|>|NOT\s+REGEXP|NOT\s+LIKE|NOT\s+GLOB|REGEXP|LIKE|GLOB)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (match.Success)
        {
            _position += match.Length;

            // SQLite's == is =.
            if (match.Groups[1].Value == "==")
            {
                return "=";
            }

            // Normalize internal whitespace so "NOT  GLOB" becomes "NOT GLOB"
            return Regex.Replace(match.Groups[1].Value.Trim(), @"\s+", " ", RegexOptions.None, TimeSpan.FromSeconds(1)).ToUpperInvariant();
        }
        return null;
    }

    /// <summary>
    /// Parses a <c>CASE</c> expression, having consumed the <c>CASE</c> keyword: either the simple form
    /// (<c>CASE operand WHEN value THEN result …</c>) or the searched form (<c>CASE WHEN condition THEN result …</c>),
    /// with an optional <c>ELSE</c> and a required <c>END</c> (issue #685 row 4).
    /// </summary>
    /// <returns>The parsed case expression.</returns>
    private CaseExpressionNode ParseCaseExpression()
    {
        var node = new CaseExpressionNode { Position = _position };

        if (PeekKeyword()?.ToUpperInvariant() is not "WHEN")
        {
            node.Operand = ParseExpression();
        }

        while (MatchKeyword("WHEN"))
        {
            var when = new CaseWhenNode { Condition = ParseExpression() };
            if (!MatchKeyword("THEN"))
            {
                RecordError("Expected THEN in CASE expression");
            }

            when.Result = ParseExpression();
            node.Whens.Add(when);
        }

        if (MatchKeyword("ELSE"))
        {
            node.Else = ParseExpression();
        }

        if (!MatchKeyword("END"))
        {
            RecordError("Expected END for CASE expression");
        }

        if (node.Whens.Count == 0)
        {
            RecordError("CASE expression has no WHEN branch");
        }

        return node;
    }

    private InExpressionNode ParseInExpression(ExpressionNode expression, bool isNot = false)
    {
        var node = new InExpressionNode
        {
            Position = _position,
            Expression = expression,
            IsNot = isNot
        };

        if (!MatchToken("("))
        {
            // `x IN name` reads every row of a table or common table expression, as SQLite does: the same as
            // `x IN (SELECT * FROM name)`.
            int start = _position;
            var name = ConsumeIdentifier();
            if (name is null || IsReservedKeyword(name))
            {
                _position = start;
                RecordError("Expected ( after IN");
                return node;
            }

            node.Subquery = new SelectNode
            {
                Position = start,
                Columns = [new ColumnNode { Name = "*", IsWildcard = true }],
                From = new FromNode { Position = start, TableName = name },
            };
            return node;
        }

        // Check for subquery (SELECT, or WITH … SELECT)
        if (IsSubqueryStartKeyword(PeekKeyword()))
        {
            node.Subquery = ParseSubquerySelect();
        }
        else
        {
            // Parse value list
            do
            {
                var value = ParsePrimaryExpression();
                node.Values.Add(value);
            } while (MatchToken(","));
        }

        if (!MatchToken(")"))
            RecordError("Expected ) after IN values");

        return node;
    }

    private ExpressionNode ParsePrimaryExpression()
    {
        // ✅ Issue #685 row 4: CASE … WHEN … THEN … [ELSE …] END, both the simple and the searched form.
        if (MatchKeyword("CASE"))
        {
            return ParseCaseExpression();
        }

        // ✅ NEW: Check for subquery: ( SELECT ... or ( WITH ... SELECT ...
        if (MatchToken("("))
        {
            var nextKeyword = PeekKeyword();
            if (IsSubqueryStartKeyword(nextKeyword))
            {
                // This is a subquery
                var subquery = ParseSubquerySelect();
                
                if (!MatchToken(")"))
                    RecordError("Expected ) after subquery");
                
                return new SubqueryExpressionNode 
                { 
                    Query = subquery,
                    Position = _position
                };
            }
            else
            {
                // This is a parenthesized expression
                var expr = ParseExpression();
                if (!MatchToken(")"))
                    RecordError("Expected ) after expression");
                return expr;
            }
        }

        // Check for EXISTS subquery
        if (MatchKeyword("EXISTS"))
        {
            if (!MatchToken("("))
            {
                RecordError("Expected ( after EXISTS");
                return new LiteralNode { Position = _position, Value = null };
            }

            var subquery = ParseSubquerySelect();
            
            if (!MatchToken(")"))
                RecordError("Expected ) after EXISTS subquery");
            
            // Wrap in SubqueryExpressionNode (will be handled by executor)
            return new SubqueryExpressionNode 
            { 
                Query = subquery,
                Type = SubqueryType.Table,
                Position = _position
            };
        }

        // ANSI SQL UNIQUE (subquery) predicate: true when the subquery returns no duplicate row.
        if (Regex.IsMatch(
                _sql.Substring(_position),
                @"^\s*UNIQUE\s*\(\s*(?:SELECT|WITH)\b",
                RegexOptions.IgnoreCase,
                TimeSpan.FromSeconds(1)))
        {
            _ = MatchKeyword("UNIQUE");
            _ = MatchToken("(");
            var uniqueSubquery = ParseSubquerySelect();
            if (!MatchToken(")"))
            {
                RecordError("Expected ) after UNIQUE subquery");
            }

            var uniqueCall = new FunctionCallNode { Position = _position, FunctionName = "UNIQUE" };
            uniqueCall.Arguments.Add(new SubqueryExpressionNode { Position = _position, Query = uniqueSubquery });
            return uniqueCall;
        }

        // Check for a named parameter placeholder (@name / :name) — issue #674
        var parameter = ParseParameterPlaceholder();
        if (parameter is not null)
            return parameter;

        // Check for literal
        var literal = ParseLiteral();
        if (literal is not null)
            return literal;

        // Check for function call
        var funcMatch = Regex.Match(_sql.Substring(_position), @"^\s*(\w+)\s*\(", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (funcMatch.Success)
        {
            // Check for GRAPH_TRAVERSE specifically
            var identifierMatch = Regex.Match(_sql.Substring(_position), @"^\s*(\w+)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
            if (identifierMatch.Success && identifierMatch.Groups[1].Value.Equals("GRAPH_TRAVERSE", StringComparison.OrdinalIgnoreCase))
            {
                return ParseGraphTraverse();
            }

            // f(…) OVER (…) is a window function.
            return ParseWindowSuffix(ParseFunctionCall());
        }

        // Check for column reference
        bool doubleQuoted = _sql.AsSpan(_position).TrimStart().StartsWith("\"");
        var identifier = ConsumeIdentifier();
        if (identifier is not null)
        {
            if (MatchToken("."))
            {
                var column = ConsumeIdentifier() ?? "";
                return new ColumnReferenceNode
                {
                    Position = _position,
                    TableAlias = identifier,
                    ColumnName = column
                };
            }
            return new ColumnReferenceNode
            {
                Position = _position,
                ColumnName = identifier,
                IsDoubleQuoted = doubleQuoted
            };
        }

        RecordError("Expected expression");
        return new LiteralNode { Position = _position, Value = null };
    }

    /// <summary>
    /// Parses a named parameter placeholder (<c>@name</c> or <c>:name</c>) into a <see cref="ParameterNode"/>, or returns
    /// <see langword="null"/> when the next token is not one. Issue #674: the AST carries the parameter's name and
    /// <c>AstExecutor.ResolveParameter</c> resolves it from the dictionary the caller passed, so a parameterised
    /// statement executes from its template and the value never becomes parser input. A PostgreSQL <c>::</c> cast is not
    /// a parameter (the pattern needs a letter right after the marker) and is refused by name on the query paths anyway.
    /// </summary>
    private ParameterNode? ParseParameterPlaceholder()
    {
        var namedMatch = Regex.Match(_sql.Substring(_position), @"^\s*[@:]([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (!namedMatch.Success)
            return null;

        _position += namedMatch.Length;
        return new ParameterNode { Position = _position, ParameterName = namedMatch.Groups[1].Value };
    }

    private LiteralNode? ParseLiteral()
    {
        // Positional parameter placeholder (?)
        var paramMatch = Regex.Match(_sql.Substring(_position), @"^\s*\?", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (paramMatch.Success)
        {
            _position += paramMatch.Length;
            return new LiteralNode { Position = _position, Value = "?" };
        }

        if (ParseIntervalLiteral() is { } intervalLiteral)
        {
            return intervalLiteral;
        }

        // ANSI SQL typed literals: DATE '…', TIME '…', TIMESTAMP '…', N'…' (national character string) and X'…'
        // (binary string). Up to this change each fell through to a column reference and was refused as trailing
        // content (with FROM) or answered as its own text (without FROM).
        var typedMatch = Regex.Match(
            _sql.Substring(_position),
            @"^\s*(N|X|DATE|TIME|TIMESTAMP)\s*'((?:[^']|'')*)'",
            RegexOptions.IgnoreCase,
            TimeSpan.FromSeconds(1));
        if (typedMatch.Success)
        {
            var kind = typedMatch.Groups[1].Value.ToUpperInvariant();
            var raw = typedMatch.Groups[2].Value.Replace("''", "'", StringComparison.Ordinal);
            _position += typedMatch.Length;
            if (SqlScalarExpression.TryConvertTypedLiteral(kind, raw, out var typedValue))
            {
                return new LiteralNode { Position = _position, Value = typedValue };
            }

            string literalKind = kind == "N" ? "national character" : kind;
            RecordError(kind == "X"
                ? $"unrecognized token: \"{typedMatch.Value.Trim()}\""
                : $"Invalid {literalKind} literal");
            return new LiteralNode { Position = _position, Value = null };
        }

        // String literal
        var stringMatch = Regex.Match(_sql.Substring(_position), @"^\s*'([^']*(?:''[^']*)*)'", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        if (stringMatch.Success)
        {
            _position += stringMatch.Length;
            var value = stringMatch.Groups[1].Value.Replace("''", "'");
            return new LiteralNode { Position = _position, Value = value };
        }

        // Numeric literal, as SQLite reads one: a sign (this parser has no arithmetic, so a minus before a number is
        // always its sign), .5 and 5. forms, and an exponent. Reading only \d+(\.\d+)? made WHERE x = -2.5, abs(-3)
        // and IN (-1, 2) syntax errors and cut 1e3 off at the e.
        var numMatch = Regex.Match(
            _sql.Substring(_position),
            @"^\s*(-?\s*(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?)",
            RegexOptions.None,
            TimeSpan.FromSeconds(1));
        if (numMatch.Success)
        {
            _position += numMatch.Length;
            var value = Regex.Replace(numMatch.Groups[1].Value, @"\s", string.Empty, RegexOptions.None, TimeSpan.FromSeconds(1));
            return new LiteralNode { Position = _position, Value = ParseNumber(value) };
        }

        // NULL
        if (MatchKeyword("NULL"))
            return new LiteralNode { Position = _position, Value = null };

        // Boolean
        if (MatchKeyword("TRUE"))
            return new LiteralNode { Position = _position, Value = true };

        if (MatchKeyword("FALSE"))
            return new LiteralNode { Position = _position, Value = false };

        return null;
    }

    /// <summary>Reads an ANSI <c>INTERVAL 'n' UNIT</c> literal, or returns <see langword="null"/> when none starts here.</summary>
    private LiteralNode? ParseIntervalLiteral()
    {
        var intervalMatch = Regex.Match(
            _sql.Substring(_position),
            @"^\s*INTERVAL\s*'((?:[^']|'')*)'\s+(YEAR|MONTH|DAY|HOUR|MINUTE|SECOND)S?\b",
            RegexOptions.IgnoreCase,
            TimeSpan.FromSeconds(1));
        if (!intervalMatch.Success)
        {
            return null;
        }

        var payload = intervalMatch.Groups[1].Value.Replace("''", "'", StringComparison.Ordinal);
        var unit = intervalMatch.Groups[2].Value;
        _position += intervalMatch.Length;
        if (SqlInterval.TryParse(payload, unit, out var interval))
        {
            return new LiteralNode { Position = _position, Value = interval };
        }

        RecordError("Invalid INTERVAL literal");
        return new LiteralNode { Position = _position, Value = null };
    }

    /// <summary>
    /// The value of a numeric literal: an <see cref="int"/> as before when it fits, a <see cref="long"/> past that
    /// (int.Parse threw on 3000000000), and a <see cref="double"/> for a fraction, an exponent or a larger integer.
    /// </summary>
    private static object ParseNumber(string text)
    {
        if (text.AsSpan().IndexOfAny('.', 'e', 'E') < 0)
        {
            if (int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var i))
            {
                return i;
            }

            if (long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l))
            {
                return l;
            }
        }

        return double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
    }

    private FunctionCallNode ParseFunctionCall()
    {
        var node = new FunctionCallNode { Position = _position };

        try
        {
            node.FunctionName = ConsumeIdentifier() ?? "";

            if (!MatchToken("("))
            {
                RecordError("Expected ( after function name");
                return node;
            }

            var upperName = node.FunctionName.ToUpperInvariant();
            if (upperName is "SUBSTRING" or "TRIM" or "POSITION" or "EXTRACT" && TryParseStandardFunctionCall(node, upperName))
            {
                return node;
            }

            // Issue #958: the ANSI SQL:2023 SQL/JSON calls carry keyword clauses (RETURNING, WITH/WITHOUT WRAPPER,
            // ON EMPTY, ON ERROR, NULL|ABSENT ON NULL, k VALUE v) rather than a comma-separated argument list, so they
            // are read before it. A call this does not recognise rewinds to SQLite's ordinary argument list.
            if (TryParseJsonAnsiCall(node, upperName))
            {
                return node;
            }

            if (upperName == "CAST")
            {
                ParseCastArguments(node);
                return node;
            }

            if (MatchKeyword("DISTINCT"))
                node.IsDistinct = true;

            // COUNT(*) in an expression (HAVING COUNT(*) > 1): the star is the aggregate's "every row" argument, not an
            // expression, so it used to be refused with "Expected expression".
            if (MatchToken("*"))
            {
                node.Arguments.Add(new ColumnReferenceNode { ColumnName = "*" });
                if (!MatchToken(")"))
                    RecordError(ExpectedCloseAfterFunctionArguments);
            }
            else if (!MatchToken(")"))
            {
                do
                {
                    var arg = ParseExpression();
                    node.Arguments.Add(arg);
                } while (MatchToken(","));

                ParseInAggregateOrderBy(node, upperName);

                if (!MatchToken(")"))
                    RecordError(ExpectedCloseAfterFunctionArguments);
            }
        }
        catch (Exception ex)
        {
            RecordError($"Error parsing function call: {ex.Message}");
        }

        return node;
    }

    /// <summary>
    /// Reads the <c>ORDER BY</c> an aggregate call may carry inside its own parentheses —
    /// <c>group_concat(v, ',' ORDER BY id DESC)</c>, the SQLite 3.44 syntax behind EF Core 11's ordered string
    /// aggregation (issue #949). The rows of the group are sorted by these keys before the aggregate reads them.
    /// A call that is not an aggregate keeps its text unread, so <c>substr('abc', 1 ORDER BY 2)</c> is still refused
    /// the way SQLite refuses it.
    /// </summary>
    /// <param name="node">The call being parsed; its <see cref="FunctionCallNode.OrderBy"/> is set.</param>
    /// <param name="upperName">The call's name in upper case.</param>
    private void ParseInAggregateOrderBy(FunctionCallNode node, string upperName)
    {
        int start = _position;
        if (!MatchKeyword("ORDER"))
        {
            return;
        }

        if (!AllowsInAggregateOrderBy(upperName) || !MatchKeyword("BY"))
        {
            // Not an aggregate (or ORDER was not followed by BY): leave the keyword unread so the caller reports it.
            _position = start;
            return;
        }

        node.OrderBy = ParseOrderBy().Items;
    }

    /// <summary>
    /// Whether the aggregate call of this name accepts an <c>ORDER BY</c> inside its parentheses (issue #949). The
    /// string aggregates are the ones EF Core 11 emits; the other names are the aggregates the engine evaluates over a
    /// group, which SQLite 3.44 also lets carry the clause.
    /// </summary>
    /// <param name="upperName">The function name in upper case.</param>
    /// <returns><see langword="true"/> when the call may hold the clause.</returns>
    private static bool AllowsInAggregateOrderBy(string upperName) =>
        upperName is "GROUP_CONCAT" or "STRING_AGG" or "LISTAGG" or "COUNT" or "SUM" or "AVG" or "MIN" or "MAX"
            or "TOTAL" or "JSON_GROUP_ARRAY" or "JSON_GROUP_OBJECT" or "MEDIAN" or "PERCENTILE" or "MODE"
            or "STDDEV" or "STDDEV_SAMP" or "STDDEV_POP" or "VAR" or "VARIANCE" or "VAR_SAMP" or "VAR_POP"
            or "CORR" or "CORRELATION" or "COVAR" or "COVARIANCE" or "COVAR_SAMP" or "COVAR_POP";

    /// <summary>
    /// Reads <c>CAST(value AS type)</c>: the value, then the type's text up to the closing parenthesis
    /// (<c>text</c>, <c>varchar(20)</c>, <c>double precision</c>). The node's arguments are the value and the type
    /// name as a literal. This parser had no CAST, so a cast over a derived table or a join was refused.
    /// </summary>
    private void ParseCastArguments(FunctionCallNode node)
    {
        var operand = ParseExpression();
        if (!MatchKeyword("AS"))
        {
            RecordError("Expected AS in CAST");
            return;
        }

        int start = _position;
        int depth = 0;
        int i = start;
        while (i < _sql.Length && (_sql[i] != ')' || depth > 0))
        {
            depth += _sql[i] switch
            {
                '(' => 1,
                ')' => -1,
                _ => 0,
            };
            i++;
        }

        var typeName = _sql[start..i].Trim();
        if (typeName.Length == 0 || i >= _sql.Length)
        {
            RecordError("Expected type name and ) in CAST");
            return;
        }

        _position = i + 1;
        node.Arguments.Add(operand);
        node.Arguments.Add(new LiteralNode { Position = start, Value = typeName });
    }

    /// <summary>
    /// Reads an ANSI SQL:2023 SQL/JSON call (issue #958) whose arguments are separated by keywords rather than
    /// commas: the query functions with their <c>RETURNING</c>, <c>WITH|WITHOUT [ARRAY] WRAPPER</c>, <c>ON EMPTY</c>
    /// and <c>ON ERROR</c> clauses, the <c>JSON_OBJECT</c>/<c>JSON_ARRAY</c> constructors with <c>VALUE</c> pairs and
    /// a <c>NULL|ABSENT ON NULL</c> clause, and the <c>JSON_ARRAYAGG</c>/<c>JSON_OBJECTAGG</c> aggregates. Rewinds
    /// and returns <see langword="false"/> when the call is not written in one of those forms, so the ordinary
    /// comma-separated argument list reads SQLite's <c>json_object</c>/<c>json_array</c> pairs.
    /// </summary>
    /// <param name="node">The call being parsed.</param>
    /// <param name="upperName">The call's name in upper case.</param>
    /// <returns><see langword="true"/> when the call was read here.</returns>
    private bool TryParseJsonAnsiCall(FunctionCallNode node, string upperName)
    {
        int start = _position;
        try
        {
            bool parsed = upperName switch
            {
                JsonAnsiFunctions.ValueFunction or JsonAnsiFunctions.QueryFunction or JsonAnsiFunctions.ExistsFunction =>
                    TryParseJsonAnsiQuery(node, upperName),
                "JSON_OBJECT" or "JSON_ARRAY" => TryParseJsonAnsiConstructor(node, upperName),
                JsonAnsiFunctions.ArrayAggregateFunction or JsonAnsiFunctions.ObjectAggregateFunction =>
                    TryParseJsonAnsiAggregate(node, upperName),
                _ => false,
            };
            if (parsed)
            {
                return true;
            }
        }
        catch (Exception ex)
        {
            RecordError($"Error parsing {upperName}: {ex.Message}");
        }

        _position = start;
        node.Arguments.Clear();
        node.OrderBy = null;
        return false;
    }

    /// <summary>A literal argument the evaluator reads: a clause word or the <c>ABSENT ON NULL</c> marker.</summary>
    /// <param name="value">The value.</param>
    /// <returns>The literal node.</returns>
    private LiteralNode JsonLiteral(object? value) => new() { Position = _position, Value = value };

    /// <summary>
    /// Reads a <c>JSON_VALUE</c>, <c>JSON_QUERY</c> or <c>JSON_EXISTS</c> call with its keyword clauses (issue #958):
    /// the document, the path, then <c>RETURNING</c>, the wrapper, <c>ON EMPTY</c> and <c>ON ERROR</c>. The clauses
    /// travel as literal arguments in the layout <see cref="JsonAnsiFunctions"/> documents, and a <c>DEFAULT</c>
    /// expression travels as itself. A call with no clause rewinds, keeping the plain two-argument shape the T-SQL
    /// profile answers with its own spellings.
    /// </summary>
    /// <param name="node">The call being parsed.</param>
    /// <param name="upperName">The call's name in upper case.</param>
    /// <returns><see langword="true"/> when a clause was read.</returns>
    private bool TryParseJsonAnsiQuery(FunctionCallNode node, string upperName)
    {
        int start = _position;
        var document = ParseExpression();
        if (!MatchToken(","))
        {
            _position = start;
            return false;
        }

        var path = ParseExpression();
        string returning = string.Empty;
        bool claused = false;
        if (MatchKeyword("RETURNING"))
        {
            returning = ReadJsonReturningType();
            if (returning.Length == 0)
            {
                _position = start;
                return false;
            }

            claused = true;
        }

        string wrapper = JsonAnsiFunctions.WithoutWrapper;
        if (upperName == JsonAnsiFunctions.QueryFunction && ReadJsonWrapper(out string readWrapper))
        {
            wrapper = readWrapper;
            claused = true;
        }

        bool exists = upperName == JsonAnsiFunctions.ExistsFunction;
        string onEmpty = JsonAnsiFunctions.ClauseNull;
        ExpressionNode? onEmptyDefault = null;
        string onError = exists ? JsonAnsiFunctions.ClauseFalse : JsonAnsiFunctions.ClauseNull;
        ExpressionNode? onErrorDefault = null;
        for (int clause = 0; clause < 2; clause++)
        {
            int clauseStart = _position;
            ExpressionNode? defaultValue = null;
            string? kind = exists ? ReadJsonExistsClause() : ReadJsonOnClause(out defaultValue);
            if (kind is null || !MatchKeyword("ON"))
            {
                _position = clauseStart;
                break;
            }

            bool errorTarget;
            if (exists)
            {
                errorTarget = MatchKeyword("ERROR");
                if (!errorTarget)
                {
                    _position = clauseStart;
                    break;
                }
            }
            else if (MatchKeyword("EMPTY"))
            {
                errorTarget = false;
            }
            else if (MatchKeyword("ERROR"))
            {
                errorTarget = true;
            }
            else
            {
                _position = clauseStart;
                break;
            }

            claused = true;
            if (errorTarget)
            {
                onError = kind;
                onErrorDefault = defaultValue;
            }
            else
            {
                onEmpty = kind;
                onEmptyDefault = defaultValue;
            }
        }

        if (!claused || !MatchToken(")"))
        {
            _position = start;
            return false;
        }

        node.Arguments.Add(document);
        node.Arguments.Add(path);
        if (exists)
        {
            node.Arguments.Add(JsonLiteral(onError));
            return true;
        }

        node.Arguments.Add(JsonLiteral(returning));
        if (upperName == JsonAnsiFunctions.QueryFunction)
        {
            node.Arguments.Add(JsonLiteral(wrapper));
        }

        node.Arguments.Add(JsonLiteral(onEmpty));
        node.Arguments.Add(onEmptyDefault ?? JsonLiteral(null));
        node.Arguments.Add(JsonLiteral(onError));
        node.Arguments.Add(onErrorDefault ?? JsonLiteral(null));
        return true;
    }

    /// <summary>
    /// Reads the clause word of a <c>JSON_EXISTS</c> <c>ON ERROR</c> clause (issue #958): <c>TRUE</c>, <c>FALSE</c>,
    /// <c>UNKNOWN</c> or <c>ERROR</c>.
    /// </summary>
    /// <returns>The clause word, or <see langword="null"/> when none starts here.</returns>
    private string? ReadJsonExistsClause()
    {
        if (MatchKeyword("TRUE"))
        {
            return JsonAnsiFunctions.ClauseTrue;
        }

        if (MatchKeyword("FALSE"))
        {
            return JsonAnsiFunctions.ClauseFalse;
        }

        if (MatchKeyword("UNKNOWN"))
        {
            return JsonAnsiFunctions.ClauseUnknown;
        }

        return MatchKeyword("ERROR") ? JsonAnsiFunctions.ClauseError : null;
    }

    /// <summary>
    /// Reads the clause word of a <c>JSON_VALUE</c>/<c>JSON_QUERY</c> <c>ON EMPTY</c> or <c>ON ERROR</c> clause
    /// (issue #958): <c>ERROR</c>, <c>NULL</c> or <c>DEFAULT &lt;expr&gt;</c>.
    /// </summary>
    /// <param name="defaultValue">The <c>DEFAULT</c> expression, or <see langword="null"/> for the other clauses.</param>
    /// <returns>The clause word, or <see langword="null"/> when none starts here.</returns>
    private string? ReadJsonOnClause(out ExpressionNode? defaultValue)
    {
        defaultValue = null;
        if (MatchKeyword("ERROR"))
        {
            return JsonAnsiFunctions.ClauseError;
        }

        if (MatchKeyword("NULL"))
        {
            return JsonAnsiFunctions.ClauseNull;
        }

        if (!MatchKeyword("DEFAULT"))
        {
            return null;
        }

        defaultValue = ParseExpression();
        return JsonAnsiFunctions.ClauseDefault;
    }

    /// <summary>
    /// Reads a <c>JSON_QUERY</c> wrapper clause (issue #958): <c>WITH [CONDITIONAL] [ARRAY] WRAPPER</c> or
    /// <c>WITHOUT [ARRAY] WRAPPER</c>.
    /// </summary>
    /// <param name="wrapper">The wrapper word the evaluator reads.</param>
    /// <returns><see langword="true"/> when a wrapper clause was read.</returns>
    private bool ReadJsonWrapper(out string wrapper)
    {
        wrapper = JsonAnsiFunctions.WithoutWrapper;
        if (MatchKeyword("WITHOUT"))
        {
            MatchKeyword("ARRAY");
            MatchKeyword("WRAPPER");
            return true;
        }

        if (!MatchKeyword("WITH"))
        {
            return false;
        }

        bool conditional = MatchKeyword("CONDITIONAL");
        MatchKeyword("ARRAY");
        MatchKeyword("WRAPPER");
        wrapper = conditional ? JsonAnsiFunctions.ConditionalWrapper : JsonAnsiFunctions.WithWrapper;
        return true;
    }

    /// <summary>
    /// Reads a <c>NULL ON NULL</c> or <c>ABSENT ON NULL</c> clause (issue #958).
    /// </summary>
    /// <param name="absent">Whether the clause was <c>ABSENT ON NULL</c>.</param>
    /// <returns><see langword="true"/> when a clause was read.</returns>
    private bool ReadJsonNullClause(out bool absent)
    {
        absent = false;
        int start = _position;
        if (MatchKeyword("NULL") && MatchKeyword("ON") && MatchKeyword("NULL"))
        {
            return true;
        }

        _position = start;
        if (MatchKeyword("ABSENT") && MatchKeyword("ON") && MatchKeyword("NULL"))
        {
            absent = true;
            return true;
        }

        _position = start;
        return false;
    }

    /// <summary>
    /// Reads the data type of a <c>RETURNING</c> clause (issue #958): one or two words (<c>INT</c>,
    /// <c>DOUBLE PRECISION</c>, <c>CHARACTER VARYING</c>) with an optional parenthesised length or precision
    /// (<c>VARCHAR(20)</c>, <c>DECIMAL(10, 2)</c>), up to the next clause keyword or the closing parenthesis.
    /// </summary>
    /// <returns>The data type as written, trimmed.</returns>
    private string ReadJsonReturningType()
    {
        int match = Regex.Match(_sql[_position..], @"^\s*", RegexOptions.None, TimeSpan.FromSeconds(1)).Length;
        int typeStart = _position + match;
        int i = typeStart;
        int depth = 0;
        while (i < _sql.Length)
        {
            char c = _sql[i];
            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                if (depth == 0)
                {
                    break;
                }

                depth--;
            }
            else if (depth == 0 && (c == ',' || JsonAnsiFunctions.StartsClauseKeyword(_sql, i)))
            {
                break;
            }

            i++;
        }

        string type = _sql[typeStart..i].Trim();
        _position = i;
        return type;
    }

    /// <summary>
    /// Reads an ANSI <c>JSON_OBJECT([KEY] k VALUE v, ... [NULL|ABSENT ON NULL])</c> or
    /// <c>JSON_ARRAY(v, ... [NULL|ABSENT ON NULL])</c> constructor (issue #958). The <c>ABSENT ON NULL</c> clause
    /// travels as the marker argument <see cref="JsonAnsiFunctions.AbsentOnNullClause.Marker"/>, which the writers read;
    /// a call written as SQLite's comma pairs with no clause rewinds so the ordinary argument list reads it.
    /// </summary>
    /// <param name="node">The call being parsed.</param>
    /// <param name="upperName">The call's name in upper case.</param>
    /// <returns><see langword="true"/> when the call was read here.</returns>
    private bool TryParseJsonAnsiConstructor(FunctionCallNode node, string upperName)
    {
        int start = _position;
        var arguments = new List<ExpressionNode>();
        bool ansiSyntax = false;
        if (upperName == "JSON_OBJECT")
        {
            if (!MatchToken(")"))
            {
                do
                {
                    MatchKeyword("KEY");
                    var key = ParseExpression();
                    if (!MatchKeyword("VALUE") && !MatchToken(":"))
                    {
                        // `json_object(k, v, …)`: SQLite's comma pairs, read by the ordinary argument list.
                        _position = start;
                        return false;
                    }

                    ansiSyntax = true;
                    arguments.Add(key);
                    arguments.Add(ParseExpression());
                }
                while (MatchToken(","));
            }
        }
        else if (!MatchToken(")"))
        {
            do
            {
                arguments.Add(ParseExpression());
            }
            while (MatchToken(","));
        }

        bool clause = ReadJsonNullClause(out bool absent);
        if (!MatchToken(")"))
        {
            _position = start;
            return false;
        }

        if (!ansiSyntax && !clause)
        {
            _position = start;
            return false;
        }

        node.Arguments.Clear();
        node.Arguments.AddRange(arguments);
        if (absent)
        {
            node.Arguments.Add(JsonLiteral(JsonAnsiFunctions.AbsentOnNullClause.Marker));
        }

        return true;
    }

    /// <summary>
    /// Reads an ANSI <c>JSON_ARRAYAGG(v [ORDER BY ...] [NULL|ABSENT ON NULL])</c> or
    /// <c>JSON_OBJECTAGG([KEY] k VALUE v [NULL|ABSENT ON NULL])</c> aggregate (issue #958). The aggregates are
    /// evaluated by the AST executor over the group's rows; the call's own <c>ORDER BY</c> sorts those rows first, and
    /// <c>ABSENT ON NULL</c> travels as the marker argument.
    /// </summary>
    /// <param name="node">The call being parsed.</param>
    /// <param name="upperName">The call's name in upper case.</param>
    /// <returns><see langword="true"/> when the call was read here.</returns>
    private bool TryParseJsonAnsiAggregate(FunctionCallNode node, string upperName)
    {
        int start = _position;
        node.IsDistinct = MatchKeyword("DISTINCT");
        var arguments = new List<ExpressionNode>();
        if (upperName == JsonAnsiFunctions.ObjectAggregateFunction)
        {
            MatchKeyword("KEY");
            arguments.Add(ParseExpression());
            if (!MatchKeyword("VALUE") && !MatchToken(":") && !MatchToken(","))
            {
                _position = start;
                return false;
            }

            arguments.Add(ParseExpression());
        }
        else
        {
            arguments.Add(ParseExpression());
        }

        int orderStart = _position;
        if (MatchKeyword("ORDER"))
        {
            if (MatchKeyword("BY"))
            {
                node.OrderBy = ParseOrderBy().Items;
            }
            else
            {
                _position = orderStart;
            }
        }

        ReadJsonNullClause(out bool absent);
        if (!MatchToken(")"))
        {
            _position = start;
            node.OrderBy = null;
            return false;
        }

        node.Arguments.Clear();
        node.Arguments.AddRange(arguments);
        if (absent)
        {
            node.Arguments.Add(JsonLiteral(JsonAnsiFunctions.AbsentOnNullClause.Marker));
        }

        return true;
    }

    /// <summary>
    /// Reads the ANSI SQL function syntax whose arguments are separated by keywords: <c>SUBSTRING(x FROM a [FOR b])</c>,
    /// <c>TRIM([BOTH|LEADING|TRAILING] [chars] FROM x)</c>, <c>POSITION(needle IN haystack)</c> and
    /// <c>EXTRACT(field FROM x)</c>. The node is rewritten onto the engine's own functions (<c>SUBSTR</c>,
    /// <c>TRIM</c>/<c>LTRIM</c>/<c>RTRIM</c>, <c>INSTR</c>, <c>EXTRACT</c>); a comma-written call rewinds and returns
    /// <see langword="false"/> so the ordinary argument list reads it.
    /// </summary>
    private bool TryParseStandardFunctionCall(FunctionCallNode node, string upperName)
    {
        int start = _position;
        switch (upperName)
        {
            case "SUBSTRING":
            {
                var value = ParseExpression();
                if (!MatchKeyword("FROM"))
                {
                    _position = start;
                    return false;
                }

                var from = ParseExpression();
                node.FunctionName = "SUBSTR";
                node.Arguments.Add(value);
                node.Arguments.Add(from);
                if (MatchKeyword("FOR"))
                {
                    node.Arguments.Add(ParseExpression());
                }

                if (!MatchToken(")"))
                {
                    RecordError(ExpectedCloseAfterFunctionArguments);
                }

                return true;
            }
            case "TRIM":
            {
                string? mode = null;
                if (MatchKeyword("LEADING"))
                {
                    mode = "LTRIM";
                }
                else if (MatchKeyword("TRAILING"))
                {
                    mode = "RTRIM";
                }
                else if (MatchKeyword("BOTH"))
                {
                    mode = "TRIM";
                }

                if (mode is not null)
                {
                    ExpressionNode? chars = null;
                    if (!MatchKeyword("FROM"))
                    {
                        chars = ParseExpression();
                        if (!MatchKeyword("FROM"))
                        {
                            RecordError("Expected FROM in TRIM");
                        }
                    }

                    var target = ParseExpression();
                    node.FunctionName = mode;
                    node.Arguments.Add(target);
                    if (chars is not null)
                    {
                        node.Arguments.Add(chars);
                    }

                    if (!MatchToken(")"))
                    {
                        RecordError(ExpectedCloseAfterFunctionArguments);
                    }

                    return true;
                }

                var first = ParseExpression();
                if (!MatchKeyword("FROM"))
                {
                    _position = start;
                    return false;
                }

                var trimmed = ParseExpression();
                node.Arguments.Add(trimmed);
                node.Arguments.Add(first);
                if (!MatchToken(")"))
                {
                    RecordError(ExpectedCloseAfterFunctionArguments);
                }

                return true;
            }
            case "POSITION":
            {
                // Read the needle at additive level: ParseExpression would take the IN of POSITION(x IN y) as the
                // IN-predicate and expect a list after it.
                var needle = ParseAdditiveExpression();
                if (!MatchKeyword("IN"))
                {
                    _position = start;
                    return false;
                }

                var haystack = ParseExpression();
                node.FunctionName = "INSTR";
                node.Arguments.Add(haystack);
                node.Arguments.Add(needle);
                if (!MatchToken(")"))
                {
                    RecordError(ExpectedCloseAfterFunctionArguments);
                }

                return true;
            }
            case "EXTRACT":
            {
                var field = PeekKeyword();
                if (field is null)
                {
                    _position = start;
                    return false;
                }

                ConsumeKeyword();
                if (!MatchKeyword("FROM"))
                {
                    _position = start;
                    return false;
                }

                var source = ParseExpression();
                node.Arguments.Add(new LiteralNode { Position = _position, Value = field.ToUpperInvariant() });
                node.Arguments.Add(source);
                if (!MatchToken(")"))
                {
                    RecordError(ExpectedCloseAfterFunctionArguments);
                }

                return true;
            }
            default:
                return false;
        }
    }

    /// <summary>
    /// Parses GRAPH_TRAVERSE(table, start_node, relationship_column, max_depth [, strategy])
    /// </summary>
    private GraphTraverseNode ParseGraphTraverse()
    {
        var node = new GraphTraverseNode { Position = _position };

        try
        {
            if (!MatchKeyword("GRAPH_TRAVERSE"))
            {
                RecordError("Expected GRAPH_TRAVERSE keyword");
                return node;
            }

            if (!MatchToken("("))
            {
                RecordError("Expected ( after GRAPH_TRAVERSE");
                return node;
            }

            // Parse table name
            node.TableName = ConsumeIdentifier() ?? "";
            if (string.IsNullOrWhiteSpace(node.TableName))
            {
                RecordError("Expected table name in GRAPH_TRAVERSE");
            }

            if (!MatchToken(","))
            {
                RecordError("Expected , after table name");
                return node;
            }

            // Parse start node expression
            node.StartNode = ParseExpression();

            if (!MatchToken(","))
            {
                RecordError("Expected , after start node");
                return node;
            }

            // Parse relationship column name
            node.RelationshipColumn = ConsumeIdentifier() ?? "";
            if (string.IsNullOrWhiteSpace(node.RelationshipColumn))
            {
                RecordError("Expected relationship column name");
            }

            if (!MatchToken(","))
            {
                RecordError("Expected , after relationship column");
                return node;
            }

            // Parse max depth expression
            node.MaxDepth = ParseExpression();

            // Optional strategy parameter
            if (MatchToken(","))
            {
                var strategyToken = ConsumeIdentifier();
                if (strategyToken is not null)
                {
                    node.Strategy = strategyToken.Equals("DFS", StringComparison.OrdinalIgnoreCase) ? "DFS" : "BFS";
                }
            }

            if (!MatchToken(")"))
            {
                RecordError("Expected ) after GRAPH_TRAVERSE arguments");
            }
        }
        catch (Exception ex)
        {
            RecordError($"Error parsing GRAPH_TRAVERSE: {ex.Message}");
        }

        return node;
    }
}
