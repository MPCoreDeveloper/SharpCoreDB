// <copyright file="LogText.cs" company="MPCoreDeveloper">
// Copyright (c) MPCoreDeveloper. All rights reserved.
// </copyright>

namespace SharpCoreDB.Server.Core;

/// <summary>
/// Makes a request-derived value safe to put into a log line.
/// </summary>
/// <remarks>
/// Every value that reaches a log line from a caller — a tenant key, a database name, a principal (login name), an
/// operation id, a path — can carry a line break, and a line break forges a second, convincing log entry
/// (<c>admin\n[INF] Grant changed for tenant admin</c> looks like a real server event). This is the
/// <c>cs/log-forging</c> class (CWE-117).
/// <para>
/// There is one resolver for it rather than a copy per file: the store keeps the exact value, the log keeps one
/// printable line. The strip is a <see cref="string.Replace(string, string)"/> chain on purpose — that is the shape
/// the CodeQL query recognises as a sanitizer, so a new log site stays clean when it calls this.
/// </para>
/// </remarks>
public static class LogText
{
    /// <summary>
    /// Reduces a value to one printable line for logging.
    /// </summary>
    /// <param name="value">The value that may come from a caller.</param>
    /// <returns>The value without carriage returns or line feeds; an empty string for <c>null</c>.</returns>
    public static string OneLine(string? value) =>
        (value ?? string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty);
}
