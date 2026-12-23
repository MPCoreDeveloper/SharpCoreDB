// <copyright file="TableDdlGenerator.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.DataStructures;

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

/// <summary>
/// Emits a <c>CREATE TABLE</c> statement from the metadata contract, so a client can script a table without
/// silently dropping a constraint (issue #574: SCDMS had to mark every generated DDL "approximate" because the
/// metadata route reported no foreign key or CHECK constraint and no round-trip existed).
/// <para>
/// The three inputs are the client-facing records the engine already publishes — <see cref="TableInfo"/>,
/// <see cref="ColumnInfo"/> and <see cref="ConstraintDescriptor"/> (as read by <see cref="TableConstraints"/>) —
/// so this generator cannot describe a table differently from <c>information_schema</c>, the gRPC
/// <c>GetSchema</c> RPC or REST <c>/schema</c>. It emits only what the metadata says: a constraint that was not
/// declared is not invented, and a nullable column stays nullable.
/// </para>
/// <para>
/// The output is meant to be executed again: a single-column primary key is written inline
/// (<c>AUTOINCREMENT</c> included) and a composite key as a table constraint, a single-column CHECK inline and a
/// table CHECK as a table constraint, uniques as table constraints, and a foreign key with its referenced
/// table/column and its <c>ON DELETE</c>/<c>ON UPDATE</c> rule. A declared constraint name is written back as
/// <c>CONSTRAINT name …</c> (a named single-column key as a table constraint), and the table constraints are
/// comma-separated with none after the last (issue #874). Identifiers are quoted only when they are not a
/// simple word or when they are a keyword this parser reads as syntax, so the common case stays readable.
/// </para>
/// <para>
/// Pinned by <c>TableDdlGeneratorTests</c>: every script is executed against a fresh database and the round-trip
/// is asserted against the metadata contract, on both storage layouts.
/// </para>
/// </summary>
public static class TableDdlGenerator
{
    /// <summary>
    /// Words this engine's <c>CREATE TABLE</c> reader treats as syntax when they start a definition, so a column
    /// literally named after one of them must be quoted (issue #497/#546: a definition starting with
    /// <c>CONSTRAINT</c>, <c>PRIMARY</c>, <c>UNIQUE</c>, <c>CHECK</c> or <c>FOREIGN</c> is read as a table
    /// constraint, not as a column).
    /// </summary>
    private static readonly FrozenSet<string> LeadingKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "CONSTRAINT", "PRIMARY", "UNIQUE", "CHECK", "FOREIGN", "KEY", "TABLE", "STORAGE",
        "SELECT", "FROM", "WHERE", "GROUP", "ORDER", "BY", "AS",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Emits the <c>CREATE TABLE</c> statement for one table.
    /// </summary>
    /// <param name="table">The table metadata (its name and its stable row locator).</param>
    /// <param name="columns">The table's client-facing columns, in storage order (hidden columns may be present; they are skipped).</param>
    /// <param name="constraints">The table's constraints, as read by <see cref="TableConstraints.Read"/>.</param>
    /// <returns>A statement terminated by <c>;</c> that recreates the table's shape and constraints.</returns>
    /// <exception cref="ArgumentNullException">An argument is <c>null</c>.</exception>
    /// <exception cref="InvalidOperationException">The table has no column that a client could declare.</exception>
    public static string CreateTable(
        TableInfo table,
        IReadOnlyList<ColumnInfo> columns,
        IReadOnlyList<ConstraintDescriptor> constraints)
    {
        ArgumentNullException.ThrowIfNull(table);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(constraints);

        var declared = CollectColumns(table, columns);
        if (declared.Count == 0)
        {
            throw new InvalidOperationException($"Table '{table.Name}' has no declarable column to script.");
        }

        var shape = ConstraintShape.Read(table, declared, constraints);

        var builder = new StringBuilder();
        builder.Append("CREATE TABLE ").Append(QuoteTableName(table.Name)).AppendLine(" (");

        for (int i = 0; i < declared.Count; i++)
        {
            AppendColumn(builder, declared[i], shape, isLast: i == declared.Count - 1);
        }

        AppendTableConstraints(builder, shape);
        builder.Append(");");
        return builder.ToString();
    }

