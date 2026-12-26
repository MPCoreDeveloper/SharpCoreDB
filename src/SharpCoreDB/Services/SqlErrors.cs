// <copyright file="SqlErrors.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

/// <summary>
/// The messages a SQL statement fails with, worded as SQLite words them, so a caller that matches SQLite's text (a
/// migration tool, an ORM's error translation) reads the same message from either engine.
/// </summary>
internal static class SqlErrors
{
    /// <summary>A SELECT, INSERT, UPDATE or DELETE that names a table the database does not have.</summary>
    /// <param name="table">The table name as the statement wrote it.</param>
    /// <returns>SQLite's message (<c>no such table: name</c>) or PostgreSQL's (<c>relation "name" does not exist</c>).</returns>
    internal static string NoSuchTable(string table)
    {
        if (SqlScalarExpression.IsPostgresProfileActive)
        {
            return $"relation \"{table}\" does not exist";
        }

        return SqlScalarExpression.IsTSqlProfileActive
            ? $"Invalid object name '{table}'."
            : $"no such table: {table}";
    }

    /// <summary>A statement that names a column the table does not have.</summary>
    /// <param name="column">The column name as the statement wrote it.</param>
    /// <returns>The active profile's message.</returns>
    internal static string NoSuchColumn(string column)
    {
        if (SqlScalarExpression.IsPostgresProfileActive)
        {
            return $"column \"{column}\" does not exist";
        }

        return SqlScalarExpression.IsTSqlProfileActive
            ? $"Invalid column name '{BareColumnName(column)}'."
            : $"no such column: {column}";
    }

    /// <summary>
    /// SQL Server prints a missing column's own name without the qualifier the statement wrote — verified against a
    /// live SQL Server 2022: <c>SELECT t.nope FROM t</c> is <c>Invalid column name 'nope'.</c> (issue #942 probes).
    /// </summary>
    /// <param name="column">The column as the statement wrote it.</param>
    /// <returns>The bare column name.</returns>
    private static string BareColumnName(string column)
    {
        int dot = column.LastIndexOf('.');
        if (dot < 0 || dot == column.Length - 1)
        {
            return column;
        }

        string bare = column[(dot + 1)..].Trim('[', ']', '"', '`');
        return bare.Length == 0 ? column : bare;
    }
}
