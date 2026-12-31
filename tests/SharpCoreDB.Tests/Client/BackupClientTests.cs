// <copyright file="BackupClientTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using Grpc.Core;
using SharpCoreDB.Client;
using SharpCoreDB.Server.Protocol;

namespace SharpCoreDB.Tests.Client;

/// <summary>
/// Issue #659: the server's backup surface has existed since 2.3.7, but <c>SharpCoreDB.Client</c> wrapped none of it,
/// so every consumer rebuilt the channel, the TLS options and the bearer header. These facts drive the real client
/// over a recording <see cref="CallInvoker"/> and pin the wrapper's contract: typed kinds, the <c>baseId</c> rule
/// enforced locally, timestamps as <see cref="DateTimeOffset"/>, the server's restore facts unchanged, one documented
/// exception for the administrator-only refusal, and the connection's own token on every call.
/// </summary>
public sealed class BackupClientTests
{
    private const string ConnectionString =
        "Server=localhost;Port=5001;Database=main;SSL=true;Username=admin;Password=admin123";

    [Fact]
    public async Task ListBackupsAsync_ReturnsTypedDescriptorsAndKeepsAnUnknownKind()
    {
        var invoker = new RecordingCallInvoker(accessToken: "token-abc");
        await using var connection = new SharpCoreDBConnection(ConnectionString, invoker);
        await connection.OpenAsync();

        var backups = await connection.ListBackupsAsync();

        Assert.Equal(2, backups.Count);

        var full = backups[0];
        Assert.Equal("full-1", full.Id);
        Assert.Equal("main", full.Database);
        Assert.Equal(BackupKind.Full, full.Kind);
        Assert.Equal("full", full.RawKind);
        Assert.Equal(RecordingCallInvoker.BackupCreatedUtc, full.CreatedUtc);
        Assert.Equal(4096L, full.SizeBytes);
        Assert.Null(full.BaseId);
        Assert.Equal("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", full.ContentSha256);

        // An unknown wire kind must not throw and must stay visible, so an older client survives a newer server.
        var delta = backups[1];
        Assert.Equal(BackupKind.Full, delta.Kind);
        Assert.Equal("mystery-from-the-future", delta.RawKind);
        Assert.Equal("full-1", delta.BaseId);

        var listCall = Assert.Single(invoker.Calls, call => call.Method.EndsWith("/ListBackups", StringComparison.Ordinal));
        Assert.Equal(string.Empty, ((ListBackupsRequest)listCall.Request!).Database);
        Assert.Contains(listCall.Headers, header => header.Key == "authorization" && header.Value == "Bearer token-abc");
    }

    [Fact]
    public async Task StartBackupAsync_WithIncrementalAndNoBase_SendsTheNewestBackupRule()
    {
        var invoker = new RecordingCallInvoker(accessToken: "token-abc");
        await using var connection = new SharpCoreDBConnection(ConnectionString, invoker);
        await connection.OpenAsync();

        var backup = await connection.StartBackupAsync(BackupKind.Incremental);

        Assert.Equal(BackupKind.Incremental, backup.Kind);
        Assert.Equal("started-1", backup.Id);

        var startCall = Assert.Single(invoker.Calls, call => call.Method.EndsWith("/StartBackup", StringComparison.Ordinal));
        var request = (StartBackupRequest)startCall.Request!;
        Assert.Equal("incremental", request.Kind);
        Assert.Equal(string.Empty, request.BaseId);
        Assert.Equal("main", request.Database);
    }

