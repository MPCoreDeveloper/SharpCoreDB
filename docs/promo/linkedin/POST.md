# LinkedIn posts — DiskANN in SharpCoreDB

Two ready-to-post variants plus alt text. Images are rendered by
[`make-images.ps1`](make-images.ps1) (`did-you-know-diskann.png`, `one-file-vectors.png`, 1200×1200).

Every number below is a measured figure from [`../../Vectors/PERFORMANCE_NOTES.md`](../../Vectors/PERFORMANCE_NOTES.md);
the claims that are *not* true yet are listed under **Do not say**.

---

## Variant A — "Did you know" (image: `did-you-know-diskann.png`)

> **Did you know SharpCoreDB also has… DiskANN?** 🧠
>
> Everyone reaches for a separate vector database the moment an app needs embeddings. SharpCoreDB just ships the graph
> index in the same encrypted `.scdb` file:
>
> **`CREATE VECTOR INDEX vx ON docs(embedding) USING DISKANN;`**
>
> It is a real **Vamana** graph — robust prune with α = 1.2, greedy beam search, incremental insert without a rebuild,
> tombstones with compaction, a sealed graph artifact, and a search that explains itself — written in **pure C#** for
> .NET 11. No native library, no sidecar, no second datastore.
>
> Measured on 100,000 × 128-dim vectors: **7.0× faster than the exact scan at 80.6% recall@10**, or **22.5× at 73.0%**
> with one extra build pass. **184 bytes allocated per query.**
>
> And it composes: DiskANN is the vector leg, `SharpCoreDB.HybridSearch` fuses it with BM25 **by rank**, and GraphRAG
> traverses the graph over the same tables. AES-256-GCM encryption at rest, ACID transactions, all the way down.
>
> The boring-but-important part: the graph is only half the job. Index parameters, restart persistence, filtered search
> and letting GraphRAG use the index are tracked in the open — epic #968 →
> https://github.com/MPCoreDeveloper/SharpCoreDB/issues/968
>
> MIT · .NET 11 · https://github.com/MPCoreDeveloper/SharpCoreDB
>
> #dotnet #csharp #vectordatabase #diskann #rag #graphrag #embeddings #opensource

## Variant B — "Your database shouldn't need a second database" (image: `one-file-vectors.png`)

