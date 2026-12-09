// <copyright file="RequestLimits.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Server.Core;

/// <summary>
/// Request-shape limits shared by every server protocol surface. One source of truth so REST, gRPC and the
/// binary protocol cannot drift: a limit that exists on one transport and not the other is a hardening hole,
/// because the laxer transport is the one an attacker uses.
/// </summary>
/// <remarks>
/// The values are deliberately generous — a statement larger than 1 MiB is not a query, it is a payload — and
/// they exist so an oversized request is refused with a clear error instead of being buffered, parsed and
/// compiled. Kestrel's own request-body limit (30 MB by default) is a transport guard, not a statement guard.
/// </remarks>
public static class RequestLimits
{
    /// <summary>Maximum length, in characters, of a single SQL statement.</summary>
    public const int MaxStatementLength = 1_048_576;

    /// <summary>Maximum number of statements accepted in one batch request.</summary>
    public const int MaxBatchStatements = 1_000;

    /// <summary>Maximum combined length, in characters, of all statements in one batch request.</summary>
    public const int MaxBatchLength = 4 * MaxStatementLength;

    /// <summary>Error code returned when a statement exceeds <see cref="MaxStatementLength"/>.</summary>
    public const string StatementTooLongCode = "SQL_TOO_LONG";

    /// <summary>Error code returned when a batch exceeds <see cref="MaxBatchStatements"/>.</summary>
    public const string BatchTooLargeCode = "BATCH_TOO_LARGE";

    /// <summary>
    /// Gets whether <paramref name="sql"/> is within <see cref="MaxStatementLength"/>.
    /// </summary>
    /// <param name="sql">Statement text, possibly <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when the statement may be forwarded to the engine.</returns>
    public static bool IsStatementLengthAllowed(string? sql) =>
        sql is null || sql.Length <= MaxStatementLength;

    /// <summary>
    /// Gets whether a batch is within <see cref="MaxBatchStatements"/> and <see cref="MaxBatchLength"/>.
    /// </summary>
    /// <param name="statements">Batch statements, possibly <see langword="null"/>.</param>
    /// <returns><see langword="true"/> when the batch may be forwarded to the engine.</returns>
    public static bool IsBatchAllowed(string[]? statements)
    {
        if (statements is null || statements.Length > MaxBatchStatements)
        {
            return false;
        }

        var total = 0;
        foreach (var statement in statements)
        {
            if (!IsStatementLengthAllowed(statement))
            {
                return false;
            }

            total += statement?.Length ?? 0;
            if (total > MaxBatchLength)
            {
                return false;
            }
        }

        return true;
    }
}
