// <copyright file="RecordingCallInvoker.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using Grpc.Core;
using SharpCoreDB.Server.Protocol;

namespace SharpCoreDB.Tests.Client;

/// <summary>
/// A <see cref="CallInvoker"/> that records the metadata of every call and answers with canned protobuf
/// responses, so client-side behaviour (which headers a call carries, what it does with the response) can be
/// asserted without a server. <c>Method.FullName</c> keeps the wire form, e.g.
/// <c>/sharpcoredb.v1.DatabaseService/Connect</c>.
/// </summary>
internal sealed class RecordingCallInvoker(
    string accessToken,
    bool failDisconnect = false,
    bool denyBackups = false,
    bool checksumVerified = true) : CallInvoker
{
    private const string OneRowAndOneValue = "SELECT id FROM t";

    /// <summary>
    /// The backups the fake server reports: one full backup and one whose kind this client version does not know,
    /// which is what an older client must tolerate (it maps to <c>Full</c> and keeps the raw value).
    /// </summary>
    public static readonly DateTimeOffset BackupCreatedUtc = new(2026, 12, 11, 10, 30, 0, TimeSpan.Zero);

    /// <summary>Gets every call the client made, in order.</summary>
    public List<RecordedCall> Calls { get; } = [];

    /// <inheritdoc />
    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
        Method<TRequest, TResponse> method,
        string? host,
        CallOptions options,
        TRequest request)
    {
        Record(method.FullName, options, request);

        if (denyBackups && method.Name is "ListBackups" or "StartBackup" or "RestoreBackup" or "VerifyBackup")
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Administrator permission required"));
        }

        object response = method.Name switch
        {
            "Connect" => new ConnectResponse
            {
                Status = ConnectionStatus.Success,
                SessionId = "session-1",
                ServerVersion = "2.3.1",
                AccessToken = accessToken,
            },
            "Disconnect" => failDisconnect
                ? throw new RpcException(new Status(StatusCode.Unavailable, "channel already gone"))
                : new DisconnectResponse { Success = true },
            "ExecuteNonQuery" => new NonQueryResponse { RowsAffected = 3 },
            "BeginTransaction" => new BeginTxResponse { TransactionId = "tx-1" },
            "CommitTransaction" => new CommitTxResponse { Success = true },
            "RollbackTransaction" => new RollbackTxResponse { Success = true },
            "GetSchema" => new SchemaResponse(),
            "ListBackups" => new ListBackupsResponse
            {
                Backups =
                {
                    new BackupInfo
                    {
                        Id = "full-1",
                        Database = "main",
                        Kind = "full",
                        CreatedUtc = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(BackupCreatedUtc),
                        SizeBytes = 4096,
                        Path = "/backups/full-1",
                        ContentSha256 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
                    },
                    new BackupInfo
                    {
                        Id = "delta-1",
                        Database = "main",
                        Kind = "mystery-from-the-future",
                        CreatedUtc = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(BackupCreatedUtc.AddMinutes(5)),
                        SizeBytes = 512,
                        Path = "/backups/delta-1",
                        BaseId = "full-1",
                    },
                },
            },
            "StartBackup" => new StartBackupResponse
            {
                Backup = new BackupInfo
                {
                    Id = "started-1",
                    Database = ((StartBackupRequest)(object)request!).Database,
                    Kind = ((StartBackupRequest)(object)request!).Kind,
                    CreatedUtc = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(BackupCreatedUtc),
                    SizeBytes = 8192,
                    Path = "/backups/started-1",
                    BaseId = ((StartBackupRequest)(object)request!).BaseId,
                },
            },
            "RestoreBackup" => new RestoreBackupResponse
            {
                Result = new RestoreInfo
                {
                    Database = "main",
                    BackupId = ((RestoreBackupRequest)(object)request!).BackupId,
                    RestoredPath = "/data/main",
                    BytesRestored = 1234,
                    Validated = true,
                    RolledBack = false,
                    ChecksumVerified = true,
                },
            },
            "Unsubscribe" => new UnsubscribeResponse { Success = true },
            "VerifyBackup" => new VerifyBackupResponse
            {
                Result = new BackupVerification
                {
                    Database = "main",
                    BackupId = ((VerifyBackupRequest)(object)request!).BackupId,
                    Kind = "full",
                    ChecksumPresent = true,
                    ChecksumVerified = checksumVerified,
                    TestRestoreValidated = !((VerifyBackupRequest)(object)request!).SkipTestRestore,
                },
            },
            _ => throw new NotSupportedException(
                $"RecordingCallInvoker has no canned response for '{method.FullName}'."),
        };

        return new AsyncUnaryCall<TResponse>(
            Task.FromResult((TResponse)response),
            Task.FromResult(new Metadata()),
            static () => Status.DefaultSuccess,
            static () => new Metadata(),
            static () => { });
    }

    /// <inheritdoc />
    public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
        Method<TRequest, TResponse> method,
        string? host,
        CallOptions options,
        TRequest request)
    {
        Record(method.FullName, options, request);

        IAsyncStreamReader<TResponse> stream;
        if (method.Name is "Subscribe" or "SubscribeChanges")
        {
            var subscribe = (SubscribeRequest)(object)request!;
            var notification = new ChangeNotification
            {
                CommitSeq = subscribe.ResumeCommitSeq + 1,
                Database = "testdb",
                TableName = subscribe.TableName,
                Operation = "Insert",
                PrimaryKey = "42",
                SubscriptionId = "sub-1",
                OriginNode = "node-a",
                TimestampUnixMs = 1_700_000_000_000,
            };
            notification.NewValues["id"] = "42";
            notification.NewValues["status"] = "open";
            stream = (IAsyncStreamReader<TResponse>)(object)new CannedChangeStream(notification);
        }
        else if (method.Name == "ExecuteQuery")
        {
            stream = (IAsyncStreamReader<TResponse>)(object)new CannedQueryStream(OneRowAndOneValue);
        }
        else
        {
            throw new NotSupportedException(
                $"RecordingCallInvoker has no canned stream for '{method.FullName}'.");
        }

        return new AsyncServerStreamingCall<TResponse>(
            stream,
            Task.FromResult(new Metadata()),
            static () => Status.DefaultSuccess,
            static () => new Metadata(),
            static () => { });
    }

    /// <inheritdoc />
    public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
        Method<TRequest, TResponse> method,
        string? host,
        CallOptions options) => throw new NotSupportedException("The client never sends client-streaming calls.");

    /// <inheritdoc />
    public override TResponse BlockingUnaryCall<TRequest, TResponse>(
        Method<TRequest, TResponse> method,
        string? host,
        CallOptions options,
        TRequest request) => AsyncUnaryCall(method, host, options, request).ResponseAsync.GetAwaiter().GetResult();

    /// <inheritdoc />
    public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
        Method<TRequest, TResponse> method,
        string? host,
        CallOptions options) => throw new NotSupportedException("The client never sends duplex calls.");

    private void Record(string method, CallOptions options, object? request) =>
        Calls.Add(new RecordedCall(method, options.Headers ?? new Metadata(), request));
}

