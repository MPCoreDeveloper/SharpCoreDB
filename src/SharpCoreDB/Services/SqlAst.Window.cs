// <copyright file="SqlAst.Window.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System.Collections.Generic;

/// <summary>
/// A window function call: <c>ROW_NUMBER() OVER (PARTITION BY … ORDER BY …)</c>, <c>SUM(x) FILTER (WHERE …) OVER w</c>.
/// It is an expression, so it can stand inside one (<c>id * 10 + ROW_NUMBER() OVER (…)</c>).
/// </summary>
public class WindowFunctionNode : ExpressionNode
{
    /// <summary>Gets or sets the function and its arguments.</summary>
    public FunctionCallNode Call { get; set; } = new();

    /// <summary>Gets or sets the rows an aggregate reads (<c>FILTER (WHERE …)</c>), or null for every row of its frame.</summary>
    public ExpressionNode? Filter { get; set; }

    /// <summary>Gets or sets the window: written in place, or naming one of the statement's <c>WINDOW</c> clause.</summary>
    public WindowSpecification Window { get; set; } = new();

    /// <inheritdoc />
    public override TResult Accept<TResult>(ISqlVisitor<TResult> visitor) => visitor.VisitWindowFunction(this);
}

/// <summary>
/// A window: <c>[base] [PARTITION BY …] [ORDER BY …] [frame]</c>. A bare name (<c>OVER w</c>) is a window with only a base.
/// </summary>
public class WindowSpecification
{
    /// <summary>Gets or sets the name of a window of the <c>WINDOW</c> clause this one extends, or null.</summary>
    public string? BaseName { get; set; }

    /// <summary>Gets or sets the partitioning expressions.</summary>
    public List<ExpressionNode> PartitionBy { get; set; } = [];

    /// <summary>Gets or sets the ordering terms.</summary>
    public List<WindowOrderTerm> OrderBy { get; set; } = [];

    /// <summary>Gets or sets the frame, or null for the default frame.</summary>
    public WindowFrame? Frame { get; set; }
}

/// <summary>One ORDER BY term of a window.</summary>
/// <param name="Expression">The sort key.</param>
/// <param name="Ascending">Whether the key sorts ascending.</param>
/// <param name="NullsFirst">Whether NULLs sort first; null for SQLite's default (first ascending, last descending).</param>
public sealed record WindowOrderTerm(ExpressionNode Expression, bool Ascending, bool? NullsFirst);

/// <summary>The unit a window frame counts in.</summary>
public enum WindowFrameUnit
{
    /// <summary>Rows.</summary>
    Rows,

    /// <summary>Values of the single ORDER BY key; the current row's peers are all current.</summary>
    Range,

    /// <summary>Groups of peers.</summary>
    Groups,
}

/// <summary>The kind of one bound of a window frame.</summary>
public enum WindowFrameBoundKind
{
    /// <summary><c>UNBOUNDED PRECEDING</c>.</summary>
    UnboundedPreceding,

    /// <summary><c>n PRECEDING</c>.</summary>
    Preceding,

    /// <summary><c>CURRENT ROW</c>.</summary>
    CurrentRow,

    /// <summary><c>n FOLLOWING</c>.</summary>
    Following,

    /// <summary><c>UNBOUNDED FOLLOWING</c>.</summary>
    UnboundedFollowing,
}

/// <summary>What a frame leaves out around the current row.</summary>
public enum WindowFrameExclusion
{
    /// <summary><c>EXCLUDE NO OTHERS</c>, the default.</summary>
    NoOthers,

    /// <summary><c>EXCLUDE CURRENT ROW</c>.</summary>
    CurrentRow,

    /// <summary><c>EXCLUDE GROUP</c>: the current row and its peers.</summary>
    Group,

    /// <summary><c>EXCLUDE TIES</c>: the current row's peers, but not the row.</summary>
    Ties,
}

/// <summary>One bound of a window frame.</summary>
/// <param name="Kind">The bound's kind.</param>
/// <param name="Offset">The offset of <c>n PRECEDING</c> or <c>n FOLLOWING</c>, else null.</param>
public sealed record WindowFrameBound(WindowFrameBoundKind Kind, ExpressionNode? Offset = null);

/// <summary>A window frame: <c>ROWS|RANGE|GROUPS BETWEEN start AND end [EXCLUDE …]</c>.</summary>
/// <param name="Unit">The unit the bounds count in.</param>
/// <param name="Start">The first bound.</param>
/// <param name="End">The last bound.</param>
/// <param name="Exclusion">What the frame leaves out.</param>
public sealed record WindowFrame(WindowFrameUnit Unit, WindowFrameBound Start, WindowFrameBound End, WindowFrameExclusion Exclusion);
