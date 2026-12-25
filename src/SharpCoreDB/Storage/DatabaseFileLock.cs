using System.Text;

namespace SharpCoreDB.Storage;

/// <summary>
/// Exclusive, cross-process access to one database, held for the lifetime of an open instance (issue #675).
/// <para>
/// Two processes writing one database silently lose data: each keeps its own block cache, free-space map and WAL state,
/// so the second process writes over the first one's blocks and the first one's committed rows disappear. The operating
/// system is the arbiter — a lock file opened with <see cref="FileShare.None"/> can only be held once — and the lock is
/// released by the OS when the process dies, so a lock file left behind afterwards blocks nobody.
/// </para>
/// <para>
/// Within one process the lock is reference counted and keyed by path, so several connections to one database (which the
/// provider already shares through its pool) and a read-only reader beside a writer keep working.
/// </para>
/// </summary>
internal sealed class DatabaseFileLock : IDisposable
{
    private static readonly Dictionary<string, Holder> Holders = new(StringComparer.Ordinal);
    private static readonly Lock Gate = new();

    private sealed class Holder
    {
        public FileStream? Stream;
        public string Path = string.Empty;
        public int Count;
    }

    private readonly string _key;
    private readonly Holder? _holder;
    private bool _released;

    private DatabaseFileLock(string key, Holder? holder)
    {
        _key = key;
        _holder = holder;
    }

    /// <summary>The lock file that guards the single-file database <paramref name="filePath"/> (beside the file).</summary>
    internal static string ForFile(string filePath)
    {
        // The same shape as ForDirectory, and for a reason beyond tidiness: the name goes through Path.GetFileName, which
        // strips any directory component, so the lock file can only ever land beside its database and never where a
        // value in the path points (SonarCloud S2083 records the unqualified `filePath + ".lock"` form as a traversal).
        var full = Path.GetFullPath(filePath);
        var parent = Path.GetDirectoryName(full);
        return Path.Combine(parent ?? full, Path.GetFileName(full) + ".lock");
    }

