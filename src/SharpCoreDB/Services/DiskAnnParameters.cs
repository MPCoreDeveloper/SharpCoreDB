// <copyright file="DiskAnnParameters.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

/// <summary>
/// The one definition of the <c>USING DISKANN ( key = value, … )</c> parameter list (issue #960): the canonical key
/// names, the bound every value must satisfy, and the parser that turns the text between the parentheses into the
/// canonical map <see cref="PersistedIndexDto.Parameters"/> carries.
/// <para>
/// The bounds live here, in the engine, because the DDL has to refuse a value before anything is registered, while the
/// graph itself lives in the optional <c>SharpCoreDB.VectorSearch</c> package: <c>DiskAnnConfig.Validate</c> asks this
/// class the same question, so the statement and the engine can never disagree about what a legal
/// <c>max_neighbors</c> is.
/// </para>
/// <para>
/// A map that does not name a key means the documented default for it — never a guess. The map is what a reopened
/// database reads to rebuild the index, so it is stored canonically: keys lower-case and sorted, values formatted with
/// the invariant culture.
/// </para>
/// </summary>
public static class DiskAnnParameters
{
    /// <summary>The SQL key of <c>DiskAnnConfig.MaxNeighbors</c>: edges kept per node (R in the Vamana paper).</summary>
    public const string MaxNeighbors = "max_neighbors";

    /// <summary>The SQL key of <c>DiskAnnConfig.ConstructionSearchListSize</c>: build-time search width (L_build).</summary>
    public const string ConstructionListSize = "construction_list_size";

    /// <summary>The SQL key of <c>DiskAnnConfig.QuerySearchListSize</c>: query-time search width (L_search).</summary>
    public const string QueryListSize = "query_list_size";

    /// <summary>The SQL key of <c>DiskAnnConfig.Alpha</c>: the Vamana robust-prune diversity factor.</summary>
    public const string Alpha = "alpha";

    /// <summary>The SQL key of <c>DiskAnnConfig.BuildPasses</c>: the number of Vamana refinement passes.</summary>
    public const string BuildPasses = "build_passes";

    /// <summary>
    /// The SQL key of <c>DiskAnnConfig.TargetRecall</c>. Recorded and validated, but informational: it names the
    /// recall a tuning exercise is aiming for and does not drive a query-time beam — the beam is <c>k</c> and
    /// <see cref="QueryListSize"/> (see <c>docs/Vectors/DISKANN_SQL_DDL.md</c>).
    /// </summary>
    public const string TargetRecall = "target_recall";

    /// <summary>The smallest <see cref="MaxNeighbors"/> a graph can be built with.</summary>
    public const int MinMaxNeighbors = 4;

    /// <summary>The largest <see cref="MaxNeighbors"/> a graph can be built with.</summary>
    public const int MaxMaxNeighbors = 256;

    /// <summary>The smallest construction or query search list a graph can be built with.</summary>
    public const int MinListSize = 10;

    /// <summary>The largest construction or query search list a graph can be built with.</summary>
    public const int MaxListSize = 10_000;

    /// <summary>The smallest <see cref="Alpha"/> a graph can be built with (1.0 switches the robust prune off).</summary>
    public const double MinAlpha = 1.0;

    /// <summary>The smallest number of Vamana refinement passes.</summary>
    public const int MinBuildPasses = 1;

    /// <summary>The largest <see cref="TargetRecall"/> — a recall is a fraction at most 1.0.</summary>
    public const double MaxTargetRecall = 1.0;

    /// <summary>The canonical key order of the parameter map (the sorted order the persisted map carries).</summary>
    private static readonly string[] CanonicalKeys =
        [Alpha, BuildPasses, ConstructionListSize, MaxNeighbors, QueryListSize, TargetRecall];

    /// <summary>
    /// Parses the text between the parentheses of <c>USING DISKANN ( … )</c> into the canonical parameter map.
    /// </summary>
    /// <param name="parameterList">The list text — for example <c>max_neighbors = 64, query_list_size = 200</c>.</param>
    /// <returns>The canonical map: lower-case keys in ordinal order, values formatted with the invariant culture.</returns>
    /// <exception cref="InvalidOperationException">
    /// An entry is malformed, a key is not one of the six documented keys, a value is not a number of the right shape,
    /// or a value is outside its bound. The message names the key or the entry, as every other DDL refusal does.
    /// </exception>
    public static SortedDictionary<string, string> Parse(string parameterList)
    {
        ArgumentNullException.ThrowIfNull(parameterList);

        var parameters = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (parameterList.Trim().Length == 0)
        {
            // `USING DISKANN ()` names no knob: the defaults, exactly like the bare form.
            return parameters;
        }

        foreach (var rawEntry in parameterList.Split(','))
        {
            var entry = rawEntry.Trim();
            if (entry.Length == 0)
            {
                throw new InvalidOperationException(
                    $"USING DISKANN parameter list has an empty entry: ({parameterList.Trim()})");
            }

            int equals = entry.IndexOf('=');
            if (equals < 0)
            {
                throw new InvalidOperationException(
                    $"USING DISKANN parameter '{entry}' must be written key = value");
            }

            var key = entry[..equals].Trim().ToLowerInvariant();
            var value = entry[(equals + 1)..].Trim();

            if (Array.IndexOf(CanonicalKeys, key) < 0)
            {
                throw new InvalidOperationException(
                    $"USING DISKANN does not know the parameter '{key}' (supported: {string.Join(", ", CanonicalKeys)})");
            }

            if (value.Length == 0)
            {
                throw new InvalidOperationException($"USING DISKANN parameter '{key}' needs a value");
            }

            parameters[key] = CanonicalValue(key, value);
        }

        return parameters;
    }