/// <summary>One recorded client call: the gRPC method it targeted, its request and the metadata it produced.</summary>
/// <param name="Method">gRPC method name in wire form.</param>
/// <param name="Headers">Request metadata the call carried.</param>
/// <param name="Request">The protobuf request object the call sent.</param>
internal sealed record RecordedCall(string Method, Metadata Headers, object? Request);

/// <summary>Canned change-notification stream yielding one notification and then completing.</summary>
internal sealed class CannedChangeStream(ChangeNotification notification) : IAsyncStreamReader<ChangeNotification>
{
    private bool _delivered;

    public ChangeNotification Current { get; private set; } = default!;

    public Task<bool> MoveNext(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_delivered)
        {
            return Task.FromResult(false);
        }

        _delivered = true;
        Current = notification;
        return Task.FromResult(true);
    }
}

/// <summary>
/// Canned server-streaming result: one metadata frame with a single column, then one frame holding one row
/// with the value <c>1</c>.
/// </summary>
internal sealed class CannedQueryStream : IAsyncStreamReader<QueryResponse>
{
    private readonly List<QueryResponse> _frames;

    public CannedQueryStream(string sql)
    {
        var metadataFrame = new QueryResponse
        {
            RowsAffected = 1,
            HasMore = true,
        };
        metadataFrame.Columns.Add(new ColumnMetadata { Name = "id", Type = SharpCoreDB.Server.Protocol.DataType.Integer });

        var rowFrame = new QueryResponse { RowsAffected = 1, HasMore = false };
        var row = new RowData();
        row.Values.Add(new ParameterValue { IntValue = 1 });
        rowFrame.Rows.Add(row);

        _frames = [metadataFrame, rowFrame];
        Sql = sql;
    }

    /// <summary>Gets the SQL the fake server was asked to run (kept so a test can assert the request).</summary>
    public string Sql { get; }

    /// <inheritdoc />
    public QueryResponse Current { get; private set; } = new();

    /// <inheritdoc />
    public Task<bool> MoveNext(CancellationToken cancellationToken)
    {
        if (_frames.Count == 0)
        {
            return Task.FromResult(false);
        }

        Current = _frames[0];
        _frames.RemoveAt(0);
        return Task.FromResult(true);
    }
}
