// <copyright file="UserStoreBacking.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Text;
using SharpCoreDB.Storage;

/// <summary>
/// Where a database keeps its user store — the document that <see cref="UserService"/> reads and writes.
/// <para>
/// The store is a small JSON document, and only its <b>location</b> differs between the two layouts: a directory database
/// keeps it as <c>users.json</c> beside its tables, a single-file database keeps it in a block of the file. The credential
/// logic (per-user random salt, PBKDF2 through <see cref="SharpCoreDB.Interfaces.ICryptoService.DeriveKey"/>) is therefore
/// written once, in <see cref="UserService"/>, and this interface is the only thing the layouts implement differently.
/// </para>
/// </summary>
internal interface IUserStoreBacking
{
    /// <summary>
    /// Gets a stable identity for the underlying document — the path of the file, or of the database file holding the block.
    /// Two handles in one process that name the same database must produce the same string, which is what lets them share
    /// one gate around their read-modify-write.
    /// </summary>
    string Identity { get; }

    /// <summary>Reads the store document.</summary>
    /// <returns>The JSON, or <see langword="null"/> when the database has no user store yet.</returns>
    string? ReadJson();

    /// <summary>Writes the store document.</summary>
    /// <param name="json">The JSON to store.</param>
    void WriteJson(string json);
}

/// <summary>The user store of a directory database: <c>users.json</c> beside the tables, encrypted by <c>IStorage</c>.</summary>
/// <param name="storage">The database's storage, which encrypts what it writes.</param>
/// <param name="dbPath">The database directory.</param>
internal sealed class FileUserStoreBacking(IStorage storage, string dbPath) : IUserStoreBacking
{
    private readonly string path = Path.Combine(dbPath, "users.json");

    /// <inheritdoc />
    public string Identity => Path.GetFullPath(this.path);

    /// <inheritdoc />
    public string? ReadJson() => storage.Read(this.path);

    /// <inheritdoc />
    public void WriteJson(string json) => storage.Write(this.path, json);
}

/// <summary>
/// The user store of a single-file database: a block inside the <c>.scdb</c> file, so it is covered by the same encryption
/// and the same durability path as everything else (written, then flushed).
/// </summary>
/// <param name="provider">The single-file storage provider.</param>
internal sealed class BlockUserStoreBacking(IStorageProvider provider) : IUserStoreBacking
{
    /// <summary>The block holding the user store document.</summary>
    internal const string BlockName = "sys:users";

    /// <inheritdoc />
    public string Identity => Path.GetFullPath(provider.RootPath);

    /// <inheritdoc />
    public string? ReadJson()
    {
        if (!provider.BlockExists(BlockName))
        {
            return null;
        }

        var bytes = provider.ReadBlockAsync(BlockName).GetAwaiter().GetResult();
        return bytes is { Length: > 0 } ? Encoding.UTF8.GetString(bytes) : null;
    }

    /// <inheritdoc />
    public void WriteJson(string json)
    {
        ArgumentNullException.ThrowIfNull(json);

        provider.WriteBlockAsync(BlockName, Encoding.UTF8.GetBytes(json)).GetAwaiter().GetResult();
        provider.FlushAsync().GetAwaiter().GetResult();
    }
}