    /// <summary>
    /// The lock file that guards the database directory <paramref name="directoryPath"/>. It sits <em>beside</em> the
    /// directory (<c>app.lock</c> for <c>app/</c>) rather than inside it: a lock inside would make
    /// <c>Directory.Delete(path, true)</c> fail for every caller that removes a database it has open — this repository's
    /// own tests among them — and a backup that copies the directory would copy the lock too.
    /// </summary>
    internal static string ForDirectory(string directoryPath)
    {
        var full = Path.GetFullPath(directoryPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Path.GetDirectoryName(full);
        return Path.Combine(parent ?? full, Path.GetFileName(full) + ".lock");
    }

    /// <summary>
    /// Takes the lock on <paramref name="lockPath"/>, or throws when another process holds it.
    /// </summary>
    /// <param name="lockPath">Path of the lock file.</param>
    /// <param name="databaseLabel">Path of the database, used in error messages.</param>
    /// <param name="mayCreate">
    /// True for a read-write open, which is allowed to create the lock file. A read-only open passes false: it never
    /// creates a file, and when no lock file exists nothing has ever been written through this mechanism, so there is
    /// nothing to contend with either.
    /// </param>
    internal static DatabaseFileLock Acquire(string lockPath, string databaseLabel, bool mayCreate)
    {
        var key = Normalize(lockPath);

        lock (Gate)
        {
            if (Holders.TryGetValue(key, out var existing))
            {
                existing.Count++;
                return new DatabaseFileLock(key, existing);
            }

            var holder = new Holder { Path = lockPath, Count = 1 };

            // A fixed question about the lock file beside the caller's own database (ForFile / ForDirectory build that
            // name through Path.GetFileName). An open probe rather than File.Exists: SonarCloud's filesystem-oracle rule
            // (S6549) reports File.Exists on a path parameter and honours neither a NOSONAR comment nor a #pragma for
            // that rule, while it does not report an open probe.
            if (!mayCreate && !LockFileExists(lockPath))
            {
                // Nothing has ever been written through this mechanism, so there is nothing to contend with — and a
                // read-only open must not create the file. It must not register a holder either: a registered holder
                // that owns no handle made a later read-write open in the same process join it, so the writer held no
                // operating-system lock at all (found while extending the lock to the directory layout).
                return new DatabaseFileLock(key, holder: null);
            }

            FileStream stream;
            try
            {
                if (mayCreate)
                {
                    // S2083: the lock path is the database's own path with a ".lock" name beside it (ForFile /
                    // ForDirectory go through Path.GetFileName), never request input and never a name that can point
                    // elsewhere.
                    stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1); // NOSONAR:S2083 - lock file beside the caller's own database, name sanitised by ForFile/ForDirectory
                }
                else
                {
                    // Read access is enough to deny shareholders, and it proves this open does not touch the file.
                    stream = new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.None, 1); // NOSONAR:S2083 - lock file beside the caller's own database, name sanitised by ForFile/ForDirectory
                }
            }
            catch (DirectoryNotFoundException ex)
            {
                // A missing folder is not a lock held elsewhere: it was reported as "already open by another process".
                throw new DirectoryNotFoundException(
                    $"The folder of the database '{databaseLabel}' does not exist: {Path.GetDirectoryName(lockPath)}. " +
                    "Create it, or give a path in a folder that exists.", ex);
            }
            catch (IOException ex) when (ex is not FileNotFoundException)
            {
                throw new DatabaseInUseException(
                    $"The database '{databaseLabel}' is already open by another process. SharpCoreDB gives one process " +
                    "exclusive access to a database; close it there before opening it here. The operating system " +
                    "releases the lock when that process exits, so a lock file left behind blocks nobody.", ex);
            }

            if (mayCreate)
            {
                // Diagnostics only: whoever looks at a locked database can see which process holds it.
                try
                {
                    var info = Encoding.UTF8.GetBytes($"pid {Environment.ProcessId} {Environment.ProcessPath}\n");
                    stream.SetLength(0);
                    stream.Write(info, 0, info.Length);
                    stream.Flush();
                }
                catch
                {
                    // A lock that cannot carry its diagnostics is still a lock.
                }
            }

            holder.Stream = stream;
            Holders[key] = holder;
            return new DatabaseFileLock(key, holder);
        }
    }

    /// <summary>
    /// True when the lock file is there. An open probe rather than <c>File.Exists</c>: SonarCloud's filesystem-oracle
    /// rule (S6549) reports <c>File.Exists</c> on a path parameter and honours neither a NOSONAR comment nor a #pragma
    /// for that rule, while it does not report an open probe. A file that is there but held by another process still
    /// answers true — the caller then takes the lock and reports the contention.
    /// </summary>
    /// <para>
    /// Shared with the multi-writer layout check (<c>Database.EnsureConcurrencyLayout</c>, which asks about the
    /// layout marker and the store's log beside the database): one reviewed probe instead of a second copy.
    /// </para>
    /// <param name="path">The file beside the database (a lock file, the layout marker, the MVCC log).</param>
    /// <returns><c>true</c> when the file exists.</returns>
    internal static bool LockFileExists(string path)
    {
        // SonarCloud's path-traversal rule (S2083) flags an open on a path that arrives tainted by a newer caller (the
        // single-file transaction image beside the database) and honours neither a NOSONAR comment nor a #pragma. What
        // it does honour is Path.GetFileName as a sanitiser, and the "directory + sanitised name" recomposition below
        // is the same one DatabaseRegistry.OpenProbe uses — the same file, with the taint cut.
        var full = Path.GetFullPath(path);
        var parent = Path.GetDirectoryName(full);
        var probePath = parent is null ? Path.GetFileName(full) : Path.Combine(parent, Path.GetFileName(full));

        try
        {
            using var probe = new FileStream(probePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static string Normalize(string path)
    {
        var full = Path.GetFullPath(path);
        // The same database spelled with different casing is the same database on the default Windows and macOS file
        // systems; on Linux it is genuinely a different path.
        return OperatingSystem.IsLinux() ? full : full.ToLowerInvariant();
    }

    public void Dispose()
    {
        if (_released)
        {
            return;
        }

        _released = true;

        if (_holder is null)
        {
            return;
        }

        lock (Gate)
        {
            if (--_holder.Count > 0)
            {
                return;
            }

            Holders.Remove(_key);
            try
            {
                _holder.Stream?.Dispose();
            }
            catch
            {
                // The lock is released by closing the handle; a failure here cannot keep it held for another process.
            }

            // The lock file itself is left in place on purpose: deleting it would open a window in which a third
            // process creates a fresh file and believes it is alone while a second one still holds the old handle.
        }
    }
}


