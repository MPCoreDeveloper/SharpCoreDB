// <copyright file="SharedFileRead.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

/// <summary>
/// Reads a whole file while allowing the storage layer's cached read/write handles to stay open. A plain
/// <see cref="File.ReadAllBytes(string)"/> opens with <c>FileShare.Read</c> only, which fails on Windows while a
/// cached in-place write handle (opened with <c>FileShare.ReadWrite | FileShare.Delete</c>) exists on the file
/// (issue #1160).
/// </summary>
internal static class SharedFileRead
{
    /// <summary>Reads every byte of <paramref name="path"/> with shared read/write/delete access.</summary>
    /// <param name="path">The file to read.</param>
    /// <returns>The file's bytes.</returns>
    internal static byte[] ReadAllBytes(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length == 0)
        {
            return [];
        }

        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
