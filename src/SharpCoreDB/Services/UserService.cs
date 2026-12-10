// <copyright file="UserService.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using SharpCoreDB.Interfaces;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Security.Cryptography;

/// <summary>
/// Implementation of IUserService.
/// <para>
/// The credential logic — a per-user random 128-bit salt and a key derived through
/// <see cref="ICryptoService.DeriveKey"/> — lives here once. Where the document is stored is a
/// <see cref="IUserStoreBacking"/>: <c>users.json</c> for a directory database, a block of the file for a single-file one.
/// </para>
/// </summary>
public sealed class UserService : IUserService
{
    /// <summary>
    /// One gate per store document, shared by every handle in the process that opens the same database.
    /// </summary>
    /// <remarks>
    /// The user store is a single JSON document, so each operation is a read-modify-write of the <b>whole document</b>. Two
    /// handles each loaded their own copy at open, and the later write dropped the other's change: a user deleted through one
    /// handle came back on the next write from the other, and a rotated password silently reverted. A gate per document plus
    /// a re-read inside it makes one process serialized per database. This is not "last write wins" over a row — that is a
    /// legitimate policy — it is a lost update over a stale snapshot, which is not.
    /// Two <b>processes</b> are still last-writer-wins; that needs a lock outside the language (see the migration guide).
    /// </remarks>
    private static readonly ConcurrentDictionary<string, Lock> StoreGates = new(StringComparer.OrdinalIgnoreCase);

    private readonly ICryptoService crypto;
    private readonly IUserStoreBacking backing;
    private readonly Lock gate;
    private Dictionary<string, UserCredentials> users;

    /// <summary>
    /// Initializes a new instance of the <see cref="UserService"/> class for a directory database, whose user store is
    /// <c>users.json</c> beside the tables.
    /// </summary>
    /// <param name="crypto">The crypto service.</param>
    /// <param name="storage">The storage service, which encrypts the file.</param>
    /// <param name="dbPath">The database path.</param>
    public UserService(ICryptoService crypto, IStorage storage, string dbPath)
        : this(crypto, new FileUserStoreBacking(storage, dbPath))
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="UserService"/> class over an arbitrary backing store — how a
    /// single-file database keeps its users in a block of the file.
    /// </summary>
    /// <param name="crypto">The crypto service.</param>
    /// <param name="backing">Where the document lives.</param>
    internal UserService(ICryptoService crypto, IUserStoreBacking backing)
    {
        this.crypto = crypto ?? throw new ArgumentNullException(nameof(crypto));
        this.backing = backing ?? throw new ArgumentNullException(nameof(backing));
        this.gate = StoreGates.GetOrAdd(backing.Identity, static _ => new Lock());
        this.users = LoadUsers(this.backing);
    }

    /// <summary>Re-reads the document, so a change another handle made is not written back over.</summary>
    private void Reload() => this.users = LoadUsers(this.backing);

    private static Dictionary<string, UserCredentials> LoadUsers(IUserStoreBacking backing)
    {
        var data = backing.ReadJson();
        if (data != null)
        {
            try
            {
                return AotJsonSerializer.Deserialize<Dictionary<string, UserCredentials>>(data) ?? [];
            }
            catch (JsonException ex)
            {
                // Log deserialization error - corrupted users file
                Console.WriteLine($"⚠️  Warning: Failed to deserialize users file: {ex.Message}");
                Console.WriteLine($"   Users file may be corrupted. Starting with empty user list.");
                return [];
            }
            catch (Exception ex)
            {
                // Unexpected error - log and return empty
                Console.WriteLine($"❌ Error loading users: {ex.GetType().Name} - {ex.Message}");
                return [];
            }
        }
        return [];
    }

    private void SaveUsers() => this.backing.WriteJson(AotJsonSerializer.Serialize(this.users));

    /// <inheritdoc />
    public void CreateUser(string username, string password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);

        lock (this.gate)
        {
            // Re-read under the gate: the copy loaded at open may predate another handle's change, and writing it back would
            // drop that change.
            this.Reload();
            this.StoreUser(username, password);
            this.SaveUsers();
        }
    }

    /// <summary>Adds or replaces one user in the in-memory document; the caller holds the gate.</summary>
    /// <param name="username">The username.</param>
    /// <param name="password">The password, stored as a fresh random salt plus the key derived from it.</param>
    private void StoreUser(string username, string password)
    {
        // SECURITY FIX: Generate cryptographically random salt per user
        var salt = new byte[16]; // 128-bit random salt
        RandomNumberGenerator.Fill(salt);
        var saltBase64 = Convert.ToBase64String(salt);

        var hash = Convert.ToBase64String(this.crypto.DeriveKey(password, saltBase64));
        this.users[username] = new UserCredentials { Hash = hash, Salt = saltBase64 };
    }

    /// <inheritdoc />
    public bool Login(string username, string password)
    {
        UserCredentials? credentials;
        if (!this.users.TryGetValue(username, out credentials))
        {
            // The user may have been created (or its password rotated) through another handle: read the document again under
            // the gate before answering.
            lock (this.gate)
            {
                this.Reload();
                this.users.TryGetValue(username, out credentials);
            }
        }

        if (credentials is null)
        {
            return false;
        }

        var hash = Convert.ToBase64String(this.crypto.DeriveKey(password, credentials.Salt));
        if (string.Equals(credentials.Hash, hash, StringComparison.Ordinal))
        {
            this.CurrentUser = username;
            return true;
        }

        return false;
    }

    /// <inheritdoc />
    public string? CurrentUser { get; private set; }

    /// <inheritdoc />
    public bool UserExists(string username)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            return false;
        }

        if (this.users.ContainsKey(username))
        {
            return true;
        }

        lock (this.gate)
        {
            this.Reload();
            return this.users.ContainsKey(username);
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<string> GetUsers()
    {
        lock (this.gate)
        {
            this.Reload();
            return [.. this.users.Keys.OrderBy(static name => name, StringComparer.OrdinalIgnoreCase)];
        }
    }

    /// <inheritdoc />
    public bool DeleteUser(string username)
    {
        if (string.IsNullOrWhiteSpace(username))
        {
            return false;
        }

        lock (this.gate)
        {
            this.Reload();
            if (!this.users.Remove(username))
            {
                return false;
            }

            if (string.Equals(this.CurrentUser, username, StringComparison.OrdinalIgnoreCase))
            {
                this.CurrentUser = null;
            }

            this.SaveUsers();
            return true;
        }
    }

    /// <inheritdoc />
    public bool ChangeUserPassword(string username, string currentPassword, string newPassword)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(newPassword))
        {
            return false;
        }

        lock (this.gate)
        {
            this.Reload();
            if (!this.users.TryGetValue(username, out var credentials))
            {
                return false;
            }

            var currentHash = Convert.ToBase64String(this.crypto.DeriveKey(currentPassword, credentials.Salt));
            if (!string.Equals(credentials.Hash, currentHash, StringComparison.Ordinal))
            {
                return false;
            }

            // A new password gets a fresh random salt: re-deriving under the old one would keep a stolen salt+hash pair usable.
            this.StoreUser(username, newPassword);
            this.SaveUsers();
            return true;
        }
    }
}

/// <summary>
/// User credentials with proper salt storage.
/// SECURITY: Each user now has a unique random salt to prevent rainbow table attacks.
/// </summary>
internal sealed class UserCredentials
{
    public required string Hash { get; init; }
    public required string Salt { get; init; }
}
