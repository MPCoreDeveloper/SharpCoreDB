// <copyright file="SuiteFrameCipher.Pages.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Services.Cryptography;

using System.Buffers;
using System.Security.Cryptography;

/// <content>In-place page/region operations and disposal of the agile content cipher.</content>
internal sealed partial class SuiteFrameCipher
{
    public void EncryptPage(Span<byte> page, ReadOnlySpan<byte> associatedData)
    {
        var dataSize = page.Length - _suite.MaxOverhead;
        if (dataSize <= 0)
        {
            throw new ArgumentException("Page buffer too small for encryption overhead", nameof(page));
        }

        Span<byte> nonce = stackalloc byte[MaxStackNonceSize];
        var nonceSpan = nonce[.._suite.NonceSize];
        BuildNonce(nonceSpan);
        var aad = BuildAad(associatedData);
        var rented = ArrayPool<byte>.Shared.Rent(dataSize);
        try
        {
            var temp = rented.AsSpan(0, dataSize);
            page[..dataSize].CopyTo(temp);
            GetCipher().Encrypt(
                nonceSpan,
                temp,
                page.Slice(_suite.NonceSize, dataSize),
                page.Slice(_suite.NonceSize + dataSize, _suite.TagSize),
                aad);
            nonceSpan.CopyTo(page);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
    }

    public void DecryptPage(Span<byte> page, ReadOnlySpan<byte> associatedData)
    {
        var cipherLength = page.Length - _suite.MaxOverhead;
        if (cipherLength <= 0)
        {
            throw new ArgumentException("Page buffer too small for decryption", nameof(page));
        }

        var aad = BuildAad(associatedData);
        var rented = ArrayPool<byte>.Shared.Rent(cipherLength);
        try
        {
            var temp = rented.AsSpan(0, cipherLength);
            GetCipher().Decrypt(
                page[.._suite.NonceSize],
                page.Slice(_suite.NonceSize, cipherLength),
                page.Slice(_suite.NonceSize + cipherLength, _suite.TagSize),
                temp,
                aad);
            temp.CopyTo(page);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented, clearArray: true);
        }
    }

    public void Dispose()
    {
        foreach (var cipher in _ciphers.Values)
        {
            cipher.Dispose();
        }

        _ciphers.Clear();
        CryptographicOperations.ZeroMemory(_key);
        CryptographicOperations.ZeroMemory(_noncePrefix);
    }
}