    /// <summary>
    /// Quotes an identifier only when the <c>CREATE TABLE</c> reader would otherwise misread it.
    /// </summary>
    /// <param name="identifier">The identifier as the engine stores it.</param>
    /// <returns>The identifier, optionally quoted.</returns>
    public static string QuoteIdentifier(string identifier)
    {
        ArgumentNullException.ThrowIfNull(identifier);

        if (IsSimpleIdentifier(identifier))
        {
            return identifier;
        }

        // A double quote inside the name is escaped by doubling it (the SQL standard). This parser strips the
        // bracket form as well, so it is preferred for a name that carries a quote; the doubled form is the
        // fallback for a name a bracket cannot hold.
        return identifier.Contains('"') && !identifier.Contains(']')
            ? $"[{identifier}]"
            : $"\"{identifier.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    /// <summary>
    /// Writes a table's registered name as SQL: a schema-qualified name has its schema and its table quoted apart, each
    /// only when it needs it (<c>sales.orders</c>, <c>"my schema".t</c>), so the script runs again here and on
    /// PostgreSQL; quoting the whole name (<c>"sales.orders"</c>) would name one table with a dot in it there.
    /// </summary>
    /// <param name="tableName">The name the table is registered under.</param>
    /// <returns>The name as SQL.</returns>
    public static string QuoteTableName(string tableName)
    {
        ArgumentNullException.ThrowIfNull(tableName);
        return QualifiedName.Format(tableName, QuoteIdentifier);
    }

    /// <summary>
    /// Maps a column's reported type name (<see cref="ColumnInfo.DataType"/>) to the SQL type name this parser
    /// resolves back to it. An unrecognised name is written as it is, which is what a SQLite-affinity reader expects.
    /// </summary>
    /// <param name="typeName">The type name the metadata contract reports.</param>
    /// <returns>The SQL type name.</returns>
    public static string ToSqlTypeName(string? typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return "TEXT";
        }

        return Enum.TryParse<DataType>(typeName, ignoreCase: true, out var type)
            ? ToSqlTypeName(type)
            : typeName.ToUpperInvariant();
    }

    /// <summary>
    /// Maps an engine <see cref="DataType"/> to the SQL type name this parser resolves back to it.
    /// </summary>
    /// <param name="type">The engine type.</param>
    /// <returns>The canonical SQL type name.</returns>
    public static string ToSqlTypeName(DataType type) => type switch
    {
        DataType.Integer => "INTEGER",
        DataType.Long => "BIGINT",
        DataType.Real => "REAL",
        DataType.Blob => "BLOB",
        DataType.Boolean => "BOOLEAN",
        DataType.DateTime => "DATETIME",
        DataType.Decimal => "DECIMAL",
        DataType.Guid => "GUID",
        DataType.Ulid => "ULID",
        DataType.RowRef => "ROWREF",
        DataType.Vector => "VECTOR",
        _ => "TEXT",
    };

    /// <summary>
    /// Maps a foreign-key action (<see cref="FkAction"/> name or its SQL spelling) to the SQL clause text.
    /// </summary>
    /// <param name="action">The action as reported by the metadata contract, e.g. <c>SETNULL</c> or <c>SET NULL</c>.</param>
    /// <returns>The SQL spelling, or <c>null</c> when the action is <c>NO ACTION</c> or empty.</returns>
    public static string? ToSqlAction(string? action)
    {
        if (string.IsNullOrWhiteSpace(action))
        {
            return null;
        }

        var normalized = action.Replace("_", " ", StringComparison.Ordinal).Trim().ToUpperInvariant();
        return normalized switch
        {
            "SETNULL" or "SET NULL" => "SET NULL",
            "CASCADE" => "CASCADE",
            "RESTRICT" => "RESTRICT",
            "NOACTION" or "NO ACTION" => null,
            _ => normalized,
        };
    }

    private static void AppendColumn(StringBuilder builder, ColumnInfo column, ConstraintShape shape, bool isLast)
    {
        builder.Append("    ").Append(QuoteIdentifier(column.Name)).Append(' ').Append(ToSqlTypeName(column.DataType));

        if (!column.IsNullable)
        {
            builder.Append(" NOT NULL");
        }

        if (shape.InlinePrimaryKey is not null &&
            column.Name.Equals(shape.InlinePrimaryKey, StringComparison.OrdinalIgnoreCase))
        {
            builder.Append(" PRIMARY KEY");
        }

        AppendGeneration(builder, column);

        if (FormatDefault(column) is { } defaultLiteral)
        {
            builder.Append(" DEFAULT ").Append(defaultLiteral);
        }

        if (shape.FindColumnCheck(column.Name) is { } columnCheck)
        {
            builder.Append(" CHECK (").Append(columnCheck).Append(')');
        }

        builder.AppendLine(isLast && !shape.HasTableConstraints ? string.Empty : ",");
    }

