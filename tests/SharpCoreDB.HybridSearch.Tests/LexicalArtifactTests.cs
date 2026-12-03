// <copyright file="LexicalArtifactTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

using SharpCoreDB.Search.Lexical;
using SharpCoreDB.VectorSearch.Artifacts;
using SharpCoreDB.VectorSearch.Store;
using Xunit;

namespace SharpCoreDB.HybridSearch.Tests;

/// <summary>
/// End to end across the three packages: a real lexical index is serialized by the search package,
/// sealed as an opaque component by the artifact layer, verified on open, and searched again through
/// the hybrid package's reader — with no database or server in the loop.
/// </summary>
public class LexicalArtifactTests
{
    private const int Dimensions = 4;

    [Fact]
    public void ASealedLexicalComponent_AnswersAQueryThroughTheReader()
    {
        string directory = Path.Combine(Path.GetTempPath(), "scdb-lexart-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        try
        {
            var store = new LocalFileStore(directory);

            string[] texts = ["the city and its press", "boston tea destroyed", "a travel narrative"];
            var lexicalIndex = new FullTextIndex();
            for (int i = 0; i < texts.Length; i++)
            {
                lexicalIndex.Add(i, texts[i]);
            }

            var termCount = new HashSet<string>(StringComparer.Ordinal);
            foreach (string text in texts)
            {
                foreach (string term in LexicalAnalyzer.Terms(text))
                {
                    termCount.Add(term);
                }
            }

            var writer = new ShardWriter();
            for (int i = 0; i < texts.Length; i++)
            {
                var embedding = new float[Dimensions];
                embedding[i] = 1f;
                writer.Add(new PreparedChunk
                {
                    ChunkId = "c" + (i + 1),
                    SourceId = "src-1",
                    SourcePath = "docs/a.md",
                    Ordinal = (uint)i,
                    Text = texts[i],
                    Embedding = embedding,
                });
            }

            writer.AddLexical(new LexicalComponent
            {
                Bytes = LexicalIndexBlob.Write(lexicalIndex),
                Documents = lexicalIndex.DocumentCount,
                Terms = termCount.Count,
            });

            BuildSpec spec = SealingPlan.CreateBuildSpec("col-1", Dimensions);
            ArtifactBuildPlan plan = SealingPlan.CreateBuildPlan(withVectors: true, withLexical: true);
            SealedArtifact sealedArtifact = writer.Seal(spec, plan, store);
            sealedArtifact.PublishManifest(store);

            using OpenShard shard = OpenShard.Open(
                store,
                sealedArtifact.ArtifactId,
                lexicalFactory: LexicalIndexReader.FromBytes);

            Assert.True(shard.HasLexicalLeg);
            Assert.Equal(termCount.Count, shard.Manifest.Counts.Terms);

            IReadOnlyList<LexicalShardCandidate> hits = shard.LexicalCandidates("boston tea", 1);
            Assert.Single(hits);
            Assert.Equal("c2", hits[0].ChunkId);
            Assert.True(hits[0].Score > 0f);

            // The vector leg and the records still answer from the same opened artifact.
            Assert.Equal(3, shard.Count);
            Assert.Equal("c2", shard.VectorCandidates([0f, 1f, 0f, 0f], 1)[0].ChunkId);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
