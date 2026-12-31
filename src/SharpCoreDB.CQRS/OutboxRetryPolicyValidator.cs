// <copyright file="OutboxRetryPolicyValidator.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.CQRS;

/// <summary>
/// Shared validation for outbox retry policy so in-memory and persistent stores accept the same configurations (#1202).
/// </summary>
internal static class OutboxRetryPolicyValidator
{
    /// <summary>Validates and returns the retry policy.</summary>
    public static OutboxRetryPolicyOptions Validate(OutboxRetryPolicyOptions? retryPolicy)
    {
        var options = retryPolicy ?? new OutboxRetryPolicyOptions();

        if (options.BaseDelay <= TimeSpan.Zero)
        {
            throw new ArgumentException("OutboxRetryPolicyOptions.BaseDelay must be greater than zero.", nameof(retryPolicy));
        }

        if (options.MaxDelay <= TimeSpan.Zero)
        {
            throw new ArgumentException("OutboxRetryPolicyOptions.MaxDelay must be greater than zero.", nameof(retryPolicy));
        }

        if (options.MaxAttempts <= 0)
        {
            throw new ArgumentException("OutboxRetryPolicyOptions.MaxAttempts must be greater than zero.", nameof(retryPolicy));
        }

        options.DeadLetterTableName = ValidateTableName(options.DeadLetterTableName);
        return options;
    }

    /// <summary>Validates an SQL table identifier used by the outbox.</summary>
    public static string ValidateTableName(string tableName)
    {
        if (string.IsNullOrWhiteSpace(tableName))
        {
            throw new ArgumentException("Table name cannot be null or whitespace.", nameof(tableName));
        }

        foreach (var character in tableName)
        {
            if (!char.IsLetterOrDigit(character) && character != '_')
            {
                throw new ArgumentException("Table name can only contain letters, digits, and underscore.", nameof(tableName));
            }
        }

        return tableName;
    }
}
