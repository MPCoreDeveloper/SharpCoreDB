// <copyright file="CompiledWherePredicate.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.DataStructures;

using System;
using System.Collections.Generic;
using SharpCoreDB.Services;

/// <summary>
/// Compiles a WHERE clause once into a <see cref="StructRow"/> predicate, so a filtered StructRow scan no longer
/// re-tokenizes the predicate per row nor materialises a per-row dictionary of every column. Unsupported shapes
/// (LIKE/BETWEEN/GLOB, IN lists, computed operands, non-Binary collations, truth tests) return null and the caller
/// falls back to the general evaluator. Built from plain closures (no Expression.Compile) to stay AOT-safe.
/// </summary>
internal static class CompiledWherePredicate
{
    private const int MaxDepth = 16;

    public static Func<StructRow, bool>? TryCompile(string? where, Table table)
    {
        if (string.IsNullOrWhiteSpace(where))
        {
            return static _ => true;
        }

        return TryCompileNode(where.Trim(), table, 0);
    }

    private static Func<StructRow, bool>? TryCompileNode(string where, Table table, int depth)
    {
        if (depth > MaxDepth)
        {
            return null;
        }

        string stripped = SqlInPredicate.StripOuterParentheses(where);

        if (SqlInPredicate.TryParseNot(stripped, out var negatedInner))
        {
            var inner = TryCompileNode(negatedInner, table, depth + 1);
            return inner is null ? null : row => !inner(row);
        }

        if (!stripped.Contains("BETWEEN", StringComparison.OrdinalIgnoreCase))
        {
            var orParts = SqlInPredicate.SplitTopLevelLogical(stripped, "OR");
            if (orParts.Count > 1)
            {
                return CompileMany(orParts, table, depth, any: true);
            }

            var andParts = SqlInPredicate.SplitTopLevelLogical(stripped, "AND");
            if (andParts.Count > 1)
            {
                return CompileMany(andParts, table, depth, any: false);
            }
        }

        return TryCompileLeaf(SqlLiteralScanner.SplitTopLevelWhitespace(stripped), table);
    }

    private static Func<StructRow, bool>? CompileMany(List<string> parts, Table table, int depth, bool any)
    {
        var children = new Func<StructRow, bool>[parts.Count];
        for (int i = 0; i < parts.Count; i++)
        {
            var child = TryCompileNode(parts[i], table, depth + 1);
            if (child is null)
            {
                return null;
            }

            children[i] = child;
        }

        if (any)
        {
            return row =>
            {
                foreach (var child in children)
                {
                    if (child(row)) return true;
                }

                return false;
            };
        }

        return row =>
        {
            foreach (var child in children)
            {
                if (!child(row)) return false;
            }

            return true;
        };
    }

    private static Func<StructRow, bool>? TryCompileLeaf(List<string> parts, Table table)
    {
        if (parts.Count < 3)
        {
            return null; // truth test / bare column / MATCH(...) — general evaluator
        }

        int colIdx = ResolveColumnIndex(parts[0], table);
        if (colIdx < 0)
        {
            return null; // computed operand or unknown column
        }

        if (parts[1].Equals("IS", StringComparison.OrdinalIgnoreCase))
        {
            if (parts[2].Equals("NULL", StringComparison.OrdinalIgnoreCase))
            {
                return row => row.IsNull(colIdx);
            }

            return null;
        }

        string op = parts[1];
        if (op is not ("=" or "!=" or "<>" or ">" or "<" or ">=" or "<="))
        {
            return null;
        }

        if (table.ColumnTypes[colIdx] == DataType.String)
        {
            var collation = colIdx < table.ColumnCollations.Count ? table.ColumnCollations[colIdx] : CollationType.Binary;
            if (collation != CollationType.Binary)
            {
                return null;
            }
        }

        object literal = SqlScalarExpression.ParseComparisonLiteral(parts[2]);
        int capturedIdx = colIdx;
        string capturedOp = op;

        return row =>
        {
            object value = row.GetValueBoxed(capturedIdx);
            if (value is null or DBNull)
            {
                return false; // NULL never satisfies a comparison (UNKNOWN)
            }

            if (!SqlScalarExpression.TryCompareWithAffinity(
                    value,
                    SqlScalarExpression.InferAffinityFromValue(value),
                    literal,
                    SqlScalarExpression.CompareAffinity.None,
                    noCase: false,
                    out int comparison))
            {
                return false;
            }

            return capturedOp switch
            {
                "=" => comparison == 0,
                "!=" or "<>" => comparison != 0,
                ">" => comparison > 0,
                "<" => comparison < 0,
                ">=" => comparison >= 0,
                "<=" => comparison <= 0,
                _ => true,
            };
        };
    }

    private static int ResolveColumnIndex(string token, Table table)
    {
        var name = token.Trim('"', '[', ']', '`');
        int dotIdx = name.LastIndexOf('.');
        if (dotIdx >= 0 && dotIdx < name.Length - 1)
        {
            name = name[(dotIdx + 1)..].Trim('"', '[', ']', '`');
        }

        return table.Columns.IndexOf(name);
    }
}
