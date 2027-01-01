// <copyright file="ChangeNotificationClientTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

using SharpCoreDB.Client;
using SharpCoreDB.Server.Protocol;

namespace SharpCoreDB.Tests.Client;

/// <summary>Tests for the SharpCoreDB.Client change notification API (feature 023, issue #1238).</summary>
public sealed class ChangeNotificationClientTests
{
    [Fact]
    public async Task SubscribeAsync_MapsRequestAndRecordAndUnsubscribeUsesSubscriptionId()
    {
        var invoker = new RecordingCallInvoker(accessToken: "token-abc");
        await using var connection = new SharpCoreDBConnection("Server=localhost;Port=5001;Database=testdb;Username=u;Password=p", invoker);
        await connection.OpenAsync(TestContext.Current.CancellationToken);

        var records = new List<ChangeRecord>();
        await foreach (var change in connection.SubscribeAsync(
            "orders",
            ChangeKinds.Insert | ChangeKinds.Update,
            "status = 'open'",
            ["id", "status"],
            resumeCommitSeq: 5,
            cancellationToken: TestContext.Current.CancellationToken))
        {
            records.Add(change);
        }

        var subscriptionRecord = Assert.Single(records);
        Assert.Equal(6, subscriptionRecord.CommitSeq);
        Assert.Equal("orders", subscriptionRecord.Table);
        Assert.Equal("Insert", subscriptionRecord.Operation);
        Assert.Equal("42", subscriptionRecord.PrimaryKey);
        Assert.Equal("open", subscriptionRecord.NewValues["status"]);

        var subscribeCall = Assert.Single(invoker.Calls, call => call.Method.EndsWith("/Subscribe", StringComparison.Ordinal));
        var request = (SubscribeRequest)subscribeCall.Request!;
        Assert.Equal("session-1", request.SessionId);
        Assert.Equal("orders", request.TableName);
        Assert.Equal("Insert,Update", request.Operations);
        Assert.Equal("status = 'open'", request.Predicate);
        Assert.Equal(["id", "status"], request.Columns);
        Assert.Equal(5, request.ResumeCommitSeq);

        Assert.True(await connection.UnsubscribeAsync("sub-1", TestContext.Current.CancellationToken));
        var unsubscribeCall = Assert.Single(invoker.Calls, call => call.Method.EndsWith("/Unsubscribe", StringComparison.Ordinal));
        Assert.Equal("sub-1", ((UnsubscribeRequest)unsubscribeCall.Request!).SubscriptionId);
    }

    [Fact]
    public async Task OnChange_InvokesCallbackWrapperForDeliveredChange()
    {
        var invoker = new RecordingCallInvoker(accessToken: "token-abc");
        await using var connection = new SharpCoreDBConnection("Server=localhost;Port=5001;Database=testdb;Username=u;Password=p", invoker);
        await connection.OpenAsync(TestContext.Current.CancellationToken);

        var received = new TaskCompletionSource<ChangeRecord>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var handle = connection.OnChange("orders", change => received.TrySetResult(change));
        var record = await received.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await handle.Completion.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal("orders", record.Table);
        Assert.Equal("42", record.PrimaryKey);
        Assert.Equal(1, record.CommitSeq);
    }
}
