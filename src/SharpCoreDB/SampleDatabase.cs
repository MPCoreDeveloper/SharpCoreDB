// <copyright file="SampleDatabase.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB;

using System;
using System.Collections.Generic;
using System.Globalization;
using SharpCoreDB.Interfaces;

/// <summary>
/// Builds one small, documented database so every tool can be tested against the same thing (issue #676 item 8).
/// <para>
/// Call <see cref="Seed"/> once on an open database — in either storage layout — and it holds two tables, a unique index,
/// a plain index, a foreign-key-style relationship, a view, a stored procedure, a vector column with rows in it, and a
/// row-level key. The row counts and the expected query answers are pinned by
/// <c>SampleDatabaseTests</c>, so a tool that shows something different is showing a real difference.
/// </para>
/// </summary>
public static class SampleDatabase
{
    /// <summary>Name of the sample's author table.</summary>
    public const string AuthorsTable = "authors";

    /// <summary>Name of the sample's book table, which carries the vector column.</summary>
    public const string BooksTable = "books";

    /// <summary>Name of the sample's view.</summary>
    public const string RecentLoansView = "recent_loans";

    /// <summary>Name of the sample's stored procedure.</summary>
    public const string BooksByAuthorProcedure = "books_by_author";

    /// <summary>
    /// Seeds <paramref name="database"/> with the sample. Idempotent: every statement uses <c>IF NOT EXISTS</c> or an
    /// upsert-free form, so seeding an already-seeded database changes nothing and leaves the existing rows alone.
    /// </summary>
    /// <param name="database">An open database; both the single-file and the directory layout work.</param>
    /// <returns>The object names the sample created, for a caller that wants to show them.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="database"/> is null.</exception>
    public static IReadOnlyList<string> Seed(IDatabase database)
    {
        ArgumentNullException.ThrowIfNull(database);

        foreach (var statement in SchemaStatements)
        {
            database.ExecuteSQL(statement);
        }

        // Rows are written only when their table is empty: `INSERT OR IGNORE` is not part of the statement router's
        // dialect today, and re-seeding must not fail on the primary key it wrote a moment ago.
        if (CountRows(database, AuthorsTable) == 0)
        {
            foreach (var statement in AuthorRows)
            {
                database.ExecuteSQL(statement);
            }
        }

        if (CountRows(database, BooksTable) == 0)
        {
            foreach (var statement in BookRows)
            {
                database.ExecuteSQL(statement);
            }
        }

        return Objects;
    }

    /// <summary>Counts the rows of one sample table.</summary>
    /// <param name="database">The database.</param>
    /// <param name="table">The table name.</param>
    /// <returns>The row count.</returns>
    private static long CountRows(IDatabase database, string table) =>
        Convert.ToInt64(database.ExecuteQuery($"SELECT COUNT(*) AS cnt FROM {table}")[0]["cnt"], CultureInfo.InvariantCulture);

    /// <summary>The objects the sample defines, in the order they are created.</summary>
    private static readonly string[] Objects =
    [
        AuthorsTable,
        BooksTable,
        "ux_authors_name",
        "ix_books_author_id",
        RecentLoansView,
        BooksByAuthorProcedure,
    ];

    /// <summary>
    /// The sample's DDL. Kept as plain SQL, in one place, so a tool author can read exactly what the sample is — and so
    /// the sample exercises the documented dialect rather than a private API.
    /// </summary>
    private static readonly string[] SchemaStatements =
    [
        // A key, a NOT NULL and a plain column.
        "CREATE TABLE IF NOT EXISTS authors (id INTEGER PRIMARY KEY, name TEXT NOT NULL, country TEXT)",

        // A foreign-key-style relationship, a real, a date and a vector column: the shapes a schema tool renders.
        "CREATE TABLE IF NOT EXISTS books (id INTEGER PRIMARY KEY, author_id INTEGER NOT NULL, title TEXT NOT NULL, " +
        "price REAL, published_on DATETIME, embedding VECTOR(3))",

        // A unique index and a plain one, so `GetSchema("Indexes")` and information_schema have something to report.
        "CREATE UNIQUE INDEX IF NOT EXISTS ux_authors_name ON authors(name)",
        "CREATE INDEX IF NOT EXISTS ix_books_author_id ON books(author_id)",

        // A view and a procedure: the two catalogue objects a tool tends to forget.
        "CREATE VIEW IF NOT EXISTS recent_loans AS SELECT title, published_on FROM books",
        "CREATE PROCEDURE " + BooksByAuthorProcedure + " @author_id INTEGER BEGIN " +
        "SELECT title FROM books WHERE author_id = @author_id END",
    ];

    /// <summary>The two author rows.</summary>
    private static readonly string[] AuthorRows =
    [
        "INSERT INTO authors (id, name, country) VALUES (1, 'Ursula K. Le Guin', 'US')",
        "INSERT INTO authors (id, name, country) VALUES (2, 'Italo Calvino', 'IT')",
    ];

    /// <summary>The three book rows, each with a unit vector so a vector search has something to rank.</summary>
    private static readonly string[] BookRows =
    [
        "INSERT INTO books (id, author_id, title, price, published_on, embedding) " +
        "VALUES (1, 1, 'The Dispossessed', 9.99, '1974-05-01', [1, 0, 0])",
        "INSERT INTO books (id, author_id, title, price, published_on, embedding) " +
        "VALUES (2, 1, 'The Left Hand of Darkness', 11.5, '1969-03-01', [0, 1, 0])",
        "INSERT INTO books (id, author_id, title, price, published_on, embedding) " +
        "VALUES (3, 2, 'Invisible Cities', 8.25, '1972-11-01', [0, 0, 1])",
    ];
}