    /// <summary>
    /// Writes how a column generates its value, exactly as declared (issue #874): an identity column's
    /// <c>GENERATED {ALWAYS|BY DEFAULT} AS IDENTITY (START WITH n INCREMENT BY m)</c>, a plain key's
    /// <c>AUTOINCREMENT</c>, and a computed column's <c>GENERATED ALWAYS AS (expr) [STORED|VIRTUAL]</c>.
    /// </summary>
    private static void AppendGeneration(StringBuilder builder, ColumnInfo column)
    {
        if (column.IsIdentity)
        {
            builder.Append(" GENERATED ").Append(column.IdentityGeneration ?? "BY DEFAULT").Append(" AS IDENTITY (START WITH ")
                .Append((column.IdentityStart ?? 1).ToString(CultureInfo.InvariantCulture))
                .Append(" INCREMENT BY ")
                .Append((column.IdentityIncrement ?? 1).ToString(CultureInfo.InvariantCulture))
                .Append(')');
        }
        else if (column.IsAutoIncrement)
        {
            // The reader treats AUTO and AUTOINCREMENT as the same flag (SqlTypeAffinity.ColumnConstraintKeywords).
            builder.Append(" AUTOINCREMENT");
        }

        if (column.IsGenerated && !string.IsNullOrWhiteSpace(column.GenerationExpression))
        {
            builder.Append(" GENERATED ALWAYS AS (").Append(column.GenerationExpression).Append(')');
            if (!string.IsNullOrEmpty(column.GeneratedStorage))
            {
                builder.Append(' ').Append(column.GeneratedStorage);
            }
        }
    }

