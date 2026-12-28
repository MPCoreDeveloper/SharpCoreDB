// <copyright file="DiskAnnIndex.Quantized.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License.
// </copyright>

namespace SharpCoreDB.VectorSearch.Index;

using SharpCoreDB.VectorSearch;

/// <summary>
/// The optional scalar-quantized traversal of <see cref="DiskAnnIndex"/> (issue #966, spec 016 FR-016, plan §E8
/// step 1): the beam measures candidates against one-byte-per-dimension codes and re-scores its best
/// <see cref="DiskAnnConfig.RescoreDepth"/> candidates at full precision before the answer is cut to k.
/// </summary>
/// <remarks>
/// <para>
/// <b>What is saved, and what is not.</b> The codes are one byte per dimension where the vectors are four, so the
/// traversal form is 4× smaller (1536 bytes instead of 6144 for a 1536-dimensional vector). The float32 store stays
/// in memory, because it is what the re-score, the robust prune and the medoid read — so an in-memory quantized
/// graph holds <i>both</i> and costs 1.25× the unquantized one. The 4× becomes a total saving only once the
/// full-precision store stops living in RAM, which is the on-disk step the epic gates on the 1M-vector measurement
/// (issue #966 T045/T046, plan §E8 step 2). <see cref="TraversalCodeBytes"/> and
/// <see cref="FullPrecisionVectorBytes"/> report the two halves separately so the measurement can cite them.
/// </para>
/// <para>
/// <b>What is published, and when.</b> The calibrated quantizer and the codes live in one immutable
/// <see cref="QuantizedVectors"/> that is built under the write lock before a graph is built, so a search either
/// sees a complete code store or none. A slot appended to a live graph gets its code before it is linked into the
/// adjacency, so no reader can traverse a slot whose code was never written.
/// </para>
/// </remarks>
public sealed partial class DiskAnnIndex
{
    private volatile QuantizedVectors? _quantized;

    /// <summary>
    /// Gets whether this index traverses a quantized code store. Derived from the configuration, not from the
    /// published store: a quantized index is quantized before its first build, too.
    /// </summary>
    public bool IsQuantized => _config.Quantization != DiskAnnQuantization.None;

    /// <summary>
    /// Gets the bytes the float32 vectors occupy — the full-precision store the re-score reads.
    /// </summary>
    public long FullPrecisionVectorBytes => (long)_length * _config.Dimensions * sizeof(float);

    /// <summary>
    /// Gets the bytes the quantized traversal codes occupy: one byte per dimension per slot, zero when the index
    /// is not quantized (issue #966).
    /// </summary>
    public long TraversalCodeBytes => _quantized is null ? 0 : (long)_length * _config.Dimensions;

    /// <summary>
    /// Gets the bytes the serialized quantizer calibration occupies
    /// (<c>[dims:4][min|scale|invScale: dims × 4]</c>), zero when the index is not quantized.
    /// </summary>
    public long QuantizerCalibrationBytes
        => _quantized is null ? 0 : 4 + ((long)_config.Dimensions * sizeof(float) * 3);

    /// <summary>
    /// Calibrates the quantizer over the vectors the store holds and writes one code per slot (issue #966). Called
    /// under the write lock at the start of <see cref="BuildGraph"/>, so a rebuild after an invalidation or a
    /// compaction re-calibrates on the rows that are actually there.
    /// </summary>
    private void EnsureQuantized()
    {
        if (!IsQuantized || _length == 0)
        {
            // Nothing to quantize (or nothing to quantize it for): an unquantized index keeps no code store at all.
            _quantized = null;
            return;
        }

        int dimensions = _config.Dimensions;
        var quantizer = new ScalarQuantizer();

        // Calibration reads every slot in the store, tombstoned ones included: their vectors are still in the buffer
        // and only widen the per-dimension range, which costs a sliver of resolution and no correctness.
        quantizer.Calibrate(_data.AsSpan(0, _length * dimensions), _length, dimensions);

        var codes = new byte[_capacity * dimensions];
        for (int slot = 0; slot < _length; slot++)
        {
            quantizer.Quantize(SlotVector(slot), codes.AsSpan(slot * dimensions, dimensions));
        }

        _quantized = new QuantizedVectors(quantizer, codes);
    }

