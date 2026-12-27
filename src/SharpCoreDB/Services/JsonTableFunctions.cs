// <copyright file="JsonTableFunctions.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;

/// <summary>
/// SQLite's table-valued JSON functions <c>json_each</c> and <c>json_tree</c> (issue #956): the rows they answer as a
/// FROM source, each of <c>key</c>, <c>value</c>, <c>type</c>, <c>atom</c>, <c>id</c>, <c>parent</c>,
/// <c>fullkey</c> and <c>path</c>.
/// </summary>
/// <remarks>
/// <para>
/// SQLite converts the document to its binary JSONB form and walks that blob, so a row's <c>id</c> and <c>parent</c>
/// are byte offsets of nodes inside that blob rather than sequence numbers. The oracle corpus compares them with live
/// SQLite, so this class lays the document out the same way: a node's payload is the text of its number lexeme, the
/// bytes of its string as written (escapes included), or the sum of its children, with SQLite's header sizes.
/// </para>
/// <para>
/// The traversal is the one SQLite's <c>jsonEachFilter</c>/<c>jsonEachNext</c>/<c>jsonEachColumn</c> perform, so the
/// rows of <c>json_each('{"a":1,"b":[2,3]}')</c> and of a <c>json_tree</c> descent match SQLite byte for byte.
/// </para>
/// </remarks>
internal static class JsonTableFunctions
{
    /// <summary>SQLite's name of the function that walks the top level of a document.</summary>
    internal const string EachFunction = "json_each";

    /// <summary>SQLite's name of the function that walks a whole document depth first.</summary>
    internal const string TreeFunction = "json_tree";

    /// <summary>The columns <c>json_each</c> and <c>json_tree</c> expose, in SQLite's order.</summary>
    internal static readonly string[] Columns = ["key", "value", "type", "atom", "id", "parent", "fullkey", "path"];

