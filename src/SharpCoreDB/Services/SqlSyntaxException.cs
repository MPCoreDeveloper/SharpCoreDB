// <copyright file="SqlSyntaxException.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using System;

/// <summary>
/// Thrown when a statement could not be read in full: the parser understood a prefix and then met a token it does not
/// accept. Issue #685: the parser used to print <c>Unexpected trailing content</c> and run the part before it, so a
/// caller received a truncated result set with no error — an empty or wrong answer that looked like a real one.
/// <para>
/// Derives from <see cref="InvalidOperationException"/> on purpose: every caller that already treats a refused statement
/// as an invalid operation keeps working, and a tool that wants to tell "I cannot read this SQL" from "the data is
/// wrong" can catch this type. The offending text is in <see cref="RemainingText"/>; <see cref="Exception.Message"/>
/// names the position.
/// </para>
/// </summary>
public sealed class SqlSyntaxException : InvalidOperationException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SqlSyntaxException"/> class.
    /// </summary>
    /// <param name="message">The error message, which names the position the parser stopped at.</param>
    /// <param name="sql">The statement that could not be parsed.</param>
    /// <param name="remainingText">The text from the first unrecognised token to the end of the statement.</param>
    public SqlSyntaxException(string message, string sql, string? remainingText = null)
        : base(message)
    {
        Sql = sql;
        RemainingText = remainingText;
    }

    /// <summary>
    /// Gets the statement that could not be parsed.
    /// </summary>
    public string Sql { get; }

    /// <summary>
    /// Gets the text the parser could not read, or <see langword="null"/> when the failure was not a trailing-token one.
    /// </summary>
    public string? RemainingText { get; }
}
