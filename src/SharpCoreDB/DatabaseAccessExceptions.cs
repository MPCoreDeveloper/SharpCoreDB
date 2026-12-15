// <copyright file="DatabaseAccessExceptions.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB;

using System;

/// <summary>
/// Thrown when a database is already open by another process (issue #676 item 3).
/// <para>
/// SharpCoreDB gives one process exclusive access to a database: two writers would each keep their own block cache and
/// overwrite each other's blocks. The type exists so a tool can say "somebody else has this file open" instead of
/// showing the operating system's sharing-violation text.
/// </para>
/// <para>
/// Derives from <see cref="InvalidOperationException"/> so every existing caller keeps working.
/// </para>
/// </summary>
public sealed class DatabaseInUseException : InvalidOperationException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="DatabaseInUseException"/> class.
    /// </summary>
    /// <param name="message">The error message, which names the database and the way out.</param>
    /// <param name="innerException">The sharing violation that caused it.</param>
    public DatabaseInUseException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Thrown when a database's metadata cannot be decrypted, which for a protected database means the password does not
/// open it (issue #676 item 3).
/// <para>
/// The engine always opens with <em>a</em> password, so it cannot tell "no password was given" from "the wrong password
/// was given" — the provider knows that and reports <c>PasswordRequired</c> or <c>PasswordIncorrect</c> from this type.
/// </para>
/// </summary>
public sealed class DatabasePasswordIncorrectException : InvalidOperationException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="DatabasePasswordIncorrectException"/> class.
    /// </summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The decryption failure that caused it, if any.</param>
    public DatabasePasswordIncorrectException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Thrown when a database's format version is not one this build can open (issue #676 item 3).
/// </summary>
public sealed class UnsupportedDatabaseFormatException : InvalidOperationException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="UnsupportedDatabaseFormatException"/> class.
    /// </summary>
    /// <param name="message">The error message.</param>
    /// <param name="formatVersion">The version found in the file, when known.</param>
    /// <param name="supportedVersion">The version this build reads, when known.</param>
    public UnsupportedDatabaseFormatException(string message, int? formatVersion = null, int? supportedVersion = null)
        : base(message)
    {
        FormatVersion = formatVersion;
        SupportedVersion = supportedVersion;
    }

    /// <summary>
    /// Gets the format version found in the file, when known.
    /// </summary>
    public int? FormatVersion { get; }

    /// <summary>
    /// Gets the format version this build reads, when known.
    /// </summary>
    public int? SupportedVersion { get; }
}

/// <summary>
/// Thrown when a write is refused because the database was opened read-only (issue #676 item 5).
/// </summary>
public sealed class ReadOnlyDatabaseException : InvalidOperationException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ReadOnlyDatabaseException"/> class.
    /// </summary>
    /// <param name="message">The error message, which names the refused operation.</param>
    public ReadOnlyDatabaseException(string message)
        : base(message)
    {
    }
}
