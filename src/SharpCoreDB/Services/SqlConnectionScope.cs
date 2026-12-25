// <copyright file="SqlConnectionScope.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using System.Threading;

namespace SharpCoreDB.Services;

/// <summary>
/// The connection a command is running for (issue #923 follow-up): SQLite's <c>changes()</c> belongs to the
/// <b>connection</b>, not to the thread, and one engine is shared by every connection in the process
/// (<see cref="SharedDatabasePool"/>), so the engine has to be told which connection is asking.
/// <para>
/// The provider sets its connection object for the duration of a command (<see cref="Begin"/>), and
/// <see cref="SqlParser.LastChanges"/> keeps one counter per token in that scope beside its per-thread fallback:
/// <c>SELECT CHANGES()</c> then answers the DML that connection ran — also when that ran on another thread after an
/// <c>await</c>, where a per-thread counter reads zero — and two connections on one engine answer their own counts.
/// A caller that reaches the engine directly (<c>IDatabase.ExecuteSQL</c> with no provider) has no token and keeps the
/// per-thread behaviour.
/// </para>
/// </summary>
internal static class SqlConnectionScope
{
    private static readonly AsyncLocal<object?> CurrentToken = new();

    /// <summary>Gets the token of the connection the current command runs for, or <see langword="null"/>.</summary>
    public static object? Current => CurrentToken.Value;

    /// <summary>
    /// Makes <paramref name="connection"/> the current command's connection until the returned scope is disposed —
    /// including across the awaits of an async command, because the token travels in the execution context.
    /// </summary>
    /// <param name="connection">The provider's connection object (the token; any reference works).</param>
    /// <returns>The scope, which restores the enclosing token when disposed.</returns>
    public static Scope Begin(object? connection)
    {
        var previous = CurrentToken.Value;
        CurrentToken.Value = connection;
        return new Scope(previous);
    }

    /// <summary>Restores the token that was current before <see cref="Begin"/>.</summary>
    internal readonly struct Scope : IDisposable
    {
        private readonly object? _previous;

        /// <summary>Initializes a scope that restores <paramref name="previous"/>.</summary>
        /// <param name="previous">The token to restore.</param>
        public Scope(object? previous) => _previous = previous;

        /// <inheritdoc />
        public void Dispose() => CurrentToken.Value = _previous;
    }
}
