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
    /// <returns>SQLite's message: <c>no such table: name</c>.</returns>
    internal static string NoSuchTable(string table) => $"no such table: {table}";
}
