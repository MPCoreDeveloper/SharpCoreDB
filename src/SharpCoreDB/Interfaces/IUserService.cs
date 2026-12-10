// <copyright file="IUserService.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Interfaces;

/// <summary>
/// Interface for user management including creation and authentication.
/// </summary>
public interface IUserService
{
    /// <summary>
    /// Creates a new user.
    /// </summary>
    /// <param name="username">The username.</param>
    /// <param name="password">The password.</param>
    void CreateUser(string username, string password);

    /// <summary>
    /// Authenticates a user.
    /// </summary>
    /// <param name="username">The username.</param>
    /// <param name="password">The password.</param>
    /// <returns>True if authenticated, false otherwise.</returns>
    bool Login(string username, string password);

    /// <summary>
    /// Gets the current logged-in user.
    /// </summary>
    string? CurrentUser { get; }

    /// <summary>
    /// Whether a user exists. The default implementation reports "no" for an implementation that predates this member, so
    /// adding it stays source-compatible.
    /// </summary>
    /// <param name="username">The username.</param>
    bool UserExists(string username) => false;

    /// <summary>
    /// Lists the user names, in ordinal order. Never the hashes or salts: those stay inside the store.
    /// </summary>
    /// <returns>The user names.</returns>
    IReadOnlyList<string> GetUsers() => [];

    /// <summary>
    /// Deletes a user.
    /// </summary>
    /// <param name="username">The username.</param>
    /// <returns><see langword="true"/> when the user existed and was removed.</returns>
    bool DeleteUser(string username) => false;

    /// <summary>
    /// Changes a user's password, given the current one.
    /// <para>
    /// This is the <b>user</b> password, not the database's master password (that is
    /// <c>DatabaseFactory.ChangePassword</c>): it rotates the user's salt and derived key in the store.
    /// </para>
    /// </summary>
    /// <param name="username">The username.</param>
    /// <param name="currentPassword">The password the user has now.</param>
    /// <param name="newPassword">The password to store.</param>
    /// <returns><see langword="true"/> when the user exists and the current password matched.</returns>
    bool ChangeUserPassword(string username, string currentPassword, string newPassword) => false;
}
