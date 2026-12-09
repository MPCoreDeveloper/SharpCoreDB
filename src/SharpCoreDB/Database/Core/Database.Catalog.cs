// <copyright file="Database.Catalog.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB;

using System.Text.Json;
using SharpCoreDB.Constants;
using SharpCoreDB.Services;

/// <summary>
/// Directory-mode persistence of the catalog objects that are not tables: views and stored procedures.
/// <para>
/// They live in the same metadata document as the tables, under <see cref="PersistenceConstants.CatalogKey"/>, and are
/// restored <b>lazily</b> — when the shared parser is created, not when the database is opened. That matters for the
/// access pattern a client's metadata route uses: it opens a handle per call and asks for constraints and views, and
/// an eager parser would make every such handle pay for a parser it may never need.
/// </para>
/// </summary>
public partial class Database
{
    /// <summary>The catalog document as loaded, or as last captured for persistence.</summary>
    private DatabaseCatalogDto _catalog = new();

    /// <summary>
    /// Reads the catalog document out of the metadata dictionary.
    /// </summary>
    /// <param name="meta">The deserialized metadata document.</param>
    /// <remarks>
    /// Called before the table block is examined, because a database can hold views and no tables — the metadata
    /// document has several early returns past that point, and a catalog read behind them would be lost for exactly
    /// such a database.
    /// </remarks>
    private void LoadCatalog(Dictionary<string, object> meta)
    {
        if (!meta.TryGetValue(PersistenceConstants.CatalogKey, out var catalogObject) || catalogObject is null)
        {
            return;
        }

        var catalogJson = catalogObject.ToString();
        if (string.IsNullOrWhiteSpace(catalogJson))
        {
            return;
        }

        try
        {
            this._catalog = JsonSerializer.Deserialize(
                catalogJson,
                MetadataJsonOptions.GetTypeInfo<DatabaseCatalogDto>()) ?? new DatabaseCatalogDto();
        }
        catch (JsonException)
        {
            // A catalog this build cannot read (corrupt, or written by a newer engine with a shape it does not
            // understand) must not make the database unreadable: the tables are still the data.
            this._catalog = new DatabaseCatalogDto();
        }
    }

    /// <summary>Seeds a freshly created parser with the persisted catalog.</summary>
    /// <param name="parser">The parser to seed.</param>
    private void SeedPersistedCatalog(SqlParser parser) => CatalogSnapshot.Restore(this._catalog, parser);

    /// <summary>
    /// Captures the live catalog for persistence. The parser's registries are authoritative when one exists; otherwise
    /// the document as loaded is written back unchanged, so a save never drops objects it did not touch.
    /// </summary>
    /// <returns>The catalog document to persist.</returns>
    private DatabaseCatalogDto CaptureCatalog() => this._catalog = CatalogSnapshot.Capture(_sharedSqlParser, this._catalog);

    /// <summary>Whether a catalog document carries anything at all.</summary>
    /// <param name="catalog">The document.</param>
    /// <returns><see langword="true"/> when it holds at least one object.</returns>
    private static bool HasCatalogContent(DatabaseCatalogDto catalog) =>
        (catalog.Views?.Count ?? 0) > 0 ||
        (catalog.Procedures?.Count ?? 0) > 0 ||
        (catalog.TableChecks?.Count ?? 0) > 0;
}
