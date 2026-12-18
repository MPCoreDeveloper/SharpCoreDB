// <copyright file="EnhancedSqlParser.Window.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;

/// <summary>
/// EnhancedSqlParser - window functions: <c>f(…) [FILTER (WHERE …)] OVER (window)</c>, <c>OVER name</c>, and the
/// <c>WINDOW name AS (window), …</c> clause of a SELECT.
/// </summary>
public partial class EnhancedSqlParser
{
    /// <summary>
    /// Reads what may follow a function call: <c>FILTER (WHERE …)</c> and <c>OVER …</c>, which make it a window function.
    /// A call followed by neither is returned as it is.
    /// </summary>
    /// <param name="call">The function call just read.</param>
    /// <returns>The window function, or <paramref name="call"/>.</returns>
    private ExpressionNode ParseWindowSuffix(FunctionCallNode call)
    {
        int start = _position;
        ExpressionNode? filter = null;
        if (MatchKeyword("FILTER"))
        {
            if (!MatchToken("(") || !MatchKeyword("WHERE"))
            {
                RecordError("Expected (WHERE after FILTER");
                return call;
            }

            filter = ParseExpression();
            if (!MatchToken(")"))
            {
                RecordError("Expected ) after FILTER clause");
            }
        }

        if (!MatchKeyword("OVER"))
        {
            if (filter is not null)
            {
                RecordError("FILTER is supported only on a window function (with OVER)");
            }

            return call;
        }

        return new WindowFunctionNode { Position = start, Call = call, Filter = filter, Window = ParseWindowAfterOver() };
    }

    /// <summary>Reads the window after OVER: a name, or a definition in parentheses.</summary>
    private WindowSpecification ParseWindowAfterOver()
    {
        if (!MatchToken("("))
        {
            var name = ConsumeIdentifier();
            if (name is null)
            {
                RecordError("Expected a window name or ( after OVER");
            }

            return new WindowSpecification { BaseName = name };
        }

        var window = ParseWindowSpecification();
        if (!MatchToken(")"))
        {
            RecordError("Expected ) after window definition");
        }

        return window;
    }

    /// <summary>Reads <c>[base] [PARTITION BY …] [ORDER BY …] [frame]</c>, inside the window's parentheses.</summary>
    private WindowSpecification ParseWindowSpecification()
    {
        var window = new WindowSpecification();
        if (PeekKeyword()?.ToUpperInvariant() is not null and not ("PARTITION" or "ORDER" or "ROWS" or "RANGE" or "GROUPS"))
        {
            window.BaseName = ConsumeIdentifier();
        }

        if (MatchKeyword("PARTITION"))
        {
            ExpectKeyword("BY", "PARTITION");
            do
            {
                window.PartitionBy.Add(ParseExpression());
            }
            while (MatchToken(","));
        }

        if (MatchKeyword("ORDER"))
        {
            ExpectKeyword("BY", "ORDER");
            do
            {
                window.OrderBy.Add(ParseWindowOrderTerm());
            }
            while (MatchToken(","));
        }

        window.Frame = ParseWindowFrame();
        return window;
    }

    /// <summary>Reads one ORDER BY term of a window: an expression, ASC or DESC, and NULLS FIRST or LAST.</summary>
    private WindowOrderTerm ParseWindowOrderTerm()
    {
        var expression = ParseExpression();
        bool ascending = !MatchKeyword("DESC");
        if (ascending)
        {
            MatchKeyword("ASC");
        }

        bool? nullsFirst = null;
        if (MatchKeyword("NULLS"))
        {
            nullsFirst = MatchKeyword("FIRST");
            if (nullsFirst == false && !MatchKeyword("LAST"))
            {
                RecordError("Expected FIRST or LAST after NULLS");
            }
        }

        return new WindowOrderTerm(expression, ascending, nullsFirst);
    }

    /// <summary>Reads <c>ROWS|RANGE|GROUPS [BETWEEN] bound [AND bound] [EXCLUDE …]</c>, or returns null when none is written.</summary>
    private WindowFrame? ParseWindowFrame()
    {
        WindowFrameUnit unit;
        if (MatchKeyword("ROWS"))
        {
            unit = WindowFrameUnit.Rows;
        }
        else if (MatchKeyword("RANGE"))
        {
            unit = WindowFrameUnit.Range;
        }
        else if (MatchKeyword("GROUPS"))
        {
            unit = WindowFrameUnit.Groups;
        }
        else
        {
            return null;
        }

        // A single bound is the frame's start; it ends at the current row.
        WindowFrameBound start;
        WindowFrameBound end = new(WindowFrameBoundKind.CurrentRow);
        if (MatchKeyword("BETWEEN"))
        {
            start = ParseWindowFrameBound();
            ExpectKeyword("AND", "the frame's first bound");
            end = ParseWindowFrameBound();
        }
        else
        {
            start = ParseWindowFrameBound();
        }

        return new WindowFrame(unit, start, end, ParseWindowFrameExclusion());
    }

