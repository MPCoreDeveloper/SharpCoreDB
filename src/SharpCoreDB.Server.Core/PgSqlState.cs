// <copyright file="PgSqlState.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using SharpCoreDB.Services;
using SharpCoreDB.Storage.Mvcc;

namespace SharpCoreDB.Server.Core;

/// <summary>
/// The PostgreSQL SQLSTATE a failed statement is reported with on the wire (issue #980, outside review §1.5): the
/// PostgreSQL handler mapped only the busy/locked/conflict exceptions and answered every other failure with
/// <c>42601</c> (syntax error) — a duplicate key, a NOT NULL, CHECK or foreign-key violation and a missing table all
/// looked like a typo to the client. The engine's constraint failures are <see cref="InvalidOperationException"/>s with
/// a fixed wording per family (the typed exception family the review proposes is not there yet, so the wording of the
/// throw sites below is what this class maps), and the reference values are PostgreSQL 18's.
/// </summary>
internal static class PgSqlState
{
    /// <summary>SQLSTATE of a genuine syntax error (unknown statement, bad grammar).</summary>
    internal const string SyntaxError = "42601";

    /// <summary>SQLSTATE of a duplicate primary/unique key — PostgreSQL's <c>unique_violation</c>.</summary>
    internal const string UniqueViolation = "23505";

    /// <summary>SQLSTATE of a NULL written into a NOT NULL column — PostgreSQL's <c>not_null_violation</c>.</summary>
    internal const string NotNullViolation = "23502";

    /// <summary>SQLSTATE of a CHECK constraint violation — PostgreSQL's <c>check_violation</c>.</summary>
    internal const string CheckViolation = "23514";

    /// <summary>SQLSTATE of a foreign-key violation — PostgreSQL's <c>foreign_key_violation</c>.</summary>
    internal const string ForeignKeyViolation = "23503";

    /// <summary>SQLSTATE of a statement naming a table that does not exist — PostgreSQL's <c>undefined_table</c>.</summary>
    internal const string UndefinedTable = "42P01";

    /// <summary>SQLSTATE of the single-writer gate answering busy, or a row lock that could not be taken.</summary>
    internal const string LockNotAvailable = "55P03";

    /// <summary>SQLSTATE of another open transaction owning the row — PostgreSQL's <c>serialization_failure</c>.</summary>
    internal const string SerializationFailure = "40001";

    /// <summary>
    /// The SQLSTATE for a statement failure: the first exception in the chain that names one, else
    /// <see cref="SyntaxError"/> (the historical answer, kept for the shapes this class does not know).
    /// </summary>
    /// <param name="exception">The exception the statement raised.</param>
    /// <returns>A five-character SQLSTATE.</returns>
    internal static string From(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (FromType(current) is { } byType)
            {
                return byType;
            }

            if (FromMessage(current.Message) is { } byMessage)
            {
                return byMessage;
            }
        }

        return SyntaxError;
    }

    private static string? FromType(Exception exception) => exception switch
    {
        // Issue #564: the single-writer gate answered busy — PostgreSQL's lock_not_available.
        PgTransactionBusyException => LockNotAvailable,
        // Requirement R-CW (R6): a row-locking clause (NOWAIT, or the bounded wait running out) could not take the row.
        PgRowLockedException => LockNotAvailable,
        // Requirement R-CW (R4): another open transaction owns the row — PostgreSQL's serialization_failure.
        MvccWriteConflictException => SerializationFailure,
        SqlSyntaxException => SyntaxError,
        _ => null,
    };

    /// <summary>Maps the wording of the engine's constraint and missing-table throw sites.</summary>
    private static string? FromMessage(string message)
    {
        // Each pattern is the wording of one family of throw sites (issue #980):
        //  - "UNIQUE constraint failed: …" (Table.CRUD.cs, SingleFileTable.cs) and
        //    "Duplicate key value … violates unique constraint …" (Table.CRUD.cs, DatabaseIndex.cs)
        //  - "Column 'x' cannot be NULL" (Table.CRUD.cs, SingleFileTable.cs)
        //  - "CHECK constraint violation …" (Table.CRUD.cs, SingleFileTable.cs)
        //  - "… violates foreign key constraint …" (SqlForeignKeyEnforcement.cs)
        //  - "no such table: t" (SqlErrors.cs), "relation \"t\" does not exist" (SqlForeignKeyEnforcement.cs),
        //    "Table 't' does not exist" / "Table t does not exist" / "Table 't' not found" (DatabaseExtensions.cs,
        //    Database.Batch.cs)
        if (message.Contains("UNIQUE constraint failed", StringComparison.Ordinal)
            || message.Contains("violates unique constraint", StringComparison.Ordinal))
        {
            return UniqueViolation;
        }

        if (message.Contains("cannot be NULL", StringComparison.Ordinal))
        {
            return NotNullViolation;
        }

        if (message.Contains("CHECK constraint violation", StringComparison.Ordinal)
            || message.Contains("CHECK constraint failed", StringComparison.Ordinal))
        {
            return CheckViolation;
        }

        if (message.Contains("violates foreign key constraint", StringComparison.Ordinal)
            || message.Contains("FOREIGN KEY constraint failed", StringComparison.Ordinal))
        {
            return ForeignKeyViolation;
        }

        return IsUndefinedTable(message) ? UndefinedTable : null;
    }

    private static bool IsUndefinedTable(string message)
    {
        if (message.StartsWith("no such table:", StringComparison.Ordinal))
        {
            return true;
        }

        if (message.StartsWith("relation ", StringComparison.Ordinal)
            && message.EndsWith("does not exist", StringComparison.Ordinal))
        {
            return true;
        }

        return message.StartsWith("Table ", StringComparison.Ordinal)
            && (message.EndsWith(" does not exist", StringComparison.Ordinal)
                || message.EndsWith(" not found", StringComparison.Ordinal));
    }
}
