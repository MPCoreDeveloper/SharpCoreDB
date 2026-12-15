namespace SharpCoreDB.Data.Provider;

/// <summary>
/// What went wrong, in a form a tool can branch on (issue #676 item 3).
/// <para>
/// Before this, reopening a protected database with no password and with a wrong password produced the same message
/// (<c>Failed to decrypt database metadata...</c>), so a tool could not say "this database needs a password"; the two
/// cases are now different <see cref="SharpCoreDBException.Code"/> values.
/// </para>
/// </summary>
public enum SharpCoreDBErrorCode
{
    /// <summary>No specific code was determined; treat the message as the explanation.</summary>
    Unknown = 0,

    /// <summary>The database is encrypted and no password was supplied.</summary>
    PasswordRequired = 1,

    /// <summary>A password was supplied and it does not open the database.</summary>
    PasswordIncorrect = 2,

    /// <summary>Another process holds the database; SharpCoreDB allows one writer per database.</summary>
    DatabaseInUse = 3,

    /// <summary>The database's format version is not the one this build reads.</summary>
    UnsupportedFormatVersion = 4,

    /// <summary>The path is not a SharpCoreDB database at all.</summary>
    NotADatabase = 5,

    /// <summary>A write was refused because the database was opened read-only.</summary>
    ReadOnlyViolation = 6,
}

/// <summary>
/// Exception thrown by the SharpCoreDB ADO.NET Data Provider.
/// </summary>
public class SharpCoreDBException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="SharpCoreDBException"/> class.
    /// </summary>
    public SharpCoreDBException()
        : base("An error occurred in the SharpCoreDB Data Provider.")
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SharpCoreDBException"/> class with a specified error message.
    /// </summary>
    /// <param name="message">The message that describes the error.</param>
    public SharpCoreDBException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SharpCoreDBException"/> class with a specified error message and
    /// inner exception.
    /// </summary>
    /// <param name="message">The message that describes the error.</param>
    /// <param name="innerException">The exception that caused this one.</param>
    public SharpCoreDBException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SharpCoreDBException"/> class with a code, so a caller can branch on
    /// the cause instead of on the message text (issue #676 item 3).
    /// </summary>
    /// <param name="message">The message that describes the error.</param>
    /// <param name="code">What went wrong.</param>
    /// <param name="innerException">The exception that caused this one, if any.</param>
    public SharpCoreDBException(string message, SharpCoreDBErrorCode code, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
    }

    /// <summary>
    /// Gets what went wrong, for a caller that branches on the cause rather than on the message text.
    /// </summary>
    public SharpCoreDBErrorCode Code { get; } = SharpCoreDBErrorCode.Unknown;
}