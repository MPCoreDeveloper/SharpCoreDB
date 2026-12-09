// <copyright file="CapturingLogger.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.Server.IntegrationTests;

using Microsoft.Extensions.Logging;

/// <summary>
/// An <see cref="ILogger{T}"/> that keeps the formatted messages so a test can inspect what would be written.
/// </summary>
/// <typeparam name="T">The category the logger is created for.</typeparam>
internal sealed class CapturingLogger<T> : ILogger<T>
{
    /// <summary>
    /// Gets the formatted messages, in the order they were logged.
    /// </summary>
    public List<string> Messages { get; } = [];

    /// <inheritdoc />
    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    /// <inheritdoc />
    public bool IsEnabled(LogLevel logLevel) => true;

    /// <inheritdoc />
    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        ArgumentNullException.ThrowIfNull(formatter);
        Messages.Add(formatter(state, exception));
    }
}
