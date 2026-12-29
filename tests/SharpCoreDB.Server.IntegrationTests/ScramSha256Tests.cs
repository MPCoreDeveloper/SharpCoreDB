// <copyright file="ScramSha256Tests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using System.Security.Cryptography;
using System.Text;
using Npgsql;
using SharpCoreDB.Server.Core;
using SharpCoreDB.Server.Core.Security;

namespace SharpCoreDB.Server.IntegrationTests;

/// <summary>
/// SCRAM-SHA-256 verifier and PostgreSQL-wire SASL authentication coverage (issue #1090).
/// </summary>
public sealed class ScramSha256Tests
{
    private const string Rfc7677Verifier =
        "SCRAM-SHA-256$4096:W22ZaJ0SNY7soEsUEjb6gQ==$" +
        "WG5d8oPm3OtcPnkdi4Uo7BkeZkBFzpcXkuLmtbsT4qY=:wfPLwcE6nTWhTAmQ7tl2KeoiWGPlZqQxSrmfPwDl2dU=";

    [Fact]
    public void VerifyClientProof_WithRfc7677Vector_AcceptsProofAndComputesServerSignature()
    {
        // RFC 7677 §3 (SCRAM-SHA-256 with password "pencil").
        Assert.True(ScramSha256.TryParseVerifier(Rfc7677Verifier, out var credential));
        const string clientFirstBare = "n=user,r=rOprNGfwEbeRWgbNEkqO";
        const string serverFirst =
            "r=rOprNGfwEbeRWgbNEkqO%hvYDpWUa2RaTCAfuxFIlj)hNlF$k0,s=W22ZaJ0SNY7soEsUEjb6gQ==,i=4096";
        const string clientFinalWithoutProof =
            "c=biws,r=rOprNGfwEbeRWgbNEkqO%hvYDpWUa2RaTCAfuxFIlj)hNlF$k0";
        var authMessage = $"{clientFirstBare},{serverFirst},{clientFinalWithoutProof}";
        var proof = Convert.FromBase64String("dHzbZapWIk4jUhN+Ute9ytag9zjfMHgsqmmiz7AndVQ=");
        var expectedServerSignature =
            Convert.FromBase64String("6rriTRBi23WpRR/wtup+mMhUZUn/dB5nLTJRsjl95G4=");

        var verified = ScramSha256.VerifyClientProof(credential, authMessage, proof, out var serverSignature);

        Assert.True(verified);
        Assert.True(CryptographicOperations.FixedTimeEquals(expectedServerSignature, serverSignature));
    }

    [Fact]
    public void VerifyClientProof_WithTamperedProof_Rejects()
    {
        Assert.True(ScramSha256.TryParseVerifier(Rfc7677Verifier, out var credential));
        var tampered = Convert.FromBase64String("dHzbZapWIk4jUhN+Ute9ytag9zjfMHgsqmmiz7AndVQ=");
        tampered[0] ^= 0x01;

        var verified = ScramSha256.VerifyClientProof(
            credential,
            "n=user,r=rOprNGfwEbeRWgbNEkqO,r=server,s=W22ZaJ0SNY7soEsUEjb6gQ==,i=4096,c=biws,r=server",
            tampered,
            out var serverSignature);

        Assert.False(verified);
        Assert.Empty(serverSignature);
    }

    [Fact]
    public void CreateVerifier_RoundTripsAndDerivesMatchingKeys()
    {
        var verifier = ScramSha256.CreateVerifier("correct horse battery staple", iterations: 4096);

        Assert.True(ScramSha256.TryParseVerifier(verifier, out var credential));
        var salt = credential.Salt;
        var combinedNonce = "client-nonce" + "server-nonce";
        const string serverFirst = "r=client-nonceserver-nonce,s=c2FsdA==,i=4096";
        const string clientFirstBare = "n=user,r=client-nonce";
        var clientFinalWithoutProof = $"c=biws,r={combinedNonce}";
        var authMessage = $"{clientFirstBare},{serverFirst},{clientFinalWithoutProof}";

        // Independent client-side computation using the parsed salt and iteration count.
        var saltedPassword = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes("correct horse battery staple"),
            salt,
            credential.Iterations,
            HashAlgorithmName.SHA256,
            32);
        var clientKey = HMACSHA256.HashData(saltedPassword, "Client Key"u8);
        var storedKey = SHA256.HashData(clientKey);
        var authBytes = Encoding.UTF8.GetBytes(authMessage);
        var clientSignature = HMACSHA256.HashData(storedKey, authBytes);
        var proof = new byte[32];
        for (var i = 0; i < proof.Length; i++)
        {
            proof[i] = (byte)(clientKey[i] ^ clientSignature[i]);
        }