> **Your database shouldn't need a second database for vectors.**
>
> The usual answer to "we need embeddings" is another service, another backup, another thing to secure. SharpCoreDB's
> answer fits in one file: AES-256-GCM encrypted SQL, BM25 keyword search, and a **DiskANN (Vamana)** vector index —
> `FLAT` for exact, `HNSW` for speed, `DISKANN` for large corpora.
>
> - 1 file, encrypted at rest
> - 0 native dependencies — the graph is C#
> - 3 vector engines behind one `CREATE VECTOR INDEX`
> - hybrid retrieval that fuses BM25 + vectors by rank, not by a made-up weight
> - GraphRAG over the same tables
>
> Measured, not claimed: 7.0× over the exact scan at 80.6% recall@10 (100K vectors, 184 B per query) —
> https://github.com/MPCoreDeveloper/SharpCoreDB/blob/master/docs/Vectors/PERFORMANCE_NOTES.md
>
> Honest footnote: the engine is an in-memory Vamana graph today — no mmap, no product quantization on the search path
> yet. The roadmap (epic #968) says exactly what is done and what is next.
>
> MIT · .NET 11 · https://github.com/MPCoreDeveloper/SharpCoreDB
>
> #dotnet #csharp #diskann #ann #vectorsearch #rag #opensource

---

## Variant C — origin story, short (recommended; pairs with either image)

> **DiskANN ended up in SharpCoreDB almost by accident — and it belongs there.**
>
> I wanted to use **Munarium**, Tyler Jensen's retrieval engine written in Rust, together with SharpCoreDB. He was
> generous about it: port it, he said. So I started porting it to .NET.
>
> Halfway in, the shape of the thing became clear. The part that made vector search fast was not application logic — it
> was an *index*. And an index belongs one layer down, in the database.
>
> So DiskANN lives in the engine now:
>
> 🔹 `VectorSearch/Index/DiskAnnIndex.Graph.cs` — a real Vamana graph (robust prune, α 1.2, greedy beam search)
> 🔹 `DiskAnnIndex.Incremental.cs` — insert without a rebuild; tombstones + compaction
> 🔹 `DiskAnnIndex.GraphBytes.cs` — the sealed graph artifact, verified like the rest of the index
> 🔹 `CREATE VECTOR INDEX … USING DISKANN` in SQL
>
> 100,000 vectors: **7.0× the exact scan at 80.6% recall@10**, 22.5× at 73.0% — 184 bytes per query.
>
> Munarium.NET still gets its DiskANN. It calls the engine instead of owning it.
>
> Thank you Tyler 🙏
>
> 🔗 https://github.com/MPCoreDeveloper/SharpCoreDB
> 📄 docs/Vectors/DISKANN.md
>
> #dotnet #csharp #diskann #vectorsearch #rag #opensource

**Even shorter (hook only, ~70 words)** — use it when you want the image to carry the detail:

> **DiskANN ended up in SharpCoreDB almost by accident.**
>
> I wanted to use Munarium — Tyler Jensen's Rust retrieval engine — with SharpCoreDB. He said: port it. Halfway through
> I realised the fast part wasn't application logic, it was an index. And an index belongs in the database, not above it.
>
> So `CREATE VECTOR INDEX … USING DISKANN` is engine code now, and Munarium.NET calls it instead of owning it.
>
> Thanks Tyler 🙏 → github.com/MPCoreDeveloper/SharpCoreDB

## Alt text (accessibility — paste into LinkedIn's "alt text" field)

**`did-you-know-diskann.png`**
> Dark card: "Did you know SharpCoreDB also has… DiskANN", described as a Vamana graph vector index in pure C# inside one
> encrypted .scdb file. Four chips: `CREATE VECTOR INDEX … USING DISKANN`; 22.5× faster than the exact scan at 100K
> vectors; incremental insert with no rebuild, tombstones and compaction; GraphRAG + BM25 hybrid retrieval fused by rank.
> Footnote: 100,000 × 128-dim vectors, 3 build passes, recall@10 73.0% versus the exact index. Footer:
> github.com/MPCoreDeveloper/SharpCoreDB.

**`one-file-vectors.png`**
> Dark card: "Your database shouldn't need a second database for vectors." Sub-line: AES-256-GCM encrypted SQL, BM25
> keyword search and a DiskANN (Vamana) vector index in one .scdb file. Three tiles: 1 file (encrypted at rest),
> 0 native (pure C# / .NET 11), 3 engines (FLAT, HNSW, DISKANN). A code chip with
> `CREATE VECTOR INDEX vx ON docs(embedding) USING DISKANN;`. A line reading "Measured, not claimed: 7.0× at 80.6%
> recall@10 over the exact scan, 22.5× at 73.0% — 100,000 vectors, 184 bytes per query." Footer:
> github.com/MPCoreDeveloper/SharpCoreDB.

## Do not say (the claims that would be wrong today)

- **Not** "on-disk", "memory-mapped", "SSD-resident" or "billion-scale": the engine is an in-memory Vamana graph. Issue
  #967 corrected the source docs that overstated this; the on-disk decision is gated on a measurement in #966.
- **Not** "recall 100%" — recall is measured against the exact index (80.6% at L_search=128, 94.9% at L_search=512 on the
  recorded corpus), and it is a tunable trade, not a guarantee.
- **Fine to say now** (they shipped): SQL knobs — `USING DISKANN (max_neighbors = 64, query_list_size = 200)` (#960);
  a built graph survives a restart (#961); a `WHERE` that reduces to a key set is answered from the graph (#965). Still
  **not** "any filter uses the index" — any other `WHERE` scans.
- Do not compare against another product's benchmark number; quote the ratio against SharpCoreDB's own exact scan and
  link the notes file.