    /// <summary>Reads one frame bound.</summary>
    private WindowFrameBound ParseWindowFrameBound()
    {
        if (MatchKeyword("UNBOUNDED"))
        {
            if (MatchKeyword("PRECEDING"))
            {
                return new WindowFrameBound(WindowFrameBoundKind.UnboundedPreceding);
            }

            ExpectKeyword("FOLLOWING", "UNBOUNDED");
            return new WindowFrameBound(WindowFrameBoundKind.UnboundedFollowing);
        }

        if (MatchKeyword("CURRENT"))
        {
            ExpectKeyword("ROW", "CURRENT");
            return new WindowFrameBound(WindowFrameBoundKind.CurrentRow);
        }

        var offset = ParseExpression();
        if (MatchKeyword("PRECEDING"))
        {
            return new WindowFrameBound(WindowFrameBoundKind.Preceding, offset);
        }

        ExpectKeyword("FOLLOWING", "a frame offset");
        return new WindowFrameBound(WindowFrameBoundKind.Following, offset);
    }

    /// <summary>Reads <c>EXCLUDE NO OTHERS|CURRENT ROW|GROUP|TIES</c>, or the default when none is written.</summary>
    private WindowFrameExclusion ParseWindowFrameExclusion()
    {
        if (!MatchKeyword("EXCLUDE"))
        {
            return WindowFrameExclusion.NoOthers;
        }

        if (MatchKeyword("NO"))
        {
            ExpectKeyword("OTHERS", "EXCLUDE NO");
            return WindowFrameExclusion.NoOthers;
        }

        if (MatchKeyword("CURRENT"))
        {
            ExpectKeyword("ROW", "EXCLUDE CURRENT");
            return WindowFrameExclusion.CurrentRow;
        }

        if (MatchKeyword("GROUP"))
        {
            return WindowFrameExclusion.Group;
        }

        ExpectKeyword("TIES", "EXCLUDE");
        return WindowFrameExclusion.Ties;
    }

    /// <summary>Reads the <c>WINDOW name AS (window), …</c> clause of a SELECT, after its keyword.</summary>
    private Dictionary<string, WindowSpecification> ParseWindowClause()
    {
        var windows = new Dictionary<string, WindowSpecification>(StringComparer.OrdinalIgnoreCase);
        do
        {
            var name = ConsumeIdentifier();
            if (name is null || !MatchKeyword("AS") || !MatchToken("("))
            {
                RecordError("Expected name AS ( in WINDOW clause");
                return windows;
            }

            var window = ParseWindowSpecification();
            if (!MatchToken(")"))
            {
                RecordError("Expected ) after window definition");
            }

            windows[name] = window;
        }
        while (MatchToken(","));

        return windows;
    }

    /// <summary>Whether the select item from here holds a window function: OVER at its top level.</summary>
    private bool ItemHasWindowCall()
    {
        int depth = 0;
        int i = _position;
        while (i < _sql.Length)
        {
            if (TrySkipQuotedOrParenthesis(ref i, ref depth, out bool itemEnded))
            {
                if (itemEnded)
                {
                    return false;
                }

                continue;
            }

            int end = i;
            while (end < _sql.Length && (char.IsLetterOrDigit(_sql[end]) || _sql[end] == '_'))
            {
                end++;
            }

            if (depth == 0 && TopLevelWordDecides(i, end, out bool isWindow))
            {
                return isWindow;
            }

            i = Math.Max(end, i + 1);
        }

        return false;
    }

    /// <summary>
    /// Steps <paramref name="i"/> past a quoted literal or identifier, or a parenthesis (counted in
    /// <paramref name="depth"/>). <paramref name="itemEnded"/> when a quote is not closed or a parenthesis closes the
    /// enclosing list. <see langword="false"/> at anything else.
    /// </summary>
    private bool TrySkipQuotedOrParenthesis(ref int i, ref int depth, out bool itemEnded)
    {
        itemEnded = false;
        char c = _sql[i];
        if (c is '\'' or '"' or '`' or '[')
        {
            int close = _sql.IndexOf(c == '[' ? ']' : c, i + 1);
            itemEnded = close < 0;
            i = close + 1;
            return true;
        }

        if (c is '(' or ')')
        {
            depth += c == '(' ? 1 : -1;
            itemEnded = depth < 0;
            i++;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Whether the text from <paramref name="start"/> to <paramref name="end"/>, at the item's top level, settles the
    /// search: a comma or FROM ends the item (no window), OVER is a window. <paramref name="isWindow"/> says which.
    /// </summary>
    private bool TopLevelWordDecides(int start, int end, out bool isWindow)
    {
        isWindow = false;
        if (end == start)
        {
            return _sql[start] == ',';
        }

        var word = _sql.AsSpan(start, end - start);
        isWindow = word.Equals("OVER", StringComparison.OrdinalIgnoreCase);
        return isWindow || word.Equals("FROM", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Records an error unless <paramref name="keyword"/> comes next.</summary>
    private void ExpectKeyword(string keyword, string after)
    {
        if (!MatchKeyword(keyword))
        {
            RecordError($"Expected {keyword} after {after}");
        }
    }
}