    /// <summary>
    /// States why <paramref name="value"/> cannot be used for <paramref name="key"/>, or returns <see langword="null"/>
    /// when it can. This is the bound table: the DDL and <c>DiskAnnConfig.Validate</c> both call it.
    /// </summary>
    /// <param name="key">One of the canonical keys (<see cref="MaxNeighbors"/>, …).</param>
    /// <param name="value">The value to check.</param>
    /// <returns>The reason the value is refused, or <see langword="null"/> when it is inside the bound.</returns>
    /// <exception cref="ArgumentException"><paramref name="key"/> is not one of the six documented keys.</exception>
    public static string? FindViolation(string key, double value)
    {
        switch (key)
        {
            case MaxNeighbors:
                return IsWholeNumberIn(value, MinMaxNeighbors, MaxMaxNeighbors)
                    ? null
                    : $"must be a whole number between {MinMaxNeighbors} and {MaxMaxNeighbors}";
            case ConstructionListSize:
            case QueryListSize:
                return IsWholeNumberIn(value, MinListSize, MaxListSize)
                    ? null
                    : $"must be a whole number between {MinListSize} and {MaxListSize}";
            case Alpha:
                return double.IsFinite(value) && value >= MinAlpha
                    ? null
                    : $"must be a finite number of at least {MinAlpha.ToString("R", CultureInfo.InvariantCulture)}";
            case BuildPasses:
                return IsWholeNumberIn(value, MinBuildPasses, int.MaxValue)
                    ? null
                    : $"must be a whole number of at least {MinBuildPasses}";
            case TargetRecall:
                return double.IsFinite(value) && value > 0d && value <= MaxTargetRecall
                    ? null
                    : $"must be greater than 0 and at most {MaxTargetRecall.ToString("R", CultureInfo.InvariantCulture)}";
            default:
                throw new ArgumentException($"Unknown DISKANN parameter '{key}'", nameof(key));
        }
    }

    /// <summary>
    /// Throws an <see cref="ArgumentOutOfRangeException"/> naming <paramref name="key"/> when
    /// <paramref name="value"/> is outside its bound — the arm the graph's own constructor uses.
    /// </summary>
    /// <param name="key">One of the canonical keys.</param>
    /// <param name="value">The value to check.</param>
    /// <exception cref="ArgumentOutOfRangeException">The value is outside the bound of <paramref name="key"/>.</exception>
    public static void Validate(string key, double value)
    {
        if (FindViolation(key, value) is not { } reason)
        {
            return;
        }

        throw new ArgumentOutOfRangeException(
            key,
            value,
            $"USING DISKANN parameter '{key}' {reason}");
    }

    /// <summary>
    /// Reads a whole-number parameter from a persisted map, falling back to <paramref name="fallback"/> when the map
    /// does not name it.
    /// </summary>
    /// <param name="parameters">The canonical map, or <see langword="null"/> when the statement named none.</param>
    /// <param name="key">One of the canonical keys.</param>
    /// <param name="fallback">The value to use when the map does not name <paramref name="key"/>.</param>
    /// <returns>The configured value.</returns>
    /// <exception cref="InvalidOperationException">
    /// The stored value is not a whole number or is outside the bound — a map that did not come from
    /// <see cref="Parse"/> and cannot be trusted.
    /// </exception>
    public static int ReadInt(IReadOnlyDictionary<string, string>? parameters, string key, int fallback)
    {
        if (!TryGet(parameters, key, out var text))
        {
            return fallback;
        }

        return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
            ? (int)Checked(key, value)
            : throw new InvalidOperationException(
                $"USING DISKANN parameter '{key}' must be a whole number, got '{text}'");
    }