        Assert.True(ScramSha256.VerifyClientProof(credential, authMessage, proof, out var serverSignature));
        var expectedServerSignature = HMACSHA256.HashData(
            HMACSHA256.HashData(saltedPassword, "Server Key"u8), authBytes);
        Assert.True(CryptographicOperations.FixedTimeEquals(expectedServerSignature, serverSignature));

        Assert.False(ScramSha256.VerifyClientProof(credential, authMessage + "tampered", proof, out _));
    }

    [Fact]
    public void TryGetScramCredential_WithPbkdf2Hash_DerivesVerifier()
    {
        var passwordHash = ConfiguredUserPasswordHasher.Hash("derived-secret");
        var user = new UserConfiguration
        {
            Username = "derived",
            PasswordHash = passwordHash,
            Role = "reader",
        };

        var available = ConfiguredUserPasswordHasher.TryGetScramCredential(user, out var credential);

        Assert.True(available);
        Assert.True(credential.Iterations >= 1000);
        Assert.Equal(32, credential.StoredKey.Length);
        Assert.Equal(32, credential.ServerKey.Length);
        Assert.True(ConfiguredUserPasswordHasher.Verify("derived-secret", passwordHash));
    }

    [Fact]
    public void TryGetScramCredential_WithLegacyHash_IsUnavailableWithoutExplicitVerifier()
    {
        var legacyHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("legacy-secret")));
        var legacyOnly = new UserConfiguration
        {
            Username = "legacy",
            PasswordHash = legacyHash,
            Role = "reader",
        };
        var migrated = new UserConfiguration
        {
            Username = "legacy",
            PasswordHash = legacyHash,
            ScramVerifier = Rfc7677Verifier,
            Role = "reader",
        };

        Assert.False(ConfiguredUserPasswordHasher.TryGetScramCredential(legacyOnly, out _));
        Assert.True(ConfiguredUserPasswordHasher.TryGetScramCredential(migrated, out var credential));
        Assert.Equal(4096, credential.Iterations);
    }

    [Fact]
    public void TryParseVerifier_WithMalformedOrWeakVerifier_Rejects()
    {
        Assert.False(ScramSha256.TryParseVerifier("SCRAM-SHA-256$999:salt$key:key", out _));
        Assert.False(ScramSha256.TryParseVerifier("SCRAM-SHA-256$4096:not-base64$!!:!!", out _));
        Assert.False(ScramSha256.TryParseVerifier("nginx-sha-256$4096:c2FsdA==$AAAA:AAAA", out _));
        Assert.False(ScramSha256.TryParseVerifier("SCRAM-SHA-256$4096:c2FsdA==$AAAA:AAAA", out _));
    }

    [Fact]
    public async Task NpgsqlOverTls_WithScramUser_AuthenticatesAndQueries()
    {
        var fixture = new TestServerFixture();
        await fixture.InitializeAsync();
        var server = new NpgsqlLoopbackServer(fixture);
        try
        {
            await using var connection = new NpgsqlConnection(server.ConnectionString);
            await connection.OpenAsync();

            await using var command = new NpgsqlCommand("SELECT 1", connection);
            Assert.Equal(1, await command.ExecuteScalarAsync());
        }
        finally
        {
            await server.DisposeAsync();
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task NpgsqlOverTls_WithWrongPassword_Returns28P01()
    {
        var fixture = new TestServerFixture();
        await fixture.InitializeAsync();
        var server = new NpgsqlLoopbackServer(fixture);
        try
        {
            var builder = new NpgsqlConnectionStringBuilder(server.ConnectionString)
            {
                Password = "wrong-password",
                Pooling = false,
            };
            await using var connection = new NpgsqlConnection(builder.ConnectionString);

            var error = await Assert.ThrowsAsync<PostgresException>(() => connection.OpenAsync());

            Assert.Equal("28P01", error.SqlState);
        }
        finally
        {
            await server.DisposeAsync();
            await fixture.DisposeAsync();
        }
    }
}