    /// <summary>Whether <paramref name="name"/> is one of the two table-valued JSON functions.</summary>
    /// <param name="name">The name a FROM source is called with.</param>
    /// <returns><see langword="true"/> for <c>json_each</c> and <c>json_tree</c>.</returns>
    internal static bool IsTableFunction(string? name) =>
        name is not null &&
        (name.Equals(EachFunction, StringComparison.OrdinalIgnoreCase) ||
         name.Equals(TreeFunction, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The rows of <c>json_each(document[, path])</c> or <c>json_tree(document[, path])</c> as SQLite answers them:
    /// none for a NULL document or a path that selects nothing, SQLite's <c>malformed JSON</c> for input that is not
    /// JSON and its <c>bad JSON path</c> for a path it refuses.
    /// </summary>
    /// <param name="function">The function name, <c>json_each</c> or <c>json_tree</c>.</param>
    /// <param name="document">The document argument: its text is the JSON.</param>
    /// <param name="path">The optional path argument (<c>$</c> when absent or NULL).</param>
    /// <returns>The rows, each with the eight columns of <see cref="Columns"/>.</returns>
    internal static List<Dictionary<string, object>> Rows(string function, object? document, object? path)
    {
        bool recursive = function.Equals(TreeFunction, StringComparison.OrdinalIgnoreCase);
        if (document is null or DBNull)
        {
            return [];
        }

        return new JsonEachCursor(Layout.Parse(JsonSqlFunctions.Text(document)), recursive).Run(path);
    }

    /// <summary>SQLite's error for a path the table functions refuse.</summary>
    /// <param name="path">The path as written.</param>
    /// <returns>The exception SQLite raises for it.</returns>
    private static InvalidOperationException BadPath(string path) => new($"bad JSON path: '{path}'");

    /// <summary>SQLite's error for input that is not well-formed JSON.</summary>
    /// <returns>The exception SQLite raises for it.</returns>
    private static InvalidOperationException Malformed() => new(JsonSqlFunctions.MalformedJson);

    /// <summary>JSONB's type code of an array (SQLite's <c>JSONB_ARRAY</c>).</summary>
    private const byte ArrayCode = 11;

    /// <summary>JSONB's type code of an object (SQLite's <c>JSONB_OBJECT</c>).</summary>
    private const byte ObjectCode = 12;

    /// <summary>The kinds of JSONB node this class lays out; the numbers are SQLite's type codes.</summary>
    private enum JsonbType
    {
        /// <summary><c>null</c>.</summary>
        Null = 0,

        /// <summary><c>true</c>.</summary>
        True = 1,

        /// <summary><c>false</c>.</summary>
        False = 2,

        /// <summary>An integer literal.</summary>
        Integer = 3,

        /// <summary>A floating point literal.</summary>
        Real = 5,

        /// <summary>A string, which is also the label of an object member.</summary>
        Text = 7,

        /// <summary>An array.</summary>
        Array = 11,

        /// <summary>An object.</summary>
        Object = 12,
    }

    /// <summary>One node of the laid-out document: its JSONB header, payload and byte offset.</summary>
    private sealed class BlobNode
    {
        /// <summary>Gets or sets the node's JSON kind.</summary>
        internal JsonbType Type { get; set; }

        /// <summary>Gets or sets the member name of an object member's label node.</summary>
        internal string Label { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets the string's bytes as written, between the quotes — SQLite's payload of a text node.
        /// </summary>
        internal string Raw { get; set; } = string.Empty;

        /// <summary>Gets or sets the string's decoded text.</summary>
        internal string Text { get; set; } = string.Empty;

        /// <summary>Gets or sets the number lexeme of an integer or real node.</summary>
        internal string Number { get; set; } = string.Empty;

        /// <summary>Gets the array's element nodes, or an object's label nodes.</summary>
        internal List<BlobNode> Children { get; } = [];

        /// <summary>Gets or sets the value node of an object member's label node.</summary>
        internal BlobNode? Value { get; set; }

        /// <summary>Gets or sets the payload's size in bytes.</summary>
        internal int Payload { get; set; }

        /// <summary>Gets or sets the header's size in bytes.</summary>
        internal int HeaderSize { get; set; }

        /// <summary>Gets or sets the node's byte offset in the JSONB blob.</summary>
        internal int Offset { get; set; }

        /// <summary>Gets the node's whole size: its header and its payload.</summary>
        internal int Size => this.HeaderSize + this.Payload;

        /// <summary>Gets the byte offset one past the node's last byte.</summary>
        internal int End => this.Offset + this.Size;

        /// <summary>Gets whether the node is an array or an object.</summary>
        internal bool IsContainer => this.Type is JsonbType.Array or JsonbType.Object;
    }

    /// <summary>The laid-out document: its node tree and its nodes by byte offset.</summary>
    private sealed class Layout
    {
        /// <summary>Gets the document's root node.</summary>
        internal required BlobNode Root { get; init; }

        /// <summary>Gets the nodes by byte offset.</summary>
        internal required Dictionary<int, BlobNode> Nodes { get; init; }

        /// <summary>Reads a JSON text into the layout SQLite's JSONB conversion would produce.</summary>
        /// <param name="text">The document text.</param>
        /// <returns>The layout.</returns>
        internal static Layout Parse(string text)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(text);
            try
            {
                var reader = new Utf8JsonReader(utf8);
                if (!reader.Read())
                {
                    throw Malformed();
                }

                var root = ReadNode(ref reader, utf8);
                if (reader.Read())
                {
                    throw Malformed();
                }

                var nodes = new Dictionary<int, BlobNode>();
                Place(root, 0, nodes);
                return new Layout { Root = root, Nodes = nodes };
            }
            catch (JsonException)
            {
                throw Malformed();
            }
        }

        /// <summary>Reads the value the reader is positioned on, and its children, into a node.</summary>
        /// <param name="reader">The reader.</param>
        /// <param name="utf8">The document's bytes.</param>
        /// <returns>The node, with its payload computed.</returns>
        private static BlobNode ReadNode(ref Utf8JsonReader reader, byte[] utf8)
        {
            var node = new BlobNode();
            switch (reader.TokenType)
            {
                case JsonTokenType.StartArray:
                    node.Type = JsonbType.Array;
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        node.Children.Add(ReadNode(ref reader, utf8));
                    }

                    node.Payload = ChildrenSize(node.Children);
                    return node;
                case JsonTokenType.StartObject:
                    node.Type = JsonbType.Object;
                    while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                    {
                        node.Children.Add(ReadMember(ref reader, utf8));
                    }

                    node.Payload = ChildrenSize(node.Children);
                    return node;
                case JsonTokenType.String:
                    node.Type = JsonbType.Text;
                    node.Raw = RawSpan(ref reader, utf8, quoted: true);
                    node.Text = reader.GetString() ?? string.Empty;
                    node.Payload = Encoding.UTF8.GetByteCount(node.Raw);
                    return node;
                case JsonTokenType.Number:
                    node.Number = RawSpan(ref reader, utf8, quoted: false);
                    node.Type = JsonSqlFunctions.IsIntegerLexeme(node.Number) ? JsonbType.Integer : JsonbType.Real;
                    node.Payload = Encoding.UTF8.GetByteCount(node.Number);
                    return node;
                case JsonTokenType.True:
                    node.Type = JsonbType.True;
                    return node;
                case JsonTokenType.False:
                    node.Type = JsonbType.False;
                    return node;
                default:
                    node.Type = JsonbType.Null;
                    return node;
            }
        }

        /// <summary>Reads one object member: its label node, and the value node under it.</summary>
        /// <param name="reader">The reader, positioned on the member's label.</param>
        /// <param name="utf8">The document's bytes.</param>
        /// <returns>The label node, carrying its value.</returns>
        private static BlobNode ReadMember(ref Utf8JsonReader reader, byte[] utf8)
        {
            var label = new BlobNode
            {
                Type = JsonbType.Text,
                Raw = RawSpan(ref reader, utf8, quoted: true),
                Label = reader.GetString() ?? string.Empty,
            };
            label.Payload = Encoding.UTF8.GetByteCount(label.Raw);
            reader.Read();
            label.Value = ReadNode(ref reader, utf8);
            return label;
        }

        /// <summary>The payload of a container: the size of every child, the labels included for an object.</summary>
        /// <param name="children">The container's children.</param>
        /// <returns>The payload's size in bytes.</returns>
        private static int ChildrenSize(List<BlobNode> children)
        {
            int total = 0;
            foreach (var child in children)
            {
                child.HeaderSize = HeaderSize(child.Payload);
                total += child.Size;
                if (child.Value is not null)
                {
                    child.Value.HeaderSize = HeaderSize(child.Value.Payload);
                    total += child.Value.Size;
                }
            }

            return total;
        }

        /// <summary>
        /// The source text of the token the reader is on, as SQLite's JSONB payload keeps it: the bytes of a string
        /// between its quotes (escapes as written), or the lexeme of a number.
        /// </summary>
        /// <param name="reader">The reader.</param>
        /// <param name="utf8">The document's bytes.</param>
        /// <param name="quoted">Whether the token is a string (a value or a member's label) and not a number.</param>
        /// <returns>The token's text.</returns>
        private static string RawSpan(ref Utf8JsonReader reader, byte[] utf8, bool quoted)
        {
            int start = (int)reader.TokenStartIndex;
            int end = quoted ? QuotedEnd(utf8, start) : NumberEnd(utf8, start);
            int contentStart = quoted ? start + 1 : start;
            return Encoding.UTF8.GetString(utf8, contentStart, end - contentStart);
        }

        /// <summary>The index of a string token's closing quote.</summary>
        /// <param name="utf8">The document's bytes.</param>
        /// <param name="start">The index of its opening quote.</param>
        /// <returns>The index of the closing quote.</returns>
        private static int QuotedEnd(byte[] utf8, int start)
        {
            int i = start + 1;
            while (i < utf8.Length)
            {
                if (utf8[i] == (byte)'\\')
                {
                    i += 2;
                    continue;
                }

                if (utf8[i] == (byte)'"')
                {
                    return i;
                }

                i++;
            }

            return utf8.Length;
        }

        /// <summary>The index one past a number token's lexeme.</summary>
        /// <param name="utf8">The document's bytes.</param>
        /// <param name="start">The index the lexeme starts at.</param>
        /// <returns>The index one past its last byte.</returns>
        private static int NumberEnd(byte[] utf8, int start)
        {
            int i = start;
            while (i < utf8.Length && IsNumberByte(utf8[i]))
            {
                i++;
            }

            return i;
        }

        /// <summary>Whether a byte can be part of a JSON number lexeme.</summary>
        /// <param name="value">The byte.</param>
        /// <returns><see langword="true"/> for a digit, sign, point or exponent letter.</returns>
        private static bool IsNumberByte(byte value) =>
            value is >= (byte)'0' and <= (byte)'9' or (byte)'-' or (byte)'+' or (byte)'.' or (byte)'e' or (byte)'E';

        /// <summary>Assigns a node and its children their byte offsets, in blob order.</summary>
        /// <param name="node">The node.</param>
        /// <param name="offset">Its byte offset.</param>
        /// <param name="nodes">The map the nodes are added to.</param>
        private static void Place(BlobNode node, int offset, Dictionary<int, BlobNode> nodes)
        {
            node.Offset = offset;
            node.HeaderSize = HeaderSize(node.Payload);
            nodes[offset] = node;
            int childOffset = offset + node.HeaderSize;
            foreach (var child in node.Children)
            {
                Place(child, childOffset, nodes);
                childOffset += child.Size;
                if (child.Value is not null)
                {
                    Place(child.Value, childOffset, nodes);
                    childOffset += child.Value.Size;
                }
            }
        }

        /// <summary>SQLite's JSONB header size for a payload of <paramref name="payload"/> bytes.</summary>
        /// <param name="payload">The payload's size.</param>
        /// <returns>One byte for up to eleven bytes of payload, then two, three or five.</returns>
        private static int HeaderSize(int payload) => payload switch
        {
            <= 11 => 1,
            <= byte.MaxValue => 2,
            <= ushort.MaxValue => 3,
            _ => 5,
        };
    }

    /// <summary>The SQL value of a node: the scalar's value, or the JSON text of an array or an object.</summary>
    /// <param name="node">The node.</param>
    /// <returns>The value, or <see cref="DBNull.Value"/> for a JSON null.</returns>
    private static object ValueOf(BlobNode node) => node.Type switch
    {
        JsonbType.Null => DBNull.Value,
        JsonbType.True => 1L,
        JsonbType.False => 0L,
        JsonbType.Integer => ParseInteger(node.Number),
        JsonbType.Real => ParseReal(node.Number),
        JsonbType.Text => node.Text,
        _ => Serialize(node),
    };

    /// <summary>A JSON integer as SQLite's <c>jsonReturnFromBlob</c> answers it: an integer, else a double.</summary>
    /// <param name="lexeme">The number as written.</param>
    /// <returns>The value.</returns>
    private static object ParseInteger(string lexeme) =>
        long.TryParse(lexeme, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long value)
            ? value
            : ParseReal(lexeme);

    /// <summary>A JSON real as SQLite answers it.</summary>
    /// <param name="lexeme">The number as written.</param>
    /// <returns>The double.</returns>
    private static object ParseReal(string lexeme) =>
        double.Parse(lexeme, NumberStyles.Float, CultureInfo.InvariantCulture);

    /// <summary>The compact JSON text of a node, as SQLite prints it: its own lexemes and its own escapes.</summary>
    /// <param name="node">The node.</param>
    /// <returns>The JSON text.</returns>
    private static string Serialize(BlobNode node)
    {
        var builder = new StringBuilder();
        WriteJson(builder, node);
        return builder.ToString();
    }

    /// <summary>Appends the compact JSON text of one node.</summary>
    /// <param name="builder">The builder to append to.</param>
    /// <param name="node">The node.</param>
    private static void WriteJson(StringBuilder builder, BlobNode node)
    {
        switch (node.Type)
        {
            case JsonbType.Object:
                builder.Append('{');
                for (int i = 0; i < node.Children.Count; i++)
                {
                    if (i > 0)
                    {
                        builder.Append(',');
                    }

                    builder.Append('"').Append(node.Children[i].Raw).Append("\":");
                    WriteJson(builder, node.Children[i].Value!);
                }

                builder.Append('}');
                break;
            case JsonbType.Array:
                builder.Append('[');
                for (int i = 0; i < node.Children.Count; i++)
                {
                    if (i > 0)
                    {
                        builder.Append(',');
                    }

                    WriteJson(builder, node.Children[i]);
                }

                builder.Append(']');
                break;
            case JsonbType.Text:
                builder.Append('"').Append(node.Raw).Append('"');
                break;
            case JsonbType.Integer:
            case JsonbType.Real:
                builder.Append(node.Number);
                break;
            case JsonbType.True:
                builder.Append("true");
                break;
            case JsonbType.False:
                builder.Append("false");
                break;
            default:
                builder.Append("null");
                break;
        }
    }

    /// <summary>SQLite's type name of a node, as the <c>type</c> column answers it.</summary>
    /// <param name="type">The node's type.</param>
    /// <returns>null/true/false/integer/real/text/array/object.</returns>
    private static string TypeName(JsonbType type) => type switch
    {
        JsonbType.Null => "null",
        JsonbType.True => "true",
        JsonbType.False => "false",
        JsonbType.Integer => "integer",
        JsonbType.Real => "real",
        JsonbType.Text => "text",
        JsonbType.Array => "array",
        _ => "object",
    };

    /// <summary>Whether a character is one of SQLite's ASCII letters (<c>sqlite3Isalpha</c>).</summary>
    /// <param name="c">The character.</param>
    /// <returns><see langword="true"/> for A-Z and a-z.</returns>
    private static bool IsAsciiLetter(char c) => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z';

    /// <summary>Whether a character is one of SQLite's ASCII letters or digits (<c>sqlite3Isalnum</c>).</summary>
    /// <param name="c">The character.</param>
    /// <returns><see langword="true"/> for A-Z, a-z and 0-9.</returns>
    private static bool IsAsciiAlphanumeric(char c) => IsAsciiLetter(c) || c is >= '0' and <= '9';

    /// <summary>One element of the cursor's container stack (SQLite's <c>JsonParent</c>).</summary>
    /// <param name="Head">The byte offset that is the <c>parent</c> of the container's rows.</param>
    /// <param name="End">The byte offset one past the container's last byte.</param>
    /// <param name="ContainerType">The JSONB type code of the container.</param>
    /// <param name="Key">The index of the element the cursor is on inside the container.</param>
    /// <param name="PathLength">The path buffer's length when the container was entered.</param>
    private sealed record ParentFrame(int Head, int End, byte ContainerType, long Key, int PathLength)
    {
        /// <summary>Gets or sets the index of the element the cursor is on inside the container.</summary>
        internal long Key { get; set; } = Key;
    }

    /// <summary>
    /// SQLite's <c>json_each</c>/<c>json_tree</c> cursor: the filter (the path lookup), the descent and the eight
    /// columns of a row.
    /// </summary>
    private sealed class JsonEachCursor
    {
        /// <summary>The laid-out document.</summary>
        private readonly Layout _layout;

        /// <summary>Whether the rows are a <c>json_tree</c> descent (<c>json_each</c> walks the top level).</summary>
        private readonly bool _recursive;

        /// <summary>The containers the cursor is inside.</summary>
        private readonly List<ParentFrame> _parents = [];

        /// <summary>The path buffer, SQLite's <c>p->path</c>.</summary>
        private readonly StringBuilder _path = new();

        /// <summary>The cursor's byte offset (SQLite's <c>p->i</c>).</summary>
        private int _current;

        /// <summary>The byte offset at which the cursor is past the last row (SQLite's <c>p->iEnd</c>).</summary>
        private int _end;

        /// <summary>The JSONB code of the container the cursor walks, or <c>0</c> (SQLite's <c>p->eType</c>).</summary>
        private byte _container;

        /// <summary>The length of the root path — <c>1</c> for <c>$</c> (SQLite's <c>p->nRoot</c>).</summary>
        private int _rootLength;

        /// <summary>The array index of the root, when the path selected an array element.</summary>
        private long _rootKey;

        /// <summary>The row's number in the traversal (SQLite's <c>p->iRowid</c>).</summary>
        private long _rowId;

        /// <summary>Creates a cursor over a laid-out document.</summary>
        /// <param name="layout">The document's layout.</param>
        /// <param name="recursive">Whether the rows are a <c>json_tree</c> descent.</param>
        internal JsonEachCursor(Layout layout, bool recursive)
        {
            _layout = layout;
            _recursive = recursive;
        }

        /// <summary>Runs the function: the path filter, then the rows (SQLite's <c>jsonEachFilter</c>).</summary>
        /// <param name="path">The path argument, or <see langword="null"/> when the call has one argument.</param>
        /// <returns>The rows.</returns>
        internal List<Dictionary<string, object>> Run(object? path)
        {
            BlobNode target;
            byte container = 0;
            if (path is not null and not DBNull)
            {
                string requested = JsonSqlFunctions.Text(path);
                if (requested.Length == 0 || requested[0] != '$')
                {
                    throw BadPath(requested);
                }

                _path.Append(requested);
                _rootLength = requested.Length;
                if (requested.Length == 1)
                {
                    target = _layout.Root;
                    _current = target.Offset;
                }
                else
                {
                    if (!TryLookup(requested, out target, out var label, out long index))
                    {
                        return [];
                    }

                    if (label is not null)
                    {
                        _current = label.Offset;
                        container = ObjectCode;
                    }
                    else
                    {
                        _current = target.Offset;
                        container = ArrayCode;
                        _rootKey = index;
                    }
                }
            }
            else
            {
                target = _layout.Root;
                _current = target.Offset;
                _rootLength = 1;
                _path.Append('$');
            }

            _end = target.End;
            _container = container;

            // json_each answers the top level: it starts at the container's first child, not at the container.
            if (target.IsContainer && !_recursive)
            {
                _current = target.Offset + target.HeaderSize;
                _container = target.Type == JsonbType.Array ? ArrayCode : ObjectCode;
                _parents.Add(new ParentFrame(_current, _end, _container, 0, _path.Length));
            }

            var rows = new List<Dictionary<string, object>>();
            while (_current < _end)
            {
                rows.Add(Row());
                Next();
                _rowId++;
            }

            return rows;
        }

        /// <summary>Advances the cursor to the next row (SQLite's <c>jsonEachNext</c>).</summary>
        private void Next()
        {
            if (_recursive)
            {
                bool levelChange = false;
                var node = NodeAt(SkipLabel());
                if (node.IsContainer)
                {
                    // The path of the container just entered: the buffer keeps the length it had before, and the step
                    // of the enclosing container is appended (SQLite records nPath first, then appends).
                    int pathLength = _path.Length;
                    if (_container != 0 && _parents.Count > 0)
                    {
                        AppendPathName(_path, _current, _container);
                    }

                    _parents.Add(new ParentFrame(
                        _current,
                        node.End,
                        node.Type == JsonbType.Array ? ArrayCode : ObjectCode,
                        -1,
                        pathLength));
                    levelChange = true;
                    _current = node.Offset + node.HeaderSize;
                }
                else
                {
                    _current = node.End;
                }

                while (_parents.Count > 0 && _current >= _parents[^1].End)
                {
                    _path.Length = _parents[^1].PathLength;
                    _parents.RemoveAt(_parents.Count - 1);
                    levelChange = true;
                }

                if (levelChange)
                {
                    _container = _parents.Count > 0 ? _parents[^1].ContainerType : (byte)0;
                }
            }
            else
            {
                _current = NodeAt(SkipLabel()).End;
            }

            if (_container == ArrayCode && _parents.Count > 0)
            {
                _parents[^1].Key++;
            }
        }

        /// <summary>Builds the row at the cursor's position, as SQLite's <c>jsonEachColumn</c> answers it.</summary>
        /// <returns>The row.</returns>
        private Dictionary<string, object> Row()
        {
            var valueNode = NodeAt(SkipLabel());
            object key = Key();
            object value = ValueOf(valueNode);
            var fullKey = new StringBuilder(_path.ToString());
            if (_parents.Count > 0)
            {
                AppendPathName(fullKey, _current, _container);
            }

            return new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                ["key"] = key,
                ["value"] = value,
                ["type"] = TypeName(valueNode.Type),
                ["atom"] = valueNode.IsContainer ? DBNull.Value : value,
                ["id"] = (long)_current,
                ["parent"] = _parents.Count > 0 && _recursive ? (long)_parents[^1].Head : (object)DBNull.Value,
                ["fullkey"] = fullKey.ToString(),
                ["path"] = _path.ToString(0, PathColumnLength()),
            };
        }

        /// <summary>The <c>key</c> column: the array index or object label of the row, NULL for the root row.</summary>
        /// <returns>The key, or <see cref="DBNull.Value"/>.</returns>
        private object Key()
        {
            if (_parents.Count == 0)
            {
                // The document's own row: NULL for json_each and for a whole-document json_tree, and the key the path
                // selected otherwise.
                if (_rootLength == 1 || !_recursive)
                {
                    return DBNull.Value;
                }

                return _container == ObjectCode ? NodeAt(_current).Label : (object)_rootKey;
            }

            if (_container == ObjectCode)
            {
                return NodeAt(_current).Label;
            }

            return _container == ArrayCode ? _parents[^1].Key : (object)DBNull.Value;
        }

        /// <summary>The byte offset of the value the row stands for (SQLite's <c>jsonSkipLabel</c>).</summary>
        /// <returns>The value node's byte offset.</returns>
        private int SkipLabel() =>
            _container == ObjectCode && NodeAt(_current).Value is { } value ? value.Offset : _current;

        /// <summary>The node at a byte offset.</summary>
        /// <param name="offset">The byte offset.</param>
        /// <returns>The node.</returns>
        private BlobNode NodeAt(int offset) => _layout.Nodes[offset];

        /// <summary>
        /// The <c>path</c> column's length: the whole path buffer, cut back to the enclosing container for the root row
        /// of a <c>json_tree</c> descent (SQLite's <c>jsonEachPathLength</c>).
        /// </summary>
        /// <returns>The length of the <c>path</c> column's text.</returns>
        private int PathColumnLength()
        {
            int length = _path.Length;
            if (_rowId != 0 || !_recursive || length < 2)
            {
                return length;
            }

            while (length > 1)
            {
                length--;
                char c = _path[length];
                if (c is '[' or '.' && IsReadablePath(_path.ToString(0, length)))
                {
                    break;
                }
            }

            return length;
        }

        /// <summary>Whether SQLite's lookup reads a path prefix (one it cannot parse is cut back further).</summary>
        /// <param name="prefix">The path prefix, starting with <c>$</c>.</param>
        /// <returns><see langword="true"/> when the prefix is syntactically a path.</returns>
        private bool IsReadablePath(string prefix)
        {
            try
            {
                TryLookup(prefix, out _, out _, out _);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        /// <summary>
        /// Appends the path step of the current row: <c>[n]</c> for an array element, and <c>.label</c> (quoted, with
        /// SQLite's escapes, when the label is not a plain ASCII name) for an object member.
        /// </summary>
        /// <param name="builder">The builder to append the step to.</param>
        /// <param name="current">The cursor's byte offset.</param>
        /// <param name="container">The JSONB type code of the container the cursor walks, or <c>0</c>.</param>
        private void AppendPathName(StringBuilder builder, int current, byte container)
        {
            if (container == ArrayCode)
            {
                builder.Append('[').Append(_parents[^1].Key.ToString(CultureInfo.InvariantCulture)).Append(']');
                return;
            }

            string raw = NodeAt(current).Raw;
            bool needQuote = raw.Length == 0 || !IsAsciiLetter(raw[0]);
            if (!needQuote)
            {
                foreach (char c in raw)
                {
                    if (!IsAsciiAlphanumeric(c))
                    {
                        needQuote = true;
                        break;
                    }
                }
            }

            if (!needQuote)
            {
                builder.Append('.').Append(raw);
                return;
            }

            builder.Append(".\"");
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if (c == '\\' && i + 1 < raw.Length)
                {
                    // The escapes of a label stay as SQLite wrote them.
                    builder.Append(c);
                    c = raw[++i];
                }
                else if (c is '"' or '\\')
                {
                    builder.Append('\\');
                }

                builder.Append(c);
            }

            builder.Append('"');
        }

        /// <summary>Follows one JSON path from the document's root (SQLite's <c>jsonLookupStep</c>).</summary>
        /// <param name="path">The path, starting with <c>$</c>.</param>
        /// <param name="target">The value node the path selects.</param>
        /// <param name="label">The label node for an object member's value, otherwise <see langword="null"/>.</param>
        /// <param name="index">The array index when the value is an array element, otherwise <c>0</c>.</param>
        /// <returns><see langword="false"/> when the path selects nothing.</returns>
        /// <exception cref="InvalidOperationException">The path is one SQLite refuses.</exception>
        private bool TryLookup(string path, out BlobNode target, out BlobNode? label, out long index)
        {
            List<JsonSqlFunctions.PathStep> steps;
            try
            {
                steps = JsonSqlFunctions.ParsePath(path);
            }
            catch (InvalidOperationException)
            {
                throw BadPath(path);
            }

            target = _layout.Root;
            label = null;
            index = 0;
            foreach (var step in steps)
            {
                switch (step.Kind)
                {
                    case JsonSqlFunctions.PathStepKind.Member:
                        if (target.Type != JsonbType.Object)
                        {
                            return false;
                        }

                        BlobNode? member = null;
                        foreach (var candidate in target.Children)
                        {
                            if (candidate.Label.Equals(step.Name, StringComparison.Ordinal))
                            {
                                member = candidate;
                                break;
                            }
                        }

                        if (member?.Value is null)
                        {
                            return false;
                        }

                        label = member;
                        target = member.Value;
                        index = 0;
                        break;
                    case JsonSqlFunctions.PathStepKind.Index:
                        if (target.Type != JsonbType.Array || step.Index < 0 || step.Index >= target.Children.Count)
                        {
                            return false;
                        }

                        label = null;
                        target = target.Children[(int)step.Index];
                        index = step.Index;
                        break;
                    case JsonSqlFunctions.PathStepKind.FromEnd:
                        if (target.Type != JsonbType.Array)
                        {
                            return false;
                        }

                        long fromEnd = target.Children.Count - step.Index;
                        if (fromEnd < 0 || fromEnd >= target.Children.Count)
                        {
                            return false;
                        }

                        label = null;
                        target = target.Children[(int)fromEnd];
                        index = fromEnd;
                        break;
                    case JsonSqlFunctions.PathStepKind.Count:
                        // `[#]` is the element count and selects no node: json_each answers no row for it.
                        return false;
                    default:
                        throw BadPath(path);
                }
            }

            return true;
        }
    }
}