    /// <summary>
    /// Reads a real-number parameter from a persisted map, falling back to <paramref name="fallback"/> when the map
    /// does not name it.
    /// </summary>
    /// <param name="parameters">The canonical map, or <see langword="null"/> when the statement named none.</param>
    /// <param name="key">One of the canonical keys.</param>
    /// <param name="fallback">The value to use when the map does not name <paramref name="key"/>.</param>
    /// <returns>The configured value.</returns>
    /// <exception cref="InvalidOperationException">
    /// The stored value is not a finite number or is outside the bound.
    /// </exception>
    public static double ReadDouble(IReadOnlyDictionary<string, string>? parameters, string key, double fallback)
    {
        if (!TryGet(parameters, key, out var text))
        {
            return fallback;
        }

        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) &&
            double.IsFinite(value)
            ? Checked(key, value)
            : throw new InvalidOperationException(
                $"USING DISKANN parameter '{key}' must be a finite number, got '{text}'");
    }

    /// <summary>
    /// Formats a persisted map as the SQL clause that declares it, so a statement rebuilt from a definition (the
    /// logical copy, a rebuild) names the same knobs as the original.
    /// </summary>
    /// <param name="parameters">The canonical map, or <see langword="null"/>.</param>
    /// <returns>
    /// <c>" (alpha = 1.2, max_neighbors = 64)"</c> — a leading space included so it can follow the algorithm token —
    /// or the empty string when the map names nothing.
    /// </returns>
    public static string FormatClause(IReadOnlyDictionary<string, string>? parameters)
    {
        if (parameters is null || parameters.Count == 0)
        {
            return string.Empty;
        }

        var ordered = new List<string>(parameters.Count);
        foreach (var key in CanonicalKeys)
        {
            if (TryGet(parameters, key, out var value))
            {
                ordered.Add($"{key} = {value}");
            }
        }

        foreach (var pair in parameters.Where(pair => Array.IndexOf(CanonicalKeys, pair.Key.ToLowerInvariant()) < 0))
        {
            ordered.Add($"{pair.Key.ToLowerInvariant()} = {pair.Value}");
        }

        return ordered.Count == 0 ? string.Empty : $" ({string.Join(", ", ordered)})";
    }

    /// <summary>Turns one value into its canonical text, refusing anything the bound table rejects.</summary>
    /// <param name="key">The canonical key.</param>
    /// <param name="text">The value as written in the statement.</param>
    /// <returns>The canonical value text.</returns>
    private static string CanonicalValue(string key, string text)
    {
        if (IsWholeNumberKey(key))
        {
            if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int whole))
            {
                throw new InvalidOperationException(
                    $"USING DISKANN parameter '{key}' must be a whole number, got '{text}'");
            }

            ThrowIfOutOfRange(key, whole, text);
            return whole.ToString(CultureInfo.InvariantCulture);
        }

        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double real) ||
            !double.IsFinite(real))
        {
            throw new InvalidOperationException(
                $"USING DISKANN parameter '{key}' must be a finite number, got '{text}'");
        }

        ThrowIfOutOfRange(key, real, text);
        return real.ToString("R", CultureInfo.InvariantCulture);
    }

    /// <summary>Refuses a value the bound table rejects, as the DDL has always refused an unusable argument.</summary>
    /// <param name="key">The canonical key.</param>
    /// <param name="value">The parsed value.</param>
    /// <param name="text">The value as written, for the message.</param>
    private static void ThrowIfOutOfRange(string key, double value, string text)
    {
        if (FindViolation(key, value) is { } reason)
        {
            throw new InvalidOperationException(
                $"USING DISKANN parameter '{key}' {reason} (got '{text}')");
        }
    }

    /// <summary>Checks an already-parsed value against the bound table, or throws.</summary>
    /// <param name="key">The canonical key.</param>
    /// <param name="value">The parsed value.</param>
    /// <returns>The value, so the call sites can return it.</returns>
    private static double Checked(string key, double value)
    {
        if (FindViolation(key, value) is { } reason)
        {
            throw new InvalidOperationException($"USING DISKANN parameter '{key}' {reason}");
        }

        return value;
    }

    /// <summary>Whether a key's value is a whole number.</summary>
    /// <param name="key">The canonical key.</param>
    /// <returns><see langword="true"/> for the four count-valued keys.</returns>
    private static bool IsWholeNumberKey(string key) =>
        key is MaxNeighbors or ConstructionListSize or QueryListSize or BuildPasses;

    /// <summary>Whether a value is a whole number inside an inclusive range.</summary>
    /// <param name="value">The value to check.</param>
    /// <param name="minimum">The inclusive lower bound.</param>
    /// <param name="maximum">The inclusive upper bound.</param>
    /// <returns><see langword="true"/> when the value is a whole number in the range.</returns>
    private static bool IsWholeNumberIn(double value, int minimum, int maximum) =>
        double.IsFinite(value) && double.IsInteger(value) && value >= minimum && value <= maximum;

    /// <summary>Finds a key in a persisted map, ignoring the key's case.</summary>
    /// <param name="parameters">The map, or <see langword="null"/>.</param>
    /// <param name="key">The canonical key.</param>
    /// <param name="value">The stored value when found.</param>
    /// <returns><see langword="true"/> when the map names the key.</returns>
    private static bool TryGet(IReadOnlyDictionary<string, string>? parameters, string key, out string value)
    {
        value = string.Empty;
        if (parameters is null)
        {
            return false;
        }

        if (parameters.TryGetValue(key, out var direct))
        {
            value = direct;
            return true;
        }

        // The stored map is canonical (lower-case keys), but a hand-edited or older one may not be: look the key up
        // ignoring case rather than requiring the exact spelling.
        var match = parameters.FirstOrDefault(
            pair => string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase));
        if (match.Key is null)
        {
            return false;
        }

        value = match.Value;
        return true;
    }
}
