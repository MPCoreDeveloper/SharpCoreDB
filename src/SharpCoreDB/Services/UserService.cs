// <copyright file="UserService.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services;

using SharpCoreDB.Interfaces;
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
    private readonly ICryptoService crypto;
    private readonly IUserStoreBacking backing;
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
        this.users = LoadUsers(this.backing);
    }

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
        // SECURITY FIX: Generate cryptographically random salt per user
        var salt = new byte[16]; // 128-bit random salt
        RandomNumberGenerator.Fill(salt);
        var saltBase64 = Convert.ToBase64String(salt);
        
        var hash = Convert.ToBase64String(crypto.DeriveKey(password, saltBase64));
        users[username] = new UserCredentials { Hash = hash, Salt = saltBase64 };
        SaveUsers();
    }

    /// <inheritdoc />
    public bool Login(string username, string password)
    {
        if (!users.TryGetValue(username, out var userCreds))
            return false;

        var hash = Convert.ToBase64String(crypto.DeriveKey(password, userCreds.Salt));
        if (userCreds.Hash == hash)
        {
            CurrentUser = username;
            return true;
        }

        return false;
    }

    /// <inheritdoc />
    public string? CurrentUser { get; private set; }

    /// <inheritdoc />
    public bool UserExists(string username) =>
        !string.IsNullOrWhiteSpace(username) && this.users.ContainsKey(username);

    /// <inheritdoc />
    public IReadOnlyList<string> GetUsers() =>
        [.. this.users.Keys.OrderBy(static name => name, StringComparer.OrdinalIgnoreCase)];

    /// <inheritdoc />
    public bool DeleteUser(string username)
    {
        if (string.IsNullOrWhiteSpace(username) || !this.users.Remove(username))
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

    /// <inheritdoc />
    public bool ChangeUserPassword(string username, string currentPassword, string newPassword)
    {
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrEmpty(newPassword))
        {
            return false;
        }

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
        this.CreateUser(username, newPassword);
        return true;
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
