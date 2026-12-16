// <copyright file="UpdateSet.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.DataStructures;

using System.Collections.Generic;

/// <summary>
/// The SET assignments of one UPDATE operation: either a <b>single</b> column/value pair — the shape the
/// SQL batch classifier's canonical <c>UPDATE t SET col = literal WHERE ...</c> statement produces — or the
/// caller's dictionary for multi-column statements and the public single-row API.
/// </summary>
/// <remarks>
/// <para>
/// Why it exists (U1, 2026-12-16, <c>docs/performance/UPDATE_REGRESSION_AND_CRUD_INVESTIGATION.md</c> §5).
/// The classifier allocated a <c>new Dictionary&lt;string, object&gt;</c> per statement (one entry, default
/// comparer) and the UPDATE core read it through <c>ContainsKey</c>, <c>TryGetValue</c>, <c>Keys</c>, the
/// indexer and enumeration. The profiled <c>parse</c> stage measured that dictionary at <b>≈ 220 B of the
/// 487 B per statement</b> — the largest single piece of the stage — for every canonical batch UPDATE.
/// </para>
/// <para>
/// The single-assignment form carries the two values inline, so the classifier allocates no dictionary and
/// the core's membership tests are one ordinal string compare. Semantics are identical to the
/// <see cref="Dictionary{TKey, TValue}"/> the classifier used to build: <c>TryGetValue</c>/<c>ContainsKey</c>
/// on the single form compare with <see cref="StringComparison.Ordinal"/> (the default comparer of that
/// dictionary), and a well-formed single form always has one entry, exactly as the dictionary did.
/// The implicit conversion from a dictionary keeps every existing call site — the public single-row API,
/// <c>UpdateBatch</c> and the structured batch API — source-compatible.
/// </para>
/// </remarks>
internal readonly struct UpdateSet
{
    private readonly Dictionary<string, object>? _map;
    private readonly string? _column;
    private readonly object? _value;

    /// <summary>Initializes an update set backed by a caller-supplied dictionary (multi-column or public-API shape).</summary>
    /// <param name="map">The assignments; its own comparer decides the key lookups, exactly as before.</param>
    internal UpdateSet(Dictionary<string, object> map)
    {
        ArgumentNullException.ThrowIfNull(map);
        _map = map;
        _column = null;
        _value = null;
    }

    /// <summary>Initializes a single-assignment update set without a dictionary allocation (the classifier's canonical shape).</summary>
    /// <param name="column">The SET column name, exactly as the statement spelled it.</param>
    /// <param name="value">The parsed SET value (<see cref="DBNull.Value"/> for a SQL NULL).</param>
    internal UpdateSet(string column, object? value)
    {
        ArgumentNullException.ThrowIfNull(column);
        _map = null;
        _column = column;
        _value = value;
    }

    /// <summary>
    /// Implicitly wraps a dictionary so existing UPDATE entry points keep accepting one without changes:
    /// the public single-row API, <c>UpdateBatch</c>, the structured batch API and the in-place patchers.
    /// </summary>
    /// <param name="map">The caller's assignments dictionary.</param>
    public static implicit operator UpdateSet(Dictionary<string, object> map) => new(map);

    /// <summary>Gets a value indicating whether this set holds a single assignment (no dictionary backing it).</summary>
    internal bool IsSingle => _map is null;

    /// <summary>Gets the single assigned column name, or <see langword="null"/> when the set is dictionary-backed.</summary>
    internal string? SingleColumn => _column;

    /// <summary>Gets the number of assignments.</summary>
    public int Count
    {
        get
        {
            if (_map is not null)
            {
                return _map.Count;
            }

            return _column is null ? 0 : 1;
        }
    }

    /// <summary>
    /// Returns <c>true</c> when <paramref name="key"/> is one of the assigned columns. The single form
    /// compares with <see cref="StringComparison.Ordinal"/> — the comparer of the dictionary the classifier
    /// used to build — so the result is the same it always was.
    /// </summary>
    /// <param name="key">The column name to look up.</param>
    /// <returns><c>true</c> when the column is assigned.</returns>
    public bool ContainsKey(string key) =>
        _map is not null
            ? _map.ContainsKey(key)
            : string.Equals(_column, key, StringComparison.Ordinal);

    /// <summary>Gets the value assigned to <paramref name="key"/>, if any.</summary>
    /// <param name="key">The column name to look up.</param>
    /// <param name="value">The assigned value when found; otherwise <see langword="null"/>.</param>
    /// <returns><c>true</c> when the column is assigned.</returns>
    public bool TryGetValue(string key, out object? value)
    {
        if (_map is not null)
        {
            if (_map.TryGetValue(key, out var mapped))
            {
                value = mapped;
                return true;
            }

            value = null;
            return false;
        }

        if (string.Equals(_column, key, StringComparison.Ordinal))
        {
            value = _value;
            return true;
        }

        value = null;
        return false;
    }

    /// <summary>Gets the value assigned to <paramref name="key"/>; throws <see cref="KeyNotFoundException"/> when absent.</summary>
    /// <param name="key">The column name to look up.</param>
    public object this[string key]
    {
        get
        {
            if (TryGetValue(key, out var value))
            {
                return value!;
            }

            throw new KeyNotFoundException($"The given key '{key}' was not present in the update set.");
        }
    }

    /// <summary>
    /// Materializes the assignments as a dictionary. The dictionary-backed form returns its own map (the
    /// same reference the caller handed in); only the single-assignment form allocates, and only the rare
    /// key-change validation path of the batch UPDATE calls this.
    /// </summary>
    /// <returns>The assignments as a dictionary.</returns>
    internal Dictionary<string, object> ToDictionary()
    {
        if (_map is not null)
        {
            return _map;
        }

        return new Dictionary<string, object>(1) { [_column!] = _value! };
    }

    /// <summary>
    /// Gets a pattern-based enumerator over the assignments as key/value pairs. The single-assignment form
    /// yields one pair without allocating; the dictionary-backed form wraps the dictionary's own enumerator.
    /// </summary>
    /// <returns>The enumerator.</returns>
    public Enumerator GetEnumerator() => new(this);

    /// <summary>Enumerates the assignments of an <see cref="UpdateSet"/> without boxing.</summary>
    public struct Enumerator
    {
        private readonly UpdateSet _set;
        private readonly bool _isDictionary;
        private Dictionary<string, object>.Enumerator _mapEnumerator;
        private int _index;

        internal Enumerator(UpdateSet set)
        {
            _set = set;
            _index = 0;
            if (set._map is not null)
            {
                _isDictionary = true;
                _mapEnumerator = set._map.GetEnumerator();
            }
            else
            {
                _isDictionary = false;
                _mapEnumerator = default;
            }
        }

        /// <summary>Gets the current assignment.</summary>
        public KeyValuePair<string, object> Current =>
            _isDictionary
                ? _mapEnumerator.Current
                : new KeyValuePair<string, object>(_set._column!, _set._value!);

        /// <summary>Advances to the next assignment.</summary>
        /// <returns><c>true</c> when another assignment follows.</returns>
        public bool MoveNext()
        {
            if (_isDictionary)
            {
                return _mapEnumerator.MoveNext();
            }

            if (_index == 0 && _set._column is not null)
            {
                _index = 1;
                return true;
            }

            return false;
        }
    }
}
