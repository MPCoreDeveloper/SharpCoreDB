// <copyright file="ICryptoService.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Interfaces;

using SharpCoreDB.Services;

/// <summary>
/// Interface for cryptographic operations including password hashing and data encryption/decryption.
/// </summary>
public interface ICryptoService
{
    /// <summary>
    /// Derives a key from a password using PBKDF2 with SHA-256 (10,000 iterations).
    /// </summary>
    /// <param name="password">The password to derive from.</param>
    /// <param name="salt">The salt to use.</param>
    /// <returns>The derived key as a byte array (32 bytes).</returns>
    byte[] DeriveKey(string password, string salt);

    /// <summary>
    /// Encrypts data using AES-256-GCM.
    /// </summary>
    /// <param name="key">The encryption key.</param>
    /// <param name="data">The data to encrypt.</param>
    /// <returns>The encrypted data as a byte array.</returns>
    byte[] Encrypt(byte[] key, byte[] data);

    /// <summary>
    /// Encrypts data using AES-256-GCM from a span without materialising the plaintext as an array
    /// (spec 019 T019): the batch wide plaintext scratch of the encrypted contiguous UPDATE is sealed
    /// straight into a new ciphertext frame. The format is the same <c>[nonce(12)][cipher][tag(16)]</c>
    /// frame; the default copies the span and delegates so alternate implementations stay correct.
    /// </summary>
    /// <param name="key">The encryption key.</param>
    /// <param name="data">The plaintext data to encrypt.</param>
    /// <returns>The encrypted data as a byte array.</returns>
    byte[] Encrypt(byte[] key, ReadOnlySpan<byte> data) => Encrypt(key, data.ToArray());

    /// <summary>
    /// Decrypts data using AES-256-GCM.
    /// </summary>
    /// <param name="key">The decryption key.</param>
    /// <param name="encryptedData">The encrypted data.</param>
    /// <returns>The decrypted data as a byte array.</returns>
    byte[] Decrypt(byte[] key, byte[] encryptedData);

    /// <summary>
    /// Decrypts data using AES-256-GCM directly from a span, so a caller that holds the ciphertext inside a
    /// larger buffer (a whole-file snapshot, a contiguous range read) does not have to copy the frame into a
    /// right-sized array first. The format is the same <c>[nonce(12)][cipher][tag(16)]</c> frame as
    /// <see cref="Decrypt(byte[], byte[])"/>; only the source changed, so the two must stay byte-compatible.
    /// The default copies the span and delegates, which keeps implementers that only support the array
    /// overload correct at the cost of the copy this overload exists to remove.
    /// </summary>
    /// <param name="key">The decryption key.</param>
    /// <param name="encryptedData">The complete AEAD frame, as a span.</param>
    /// <returns>The decrypted data as a byte array.</returns>
    byte[] Decrypt(byte[] key, ReadOnlySpan<byte> encryptedData) => Decrypt(key, encryptedData.ToArray());

    /// <summary>
    /// Destination-buffer variant of <see cref="Decrypt(byte[], ReadOnlySpan{byte})"/>: opens the AEAD frame
    /// straight into a caller-supplied destination, so a caller can decrypt the very record buffer it is about
    /// to patch and re-seal without a per-record plaintext array (CRUD parity plan phase 1, cut 2). The format
    /// is the same <c>[nonce(12)][cipher][tag(16)]</c> frame; <paramref name="destination"/> must be at least
    /// the plaintext length. Returns <see langword="false"/> when the frame does not fit or fails
    /// authentication. The default copies through <see cref="Decrypt(byte[], ReadOnlySpan{byte})"/>, which
    /// keeps implementers that only support the array overload correct at the cost of the allocation this
    /// overload exists to remove.
    /// </summary>
    /// <param name="key">The decryption key.</param>
    /// <param name="encryptedData">The complete AEAD frame, as a span.</param>
    /// <param name="destination">The buffer that receives the plaintext.</param>
    /// <returns><see langword="true"/> when the frame was authenticated and decrypted.</returns>
    bool TryDecrypt(byte[] key, ReadOnlySpan<byte> encryptedData, Span<byte> destination)
    {
        try
        {
            var plaintext = Decrypt(key, encryptedData);
            if (plaintext.Length > destination.Length)
            {
                return false;
            }

            plaintext.CopyTo(destination);
            return true;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return false;
        }
    }

    /// <summary>
    /// Encrypts a page using AES-256-GCM.
    /// </summary>
    /// <param name="page">The page data to encrypt (modified in place if buffer is large enough).</param>
    void EncryptPage(Span<byte> page);

    /// <summary>
    /// Decrypts a page using AES-256-GCM.
    /// </summary>
    /// <param name="page">The encrypted page data (modified in place to decrypted data).</param>
    void DecryptPage(Span<byte> page);

    /// <summary>
    /// Gets an AesGcmEncryption instance for the specified key.
    /// </summary>
    /// <param name="key">The encryption key.</param>
    /// <returns>An AesGcmEncryption instance.</returns>
    SharpCoreDB.Services.AesGcmEncryption GetAesGcmEncryption(byte[] key);
}