    [Fact]
    public async Task StartBackupAsync_DifferentialWithoutABase_IsRefusedWithoutAServerRoundTrip()
    {
        var invoker = new RecordingCallInvoker(accessToken: "token-abc");
        await using var connection = new SharpCoreDBConnection(ConnectionString, invoker);
        await connection.OpenAsync();

        await Assert.ThrowsAsync<ArgumentException>(
            () => connection.StartBackupAsync(BackupKind.Differential));

        // The rule is a client-side one: nothing was sent, so the guaranteed-to-fail round trip never happened.
        Assert.DoesNotContain(invoker.Calls, call => call.Method.EndsWith("/StartBackup", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StartBackupAsync_DifferentialWithABase_SendsTheTypedKindAndTheBase()
    {
        var invoker = new RecordingCallInvoker(accessToken: "token-abc");
        await using var connection = new SharpCoreDBConnection(ConnectionString, invoker);
        await connection.OpenAsync();

        await connection.StartBackupAsync(BackupKind.Differential, baseId: "full-1");

        var startCall = Assert.Single(invoker.Calls, call => call.Method.EndsWith("/StartBackup", StringComparison.Ordinal));
        var request = (StartBackupRequest)startCall.Request!;
        Assert.Equal("differential", request.Kind);
        Assert.Equal("full-1", request.BaseId);
    }

    [Fact]
    public async Task RestoreBackupAsync_ReportsTheServersValidatedAndRolledBackFactsUnchanged()
    {
        var invoker = new RecordingCallInvoker(accessToken: "token-abc");
        await using var connection = new SharpCoreDBConnection(ConnectionString, invoker);
        await connection.OpenAsync();

        var outcome = await connection.RestoreBackupAsync("full-1");

        Assert.Equal("main", outcome.Database);
        Assert.Equal("full-1", outcome.BackupId);
        Assert.Equal("/data/main", outcome.RestoredPath);
        Assert.Equal(1234L, outcome.BytesRestored);
        Assert.True(outcome.Validated);
        Assert.False(outcome.RolledBack);

        var restoreCall = Assert.Single(invoker.Calls, call => call.Method.EndsWith("/RestoreBackup", StringComparison.Ordinal));
        Assert.Equal("full-1", ((RestoreBackupRequest)restoreCall.Request!).BackupId);
    }

    [Fact]
    public async Task VerifyBackupAsync_MapsTheVerificationFactsAndKeepsTestRestoreOnByDefault()
    {
        var invoker = new RecordingCallInvoker(accessToken: "token-abc");
        await using var connection = new SharpCoreDBConnection(ConnectionString, invoker);
        await connection.OpenAsync();

        var outcome = await connection.VerifyBackupAsync("full-1");

        Assert.Equal("main", outcome.Database);
        Assert.Equal("full-1", outcome.BackupId);
        Assert.Equal(BackupKind.Full, outcome.Kind);
        Assert.Equal("full", outcome.RawKind);
        Assert.True(outcome.ChecksumPresent);
        Assert.True(outcome.ChecksumVerified);
        Assert.True(outcome.TestRestoreValidated);

        var call = Assert.Single(invoker.Calls, candidate => candidate.Method.EndsWith("/VerifyBackup", StringComparison.Ordinal));
        var request = (VerifyBackupRequest)call.Request!;
        Assert.Equal("full-1", request.BackupId);
        Assert.Equal("main", request.Database);
        Assert.False(request.SkipTestRestore);
        Assert.Contains(call.Headers, header => header.Key == "authorization" && header.Value == "Bearer token-abc");

        // The checksum-only mode is forwarded as skip_test_restore, so the server does not copy the backup.
        var checksumOnly = await connection.VerifyBackupAsync("full-1", testRestore: false);
        Assert.False(checksumOnly.TestRestoreValidated);
        var secondCall = invoker.Calls.Last(candidate => candidate.Method.EndsWith("/VerifyBackup", StringComparison.Ordinal));
        Assert.True(((VerifyBackupRequest)secondCall.Request!).SkipTestRestore);
    }

    [Fact]
    public async Task ListBackupsAsync_ForANonAdministrator_ThrowsTheOneDocumentedException()
    {
        var invoker = new RecordingCallInvoker(accessToken: "token-abc", denyBackups: true);
        await using var connection = new SharpCoreDBConnection(ConnectionString, invoker);
        await connection.OpenAsync();

        var exception = await Assert.ThrowsAsync<BackupPermissionException>(
            () => connection.ListBackupsAsync());

        Assert.Contains("administrator-only", exception.Message, StringComparison.Ordinal);
        Assert.IsType<RpcException>(exception.InnerException);
    }

    [Fact]
    public async Task GetSchemaAsync_WithProcedures_AsksTheServerForThem()
    {
        var invoker = new RecordingCallInvoker(accessToken: "token-abc");
        await using var connection = new SharpCoreDBConnection(ConnectionString, invoker);
        await connection.OpenAsync();

        await connection.GetSchemaAsync(includeProcedures: true);

        var schemaCall = Assert.Single(invoker.Calls, call => call.Method.EndsWith("/GetSchema", StringComparison.Ordinal));
        Assert.True(((SchemaRequest)schemaCall.Request!).IncludeProcedures);
    }

    [Fact]
    public async Task GetSchemaAsync_WithSequences_AsksTheServerForThem()
    {
        var invoker = new RecordingCallInvoker(accessToken: "token-abc");
        await using var connection = new SharpCoreDBConnection(ConnectionString, invoker);
        await connection.OpenAsync();

        await connection.GetSchemaAsync(includeSequences: true);

        var schemaCall = Assert.Single(invoker.Calls, call => call.Method.EndsWith("/GetSchema", StringComparison.Ordinal));
        var request = (SchemaRequest)schemaCall.Request!;
        Assert.True(request.IncludeSequences);
        Assert.False(request.IncludeProcedures);
    }

    [Theory]
    [InlineData("full", BackupKind.Full)]
    [InlineData("FULL", BackupKind.Full)]
    [InlineData("incremental", BackupKind.Incremental)]
    [InlineData("differential", BackupKind.Differential)]
    [InlineData(null, BackupKind.Full)]
    public void BackupKindNames_Parse_MapsKnownWireValues(string? wire, BackupKind expected) =>
        Assert.Equal(expected, BackupKindNames.Parse(wire));

    [Fact]
    public void BackupKindNames_Parse_WithUnknownKind_ThrowsArgumentException() =>
        Assert.Throws<ArgumentException>(() => BackupKindNames.Parse("NotAKind"));

    [Fact]
    public async Task VerifyBackupAsync_WhenChecksumNotVerified_ThrowsBackupIntegrityException()
    {
        var invoker = new RecordingCallInvoker(accessToken: "token-abc", checksumVerified: false);
        await using var connection = new SharpCoreDBConnection(ConnectionString, invoker);
        await connection.OpenAsync();

        await Assert.ThrowsAsync<BackupIntegrityException>(
            () => connection.VerifyBackupAsync("full-1", testRestore: false));
    }

    [Theory]
    [InlineData(BackupKind.Full, "full")]
    [InlineData(BackupKind.Incremental, "incremental")]
    [InlineData(BackupKind.Differential, "differential")]
    public void BackupKindNames_ToWire_SpellsTheValueTheServerExpects(BackupKind kind, string expected) =>
        Assert.Equal(expected, BackupKindNames.ToWire(kind));
}