    private static List<ColumnInfo> CollectColumns(TableInfo table, IReadOnlyList<ColumnInfo> columns)
    {
        List<ColumnInfo> declared = new(columns.Count);
        foreach (var column in columns)
        {
            // The injected ULID `_rowid` is storage, not schema: it cannot appear in DDL, and TableInfo reports it
            // through RowIdColumn instead.
            if (column.IsHidden)
            {
                continue;
            }

            if (table.RowIdColumn is not null && column.Name.Equals(table.RowIdColumn, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            declared.Add(column);
        }

        return declared;
    }

    private static void AppendTableConstraints(StringBuilder builder, ConstraintShape shape)
    {
        // The table constraints are collected first and joined afterwards, so the separator rule lives in one place:
        // a comma between two definitions and none after the last (issue #874: a trailing table CHECK was written as
        // `CHECK (…),` right before the closing parenthesis, which is not valid SQL).
        List<string> clauses = [];
        if (shape.TablePrimaryKey is { Count: > 0 } tablePrimaryKey)
        {
            clauses.Add($"{NamePrefix(shape.PrimaryKeyName)}PRIMARY KEY ({JoinIdentifiers(tablePrimaryKey)})");
        }

        foreach (var (name, columns) in shape.UniqueConstraints)
        {
            clauses.Add($"{NamePrefix(name)}UNIQUE ({JoinIdentifiers(columns)})");
        }

        foreach (var (name, expression) in shape.TableChecks)
        {
            clauses.Add($"{NamePrefix(name)}CHECK ({expression})");
        }

        foreach (var foreignKey in shape.ForeignKeys)
        {
            clauses.Add(NamePrefix(foreignKey.IsDeclaredName ? foreignKey.Name : null) + FormatForeignKey(foreignKey));
        }

        for (int i = 0; i < clauses.Count; i++)
        {
            builder.Append("    ").Append(clauses[i]).AppendLine(i == clauses.Count - 1 ? string.Empty : ",");
        }
    }

    /// <summary>The <c>CONSTRAINT name </c> prefix of a constraint whose name was declared, else nothing.</summary>
    private static string NamePrefix(string? declaredName) =>
        string.IsNullOrWhiteSpace(declaredName) ? string.Empty : $"CONSTRAINT {QuoteIdentifier(declaredName)} ";

    private static string FormatForeignKey(ConstraintDescriptor foreignKey)
    {
        var builder = new StringBuilder();
        builder.Append("FOREIGN KEY (").Append(JoinIdentifiers(foreignKey.Columns)).Append(") REFERENCES ")
            .Append(QuoteTableName(foreignKey.ReferencedTable!));

        if (foreignKey.ReferencedColumns.Count > 0 && !string.IsNullOrWhiteSpace(foreignKey.ReferencedColumns[0]))
        {
            builder.Append('(').Append(JoinIdentifiers(foreignKey.ReferencedColumns)).Append(')');
        }

        if (ToSqlAction(foreignKey.OnDelete) is { } onDelete)
        {
            builder.Append(" ON DELETE ").Append(onDelete);
        }

        if (ToSqlAction(foreignKey.OnUpdate) is { } onUpdate)
        {
            builder.Append(" ON UPDATE ").Append(onUpdate);
        }

        return builder.ToString();
    }

    private static string JoinIdentifiers(IReadOnlyList<string> identifiers)
    {
        var builder = new StringBuilder();
        for (int i = 0; i < identifiers.Count; i++)
        {
            if (i > 0)
            {
                builder.Append(", ");
            }

            builder.Append(QuoteIdentifier(identifiers[i]));
        }

        return builder.ToString();
    }

    private static string? FormatDefault(ColumnInfo column)
    {
        if (!string.IsNullOrWhiteSpace(column.DefaultExpression))
        {
            // An expression the engine evaluates per row (CURRENT_TIMESTAMP, NEWID, …) is written verbatim.
            return column.DefaultExpression;
        }

        return column.DefaultValue switch
        {
            null => null,
            string text => QuoteLiteral(text),
            bool boolean => boolean ? "TRUE" : "FALSE",
            int or long or short or byte or double or float or decimal => Convert.ToString(column.DefaultValue, CultureInfo.InvariantCulture),
            DateTime timestamp => QuoteLiteral(timestamp.ToString("o", CultureInfo.InvariantCulture)),
            Guid guid => QuoteLiteral(guid.ToString()),
            Ulid ulid => QuoteLiteral(ulid.ToString()),
            _ => QuoteLiteral(Convert.ToString(column.DefaultValue, CultureInfo.InvariantCulture) ?? string.Empty),
        };
    }

    private static string QuoteLiteral(string text) => $"'{text.Replace("'", "''", StringComparison.Ordinal)}'";

    private static bool IsSimpleIdentifier(string identifier)
    {
        if (identifier.Length == 0 || LeadingKeywords.Contains(identifier))
        {
            return false;
        }

        char first = identifier[0];
        if (!char.IsLetter(first) && first != '_')
        {
            return false;
        }

        foreach (char c in identifier)
        {
            if (!char.IsLetterOrDigit(c) && c != '_')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// The parsed constraints of one table, split by where the <c>CREATE TABLE</c> syntax has to put them.
    /// </summary>
    private sealed class ConstraintShape
    {
        private readonly Dictionary<string, string> _columnChecks = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Gets the single visible column whose PRIMARY KEY is written inline, when the key is one column and carries no
        /// declared name.
        /// </summary>
        public string? InlinePrimaryKey { get; private set; }

        /// <summary>
        /// Gets the columns of a PRIMARY KEY written as a table constraint: a composite key, or a key with a declared
        /// name (<c>CONSTRAINT pk_t PRIMARY KEY (id)</c>), which the inline form has no place for.
        /// </summary>
        public List<string>? TablePrimaryKey { get; private set; }

        /// <summary>Gets the declared name of the PRIMARY KEY, or <c>null</c> when it has none.</summary>
        public string? PrimaryKeyName { get; private set; }

        /// <summary>Gets the UNIQUE constraints, each as its declared name (or <c>null</c>) and column list.</summary>
        public List<(string? Name, IReadOnlyList<string> Columns)> UniqueConstraints { get; } = [];

        /// <summary>
        /// Gets the CHECK constraints that belong to the table rather than to one column, each as its declared name (or
        /// <c>null</c>) and the expression between the parentheses.
        /// </summary>
        public List<(string? Name, string Expression)> TableChecks { get; } = [];

        /// <summary>Gets the foreign keys, with their target and referential actions.</summary>
        public List<ConstraintDescriptor> ForeignKeys { get; } = [];

        /// <summary>Gets a value indicating whether any table-level constraint follows the column list.</summary>
        public bool HasTableConstraints =>
            this.TablePrimaryKey is { Count: > 0 } || this.UniqueConstraints.Count > 0 || this.TableChecks.Count > 0 || this.ForeignKeys.Count > 0;

        /// <summary>Returns the inline CHECK of a column, when the table declares one.</summary>
        /// <param name="columnName">The column name.</param>
        /// <returns>The expression between the parentheses, or <c>null</c>.</returns>
        public string? FindColumnCheck(string columnName) =>
            this._columnChecks.TryGetValue(columnName, out var expression) ? expression : null;

        /// <summary>Splits a table's constraints into inline column syntax and table constraints.</summary>
        /// <param name="table">The table metadata.</param>
        /// <param name="columns">The declarable columns.</param>
        /// <param name="constraints">The constraints as read by <see cref="TableConstraints.Read"/>.</param>
        /// <returns>The parsed shape.</returns>
        public static ConstraintShape Read(
            TableInfo table,
            IReadOnlyList<ColumnInfo> columns,
            IReadOnlyList<ConstraintDescriptor> constraints)
        {
            var shape = new ConstraintShape();
            var columnNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var column in columns)
            {
                columnNames.Add(column.Name);
            }

            foreach (var constraint in constraints)
            {
                switch (constraint.Kind)
                {
                    case ConstraintKind.PrimaryKey:
                        shape.AddPrimaryKey(constraint, VisibleKeyColumns(constraint.Columns, table, columnNames));
                        break;

                    case ConstraintKind.Unique:
                        var unique = VisibleKeyColumns(constraint.Columns, table, columnNames);
                        if (unique.Count > 0)
                        {
                            shape.UniqueConstraints.Add((DeclaredName(constraint), unique));
                        }

                        break;

                    case ConstraintKind.Check:
                        shape.AddCheck(constraint, columnNames);
                        break;

                    case ConstraintKind.ForeignKey:
                        if (VisibleKeyColumns(constraint.Columns, table, columnNames).Count > 0 &&
                            !string.IsNullOrWhiteSpace(constraint.ReferencedTable))
                        {
                            shape.ForeignKeys.Add(constraint);
                        }

                        break;

                    default:
                        // NOT NULL is emitted on the column itself from ColumnInfo.IsNullable.
                        break;
                }
            }

            return shape;
        }

        private static string? DeclaredName(ConstraintDescriptor constraint) =>
            constraint.IsDeclaredName ? constraint.Name : null;

        private void AddPrimaryKey(ConstraintDescriptor constraint, List<string> primaryKey)
        {
            // A single-column key is written inline unless it carries a declared name, which only the table-constraint
            // form can hold; the two forms describe the same key.
            var name = DeclaredName(constraint);
            if (primaryKey.Count == 1 && name is null)
            {
                this.InlinePrimaryKey = primaryKey[0];
            }
            else if (primaryKey.Count > 0)
            {
                this.TablePrimaryKey = primaryKey;
                this.PrimaryKeyName = name;
            }
        }

        private void AddCheck(ConstraintDescriptor constraint, HashSet<string> columnNames)
        {
            var expression = NormalizeCheckExpression(constraint.Expression);
            if (expression.Length == 0)
            {
                return;
            }

            // A CHECK that belongs to exactly one column is emitted inline, which is the form the reader records as a
            // column-level check; everything else is a table constraint.
            if (constraint.Columns.Count == 1 && columnNames.Contains(constraint.Columns[0]))
            {
                this._columnChecks[constraint.Columns[0]] = expression;
            }
            else
            {
                this.TableChecks.Add((DeclaredName(constraint), expression));
            }
        }

        private static List<string> VisibleKeyColumns(
            IReadOnlyList<string> candidates,
            TableInfo table,
            HashSet<string> columnNames)
        {
            List<string> key = new(candidates.Count);
            foreach (var candidate in candidates)
            {
                if (table.RowIdColumn is not null && candidate.Equals(table.RowIdColumn, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (columnNames.Contains(candidate))
                {
                    key.Add(candidate);
                }
            }

            return key;
        }

        /// <summary>
        /// Reduces a CHECK expression to the text between its parentheses. A table-level check is stored with its
        /// <c>CHECK (…)</c> keyword, a column-level one without it, and the generated DDL adds the parentheses back —
        /// so both forms round-trip to the same stored shape.
        /// </summary>
        /// <param name="expression">The expression as reported.</param>
        /// <returns>The expression between the parentheses.</returns>
        private static string NormalizeCheckExpression(string? expression)
        {
            var text = expression?.Trim() ?? string.Empty;
            if (text.Length == 0)
            {
                return text;
            }

            if (text.StartsWith("CHECK", StringComparison.OrdinalIgnoreCase))
            {
                text = text["CHECK".Length..].Trim();
            }

            if (text.Length >= 2 && text[0] == '(' && text[^1] == ')' && WrapsWholeExpression(text))
            {
                text = text[1..^1].Trim();
            }

            return text;
        }

        private static bool WrapsWholeExpression(string text)
        {
            int depth = 0;
            for (int i = 0; i < text.Length; i++)
            {
                switch (text[i])
                {
                    case '(':
                        depth++;
                        break;
                    case ')':
                        depth--;
                        if (depth == 0 && i != text.Length - 1)
                        {
                            return false; // the first parenthesis closes before the end: not a single wrapper
                        }

                        break;
                    default:
                        break;
                }
            }

            return depth == 0;
        }
    }
}
