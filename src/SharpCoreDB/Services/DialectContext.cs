// <copyright file="DialectContext.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

/// <summary>
/// Session-scoped SQL dialect override (spec 010). The embedded/configured dialect is the default; a server session
/// may push a different implemented profile for its statements without reopening the shared database handle.
/// </summary>
public static class DialectContext
{
    private static readonly AsyncLocal<ScopeState?> State = new();

    /// <summary>Gets the dialect override active for the current execution scope, or none.</summary>
    public static SqlDialectKind? Current => State.Value?.Dialect;

    /// <summary>Gets the session key active for the current scope, when the caller supplied one.</summary>
    public static string? CurrentSessionKey => State.Value?.SessionKey;

    /// <summary>Returns <paramref name="configured"/> unless a session scope overrides it.</summary>
    public static SqlDialectKind Effective(SqlDialectKind configured) => State.Value?.Dialect ?? configured;

    /// <summary>Pushes a dialect (and optional session key) for the duration of the returned scope.</summary>
    public static IDisposable Push(SqlDialectKind dialect, string? sessionKey = null)
    {
        DialectProfile.EnsureImplemented(dialect);
        var previous = State.Value;
        State.Value = new ScopeState(dialect, sessionKey ?? previous?.SessionKey);
        return new Scope(previous);
    }

    private sealed record ScopeState(SqlDialectKind Dialect, string? SessionKey);

    private sealed class Scope(ScopeState? previous) : IDisposable
    {
        public void Dispose() => State.Value = previous;
    }
}
