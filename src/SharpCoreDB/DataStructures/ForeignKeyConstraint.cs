// <copyright file="ForeignKeyConstraint.cs" company="MPCoreDeveloper">
// Copyright (c) 2025-2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.DataStructures;

using System.Text.Json.Serialization;

/// <summary>
/// Represents a foreign key constraint.
/// </summary>
public class ForeignKeyConstraint
{
    /// <summary>
    /// Gets or sets the column name in this table.
    /// </summary>
    public string ColumnName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the referenced table name.
    /// </summary>
    public string ReferencedTable { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the referenced column name.
    /// </summary>
    public string ReferencedColumn { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets every column of a composite key in this table, in declared order (<c>FOREIGN KEY (x, y)</c>), or
    /// <c>null</c> for a key of one column, which <see cref="ColumnName"/> holds alone. Left out of the stored metadata
    /// when null, so a single-column key is written as it was before composite keys were read.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ColumnNames { get; set; }

    /// <summary>
    /// Gets or sets every referenced column of a composite key, in declared order (<c>REFERENCES p (a, b)</c>), or
    /// <c>null</c> for a key of one column, which <see cref="ReferencedColumn"/> holds alone.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ReferencedColumnNames { get; set; }

    /// <summary>Gets the key's columns in this table: one for a single-column key, all of them for a composite one.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> KeyColumns => this.ColumnNames is { Count: > 0 } ? this.ColumnNames : [this.ColumnName];

    /// <summary>Gets the referenced columns, paired by position with <see cref="KeyColumns"/>.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> ReferencedKeyColumns =>
        this.ReferencedColumnNames is { Count: > 0 } ? this.ReferencedColumnNames : [this.ReferencedColumn];

    /// <summary>
    /// Sets the key's columns and the columns they reference. The first of each is also kept in
    /// <see cref="ColumnName"/> and <see cref="ReferencedColumn"/>, which code written for single-column keys reads.
    /// </summary>
    /// <param name="columns">The key's columns in this table.</param>
    /// <param name="referencedColumns">The referenced columns, as many as <paramref name="columns"/>.</param>
    public void SetColumns(IReadOnlyList<string> columns, IReadOnlyList<string> referencedColumns)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(referencedColumns);
        if (columns.Count == 0 || columns.Count != referencedColumns.Count)
        {
            throw new ArgumentException("A foreign key needs as many referenced columns as key columns.", nameof(referencedColumns));
        }

        this.ColumnName = columns[0];
        this.ReferencedColumn = referencedColumns[0];
        this.ColumnNames = columns.Count > 1 ? [.. columns] : null;
        this.ReferencedColumnNames = columns.Count > 1 ? [.. referencedColumns] : null;
    }

    /// <summary>
    /// Gets whether the key names no referenced column (<c>REFERENCES p</c>), so it references the parent's primary
    /// key, resolved when the key is checked.
    /// </summary>
    [JsonIgnore]
    public bool ReferencesPrimaryKey => string.IsNullOrEmpty(this.ReferencedColumn) && this.ReferencedColumnNames is null;

    /// <summary>Sets the key's columns for a clause that names no referenced column: it references the parent's primary key.</summary>
    /// <param name="columns">The key's columns in this table.</param>
    public void SetColumnsReferencingPrimaryKey(IReadOnlyList<string> columns)
    {
        ArgumentNullException.ThrowIfNull(columns);
        if (columns.Count == 0)
        {
            throw new ArgumentException("A foreign key needs at least one column.", nameof(columns));
        }

        this.ColumnName = columns[0];
        this.ReferencedColumn = string.Empty;
        this.ColumnNames = columns.Count > 1 ? [.. columns] : null;
        this.ReferencedColumnNames = null;
    }

    /// <summary>Renames a referenced column, in every place the key holds it (the parent's column was renamed).</summary>
    /// <param name="oldName">The current column name.</param>
    /// <param name="newName">The new column name.</param>
    public void RenameReferencedColumn(string oldName, string newName)
    {
        if (this.ReferencedColumn.Equals(oldName, StringComparison.OrdinalIgnoreCase))
        {
            this.ReferencedColumn = newName;
        }

        if (this.ReferencedColumnNames is null)
        {
            return;
        }

        for (int i = 0; i < this.ReferencedColumnNames.Count; i++)
        {
            if (this.ReferencedColumnNames[i].Equals(oldName, StringComparison.OrdinalIgnoreCase))
            {
                this.ReferencedColumnNames[i] = newName;
            }
        }
    }

    /// <summary>Renames a key column, in every place the key holds it.</summary>
    /// <param name="oldName">The current column name.</param>
    /// <param name="newName">The new column name.</param>
    public void RenameKeyColumn(string oldName, string newName)
    {
        if (this.ColumnName.Equals(oldName, StringComparison.OrdinalIgnoreCase))
        {
            this.ColumnName = newName;
        }

        if (this.ColumnNames is null)
        {
            return;
        }

        for (int i = 0; i < this.ColumnNames.Count; i++)
        {
            if (this.ColumnNames[i].Equals(oldName, StringComparison.OrdinalIgnoreCase))
            {
                this.ColumnNames[i] = newName;
            }
        }
    }

    /// <summary>Whether <paramref name="column"/> is one of the key's columns in this table.</summary>
    /// <param name="column">The column name.</param>
    /// <returns><c>true</c> when the key includes the column.</returns>
    public bool HasKeyColumn(string column)
    {
        foreach (var keyColumn in this.KeyColumns)
        {
            if (keyColumn.Equals(column, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Gets or sets the ON DELETE action.
    /// </summary>
    public FkAction OnDelete { get; set; }

    /// <summary>
    /// Gets or sets the ON UPDATE action.
    /// </summary>
    public FkAction OnUpdate { get; set; }
}

/// <summary>
/// Foreign key actions.
/// </summary>
public enum FkAction
{
    /// <summary>No action.</summary>
    NoAction,

    /// <summary>Restrict action.</summary>
    Restrict,

    /// <summary>Set NULL action.</summary>
    SetNull,

    /// <summary>Cascade action.</summary>
    Cascade
}
