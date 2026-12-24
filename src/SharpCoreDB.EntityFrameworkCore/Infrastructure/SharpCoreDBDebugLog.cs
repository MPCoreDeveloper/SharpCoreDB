namespace SharpCoreDB.EntityFrameworkCore;

/// <summary>
/// Best-effort file logging used by the provider's diagnostic traces. The traces are optional: a locked or
/// unavailable log file (shared log paths across parallel test contexts) must never fail a database operation,
/// so the writes are serialized inside the process and I/O failures are swallowed.
/// </summary>
internal static class SharpCoreDBDebugLog
{
    private static readonly System.Threading.Lock Gate = new();

    /// <summary>Appends <paramref name="contents"/> to <paramref name="path"/>, ignoring I/O failures.</summary>
    /// <param name="path">The diagnostic log file path.</param>
    /// <param name="contents">The text to append.</param>
    public static void TryAppend(string path, string contents)
    {
        try
        {
            lock (Gate)
            {
                System.IO.File.AppendAllText(path, contents);
            }
        }
        catch (System.IO.IOException)
        {
            // Diagnostic logging is best-effort.
        }
        catch (UnauthorizedAccessException)
        {
            // Diagnostic logging is best-effort.
        }
    }
}
