// <copyright file="RecordsFormatTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. Cases ported from munarium-datastore records.rs format id.
// </copyright>

using SharpCoreDB.VectorSearch.Artifacts;
using SharpCoreDB.VectorSearch.Records;
using Xunit;

namespace SharpCoreDB.VectorSearch.Tests;

/// <summary>
/// The records format id is a contract, not a comment: <c>@2</c> adds an optional metadata map, a
/// <c>@1</c> body cannot carry one, and the same content serializes to the same bytes whatever order
/// the caller's dictionary happened to be in.
/// </summary>
public class RecordsFormatTests
{
    [Fact]
    public void Records_V2_RoundTripsAMetadataMap()
    {
        ChunkRecord record = Rec("c1", new Dictionary<string, string> { ["language"] = "nl", ["page"] = "12" });
        RecordsBlob blob = ChunkRecords.Write([record], ChunkRecords.FormatV2);

        ChunkRecord read = Assert.Single(ChunkRecords.Read(blob.Body, blob.Index, ChunkRecords.FormatV2));

        Assert.NotNull(read.Metadata);
        Assert.Equal("nl", read.Metadata!["language"]);
        Assert.Equal("12", read.Metadata["page"]);
    }

    [Fact]
    public void Records_TheSameMapInADifferentOrder_IsTheSameBytes()
    {
        var one = new Dictionary<string, string> { ["b"] = "2", ["a"] = "1" };
        var two = new Dictionary<string, string> { ["a"] = "1", ["b"] = "2" };

        Assert.Equal(
            ChunkRecords.Write([Rec("c1", one)]).Body,
            ChunkRecords.Write([Rec("c1", two)]).Body);
    }

    [Fact]
    public void Records_V1_RefusesARecordThatCarriesMetadata()
    {
        var ex = Assert.Throws<ArtifactException>(
            () => ChunkRecords.Write(
                [Rec("c1", new Dictionary<string, string> { ["a"] = "1" })],
                ChunkRecords.FormatV1));

        Assert.Equal(ArtifactErrorKind.Invalid, ex.Kind);
        Assert.Contains(ChunkRecords.FormatV1, ex.Message);
    }

    [Fact]
    public void Records_AV2BodyReadAsV1_IsRefusedRatherThanLosingTheMetadata()
    {
        RecordsBlob blob = ChunkRecords.Write([Rec("c1", new Dictionary<string, string> { ["a"] = "1" })]);

        var ex = Assert.Throws<ArtifactException>(
            () => ChunkRecords.Read(blob.Body, blob.Index, ChunkRecords.FormatV1));

        Assert.Equal(ArtifactErrorKind.Integrity, ex.Kind);
        Assert.Contains("metadata", ex.Message);
    }

    [Fact]
    public void Records_AV1BodyStillReadsAsV1()
    {
        RecordsBlob blob = ChunkRecords.Write([Rec("c1")], ChunkRecords.FormatV1);

        ChunkRecord read = Assert.Single(ChunkRecords.Read(blob.Body, blob.Index, ChunkRecords.FormatV1));

        Assert.Equal("c1", read.ChunkId);
        Assert.Null(read.Metadata);
    }

    [Fact]
    public void Records_AnUnknownFormat_IsUnsupported()
    {
        var ex = Assert.Throws<ArtifactException>(() => ChunkRecords.Write([Rec("c1")], "sharpcoredb-records@9"));

        Assert.Equal(ArtifactErrorKind.Unsupported, ex.Kind);
    }

    private static ChunkRecord Rec(string id, IReadOnlyDictionary<string, string>? metadata = null) => new()
    {
        ChunkId = id,
        SourceId = "src-1",
        SourcePath = "a/b.md",
        Ordinal = 0,
        Text = "body of " + id,
        TextSha256 = new string('0', 64),
        Metadata = metadata,
    };
}