    /// <summary>
    /// Writes one vector's code into the published store, when there is one. The code is written before the slot is
    /// linked into the adjacency, so a concurrent traversal can never read a slot whose code is missing.
    /// </summary>
    /// <param name="slot">The slot the vector lives at.</param>
    /// <param name="vector">The full-precision vector.</param>
    private void WriteCode(int slot, ReadOnlySpan<float> vector)
    {
        QuantizedVectors? quantized = _quantized;
        if (quantized is null)
        {
            return;
        }

        int dimensions = _config.Dimensions;
        quantized.Quantizer.Quantize(vector, quantized.Codes.AsSpan(slot * dimensions, dimensions));
    }

    /// <summary>
    /// The asymmetric distance from a float32 query to a slot's code — the query stays exact, only the target is
    /// quantized, which is more accurate than quantizing both sides (<see cref="ScalarQuantizer"/>).
    /// </summary>
    /// <param name="query">The full-precision query.</param>
    /// <param name="slot">The slot to measure.</param>
    /// <param name="quantized">The published code store.</param>
    /// <returns>The approximate distance, in the same sign convention as the exact one.</returns>
    private float QuantizedDistanceTo(ReadOnlySpan<float> query, int slot, QuantizedVectors quantized)
    {
        int dimensions = _config.Dimensions;
        return quantized.Quantizer.DistanceQuantized(
            query,
            quantized.Codes.AsSpan(slot * dimensions, dimensions),
            _config.DistanceFunction);
    }

    /// <summary>
    /// Re-scores the traversal's best <see cref="DiskAnnConfig.RescoreDepth"/> candidates against the
    /// full-precision vectors (issue #966).
    /// </summary>
    /// <remarks>
    /// The hits arrive ordered by their quantized distance, so the first <c>min(rescore_depth, hits.Count)</c>
    /// entries are the ones worth re-measuring. They are re-measured, re-sorted by the exact distance, and the rest
    /// keep their approximate distance and relative order — a query asking for more than the depth therefore gets
    /// exact distances for the prefix and approximate ones after it, which the configuration's XML docs say.
    /// </remarks>
    /// <param name="query">The full-precision query.</param>
    /// <param name="hits">The traversal's candidates, re-ordered in place.</param>
    /// <param name="counters">The per-query counters, so the re-score's distances are counted too.</param>
    private void ApplyRescore(
        ReadOnlySpan<float> query,
        List<(int Slot, float Distance)> hits,
        SearchCounters? counters)
    {
        int rescoreDepth = _config.RescoreDepth;
        if (_quantized is null || rescoreDepth <= 0 || hits.Count == 0)
        {
            return;
        }

        int rescore = Math.Min(rescoreDepth, hits.Count);
        bool cosine = _config.DistanceFunction == DistanceFunction.Cosine;
        float querySquaredNorm = cosine ? DistanceMetrics.SquaredNorm(query) : 0f;

        for (int i = 0; i < rescore; i++)
        {
            int slot = hits[i].Slot;
            hits[i] = (slot, DistanceTo(query, slot, cosine, querySquaredNorm));
            counters?.CountDistance();
        }

        hits.Sort(0, rescore, SlotDistanceOrder.Instance);
    }

    /// <summary>The published quantized traversal store: the calibrated quantizer and one code per slot.</summary>
    /// <param name="Quantizer">The quantizer every code was produced with.</param>
    /// <param name="Codes">The codes, <c>dimensions</c> bytes per slot, sized to the storage capacity.</param>
    private sealed record QuantizedVectors(ScalarQuantizer Quantizer, byte[] Codes);

    /// <summary>
    /// Orders candidates by ascending distance, ties broken by slot — the same order the traversal publishes, so a
    /// re-score cannot flip two equidistant rows arbitrarily.
    /// </summary>
    private sealed class SlotDistanceOrder : IComparer<(int Slot, float Distance)>
    {
        /// <summary>The shared instance: a comparer per query would be an allocation per query.</summary>
        public static readonly SlotDistanceOrder Instance = new();

        /// <inheritdoc />
        public int Compare((int Slot, float Distance) x, (int Slot, float Distance) y)
        {
            int byDistance = x.Distance.CompareTo(y.Distance);
            return byDistance != 0 ? byDistance : x.Slot.CompareTo(y.Slot);
        }
    }
}
