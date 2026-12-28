#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;

namespace SharpCoreDB.DataStructures;

/// <summary>
/// Zero-allocation enumerable returned by <c>ExecuteQueryStruct</c>. Foreach on this concrete
/// type uses <see cref="StructRowQueryEnumerator"/> (no heap allocation); treating it as
/// <c>IEnumerable&lt;StructRow&gt;</c> (LINQ, boxing) uses a small class-based enumerator.
/// <para>
/// Issue #1061: single-file storage has no raw record pages to walk, so its rows arrive already materialised (see
/// <see cref="SingleFileStructRows"/>). Both sources are enumerated through the same enumerator and the same
/// LIMIT/OFFSET handling, so a caller reads the same rows on either layout.
/// </para>
/// </summary>
public readonly struct StructRowQueryEnumerable : IEnumerable<StructRow>
{
    private readonly Table? _table;
    private readonly string? _where;
    private readonly bool _hasRows;
    private readonly int _skipped;
    private readonly int? _limit;
    private readonly List<StructRow>? _rows;

    internal StructRowQueryEnumerable(Table? table, string? where, bool hasRows, int skipped, int? limit)
    {
        _table = table;
        _where = where;
        _hasRows = hasRows;
        _skipped = skipped;
        _limit = limit;
        _rows = null;
    }

    /// <summary>
    /// Wraps rows that were already materialised — the single-file layout's source (issue #1061).
    /// </summary>
    /// <param name="rows">The matching rows, in the order the table returned them.</param>
    /// <param name="skipped">The OFFSET to apply.</param>
    /// <param name="limit">The LIMIT to apply, or <see langword="null"/> for every remaining row.</param>
    internal StructRowQueryEnumerable(List<StructRow>? rows, int skipped, int? limit)
    {
        _table = null;
        _where = null;
        _hasRows = rows is not null;
        _skipped = skipped;
        _limit = limit;
        _rows = rows;
    }

    /// <summary>Gets the allocation-free enumerator.</summary>
    public StructRowQueryEnumerator GetEnumerator() => new(_table, _where, _hasRows, _skipped, _limit, _rows);

    IEnumerator<StructRow> IEnumerable<StructRow>.GetEnumerator()
        => new BoxedEnumerator(_table, _where, _hasRows, _skipped, _limit, _rows);

    IEnumerator IEnumerable.GetEnumerator()
        => ((IEnumerable<StructRow>)this).GetEnumerator();

    private sealed class BoxedEnumerator : IEnumerator<StructRow>
    {
        // NOT readonly: MoveNext mutates the struct enumerator's state.
        private StructRowQueryEnumerator _inner;

        internal BoxedEnumerator(
            Table? table, string? where, bool hasRows, int skipped, int? limit, List<StructRow>? rows = null)
        {
            _inner = new StructRowQueryEnumerator(table, where, hasRows, skipped, limit, rows);
        }

        public StructRow Current => _inner.Current;
        object IEnumerator.Current => _inner.Current;

        public bool MoveNext() => _inner.MoveNext();
        public void Reset() => throw new NotSupportedException();
        public void Dispose() => _inner.Dispose();
    }
}

/// <summary>
/// Allocation-free enumerator for <see cref="StructRowQueryEnumerable"/>. Drives the table-level
/// <see cref="Table.StructRowWhereEnumerator"/> and applies LIMIT/OFFSET; for the single-file layout
/// (issue #1061) it walks the rows that were materialised up front, with the same LIMIT/OFFSET rule.
/// </summary>
public struct StructRowQueryEnumerator : IDisposable
{
    private readonly Table? _table;
    private readonly string? _where;
    private readonly bool _hasRows;
    private readonly int _skipped;
    private readonly int? _limit;
    private readonly List<StructRow>? _materialized;
    private Table.StructRowWhereEnumerator _rows;
    private int _index;
    private bool _initialized;
    private StructRow _current;

    internal StructRowQueryEnumerator(
        Table? table, string? where, bool hasRows, int skipped, int? limit, List<StructRow>? materialized = null)
    {
        _table = table;
        _where = where;
        _hasRows = hasRows;
        _skipped = skipped;
        _limit = limit;
        _materialized = materialized;
        _rows = default;
        _index = 0;
        _initialized = false;
        _current = default;
    }

    /// <summary>Gets the current row.</summary>
    public StructRow Current => _current;

    /// <summary>Advances to the next row (applies OFFSET then LIMIT).</summary>
    public bool MoveNext()
    {
        if (!_initialized)
        {
            _initialized = true;
            if (!_hasRows || (_table is null && _materialized is null))
            {
                return false;
            }

            if (_materialized is null)
            {
                _rows = _table!.ScanStructRowsWhere(_where).GetEnumerator();
            }

            _index = 0;
        }

        if (_materialized is not null)
        {
            return MoveNextMaterialized();
        }

        while (_rows.MoveNext())
        {
            if (_index < _skipped)
            {
                _index++;
                continue;
            }

            if (_limit.HasValue && _index - _skipped >= _limit.Value)
            {
                return false;
            }

            _index++;
            _current = _rows.Current;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Advances over the single-file layout's materialised rows (issue #1061), applying the same OFFSET-then-LIMIT rule
    /// the table-driven path applies.
    /// </summary>
    /// <returns><see langword="true"/> when a row was read into <see cref="Current"/>.</returns>
    private bool MoveNextMaterialized()
    {
        while (_index < _materialized!.Count)
        {
            if (_index < _skipped)
            {
                _index++;
                continue;
            }

            if (_limit.HasValue && _index - _skipped >= _limit.Value)
            {
                return false;
            }

            _index++;
            _current = _materialized[_index - 1];
            return true;
        }

        return false;
    }

    /// <summary>Releases the table-level enumerator (no-op on the allocation-free fast paths).</summary>
    public void Dispose() => _rows.Dispose();
}
