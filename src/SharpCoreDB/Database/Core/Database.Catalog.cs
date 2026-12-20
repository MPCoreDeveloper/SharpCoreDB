// <copyright file="Database.Catalog.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB;

using System.Text.Json;
using SharpCoreDB.Constants;
using SharpCoreDB.DataStructures;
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
    /// Reads one table's declared index definitions out of its metadata entry.
    /// </summary>
    /// <param name="tableDictionary">The table's entry in the metadata document.</param>
    /// <returns>The definitions, or <see langword="null"/> when the table declares none.</returns>
    /// <remarks>
    /// Read separately from the <see cref="Table"/> round-trip because the definitions are a get-only member on the
    /// table — the persisted form is the DTO's list, replayed through <c>RestoreIndexDefinitions</c>. A list this build
    /// cannot parse is dropped rather than making the database unreadable: the rows are still the data.
    /// </remarks>
    private static List<PersistedIndexDto>? ReadIndexDefinitions(Dictionary<string, object> tableDictionary)
    {
        if (!tableDictionary.TryGetValue(nameof(TableMetadataDto.Indexes), out var indexesObject) || indexesObject is null)
        {
            return null;
        }

        var indexesJson = indexesObject.ToString();
        if (string.IsNullOrWhiteSpace(indexesJson))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(
                indexesJson,
                MetadataJsonOptions.GetTypeInfo<List<PersistedIndexDto>>());
        }
        catch (JsonException)
        {
            return null;
        }
    }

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
    /// Gets the stored procedures this database holds, for the logical copy
    /// (<see cref="LogicalDatabaseCopy"/>) — the metadata contract exposes views but not procedure bodies.
    /// </summary>
    /// <returns>The procedure definitions, in name order.</returns>
    internal IReadOnlyList<StoredProcedureDefinition> GetRegisteredProcedureDefinitions() =>
        GetSharedSqlParser().GetRegisteredProcedures();

    /// <summary>
    /// Reads the user store (<c>users.json</c>) through the database's storage, i.e. decrypted with the current master key.
    /// </summary>
    /// <returns>The plaintext JSON, or <see langword="null"/> when the database has no users file.</returns>
    /// <remarks>
    /// Used by a password change, which rewrites a directory database under a new key: the user store sits beside the
    /// tables and is encrypted with the same master key, so it has to travel with them.
    /// </remarks>
    internal string? ReadUserStoreJson()
    {
        var usersPath = Path.Combine(_dbPath, "users.json");
        return storage.Read(usersPath);
    }

    /// <summary>
    /// Writes the user store (<c>users.json</c>) through the database's storage, i.e. encrypted with the current master key.
    /// </summary>
    /// <param name="json">The plaintext JSON to store; <see langword="null"/> is ignored.</param>
    internal void WriteUserStoreJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return;
        }

        storage.Write(Path.Combine(_dbPath, "users.json"), json);
    }

    /// <inheritdoc />
    string? IUserStoreHost.ReadUserStoreJson() => this.ReadUserStoreJson();

    /// <inheritdoc />
    void IUserStoreHost.WriteUserStoreJson(string? json) => this.WriteUserStoreJson(json);

    /// <summary>
    /// Resolves a table's persisted data-file path against the directory that was opened.
    /// </summary>
    /// <param name="recorded">The path stored in the metadata document.</param>
    /// <returns>The path to use for this handle: the file of that name inside the opened directory.</returns>
    /// <remarks>
    /// <para>
    /// Directory metadata used to record an <b>absolute</b> data-file path per table, captured when the table was created.
    /// A database folder that was copied or moved elsewhere therefore pointed every table at the old location — the copy
    /// read the original's file, and a write through the copy landed in it. The data file belongs to the directory that
    /// was opened, so only the recorded <b>file name</b> survives this method.
    /// </para>
    /// <para>
    /// It deliberately asks the filesystem nothing. The earlier form chose between the two paths with
    /// <see cref="File.Exists(string)"/> and fell back to the recorded path when the file was only there, which is a
    /// filesystem oracle: it lets a recorded value probe for the existence of an arbitrary path, and it is what let a
    /// copy read a file outside its own folder. A database written by an older build keeps working (its data files sit
    /// in the folder, under the name recorded), and the next save rewrites the value in its relative form.
    /// </para>
    /// </remarks>
    internal string ResolveDataFilePath(string recorded)
    {
        if (string.IsNullOrWhiteSpace(recorded))
        {
            return recorded;
        }

        var fileName = Path.GetFileName(recorded);
        if (string.IsNullOrEmpty(fileName))
        {
            return recorded;
        }

        return Path.Combine(_dbPath, fileName);
    }

    /// <summary>
    /// The data-file path as it would be <b>persisted</b> for a table, so a test can pin the stored form (the metadata
    /// document itself is encrypted).
    /// </summary>
    /// <param name="tableName">The table.</param>
    /// <returns>The persisted path, or <see langword="null"/> when the table is unknown.</returns>
    internal string? GetPersistedDataFile(string tableName) =>
        tables.TryGetValue(tableName, out var table) ? ToPersistedDataFile(table.DataFile) : null;

    /// <summary>
    /// The form a table's data-file path is stored in: the bare file name when the file sits in the database directory, the
    /// path as-is otherwise.
    /// </summary>
    /// <param name="dataFile">The live path.</param>
    /// <returns>The path to persist.</returns>
    /// <remarks>
    /// Relative by default, so metadata describes the database rather than the machine and folder it was created in. The
    /// load path resolves both forms (<see cref="ResolveDataFilePath"/>), so a database written by an older build — with
    /// absolute paths — keeps working and becomes relative the next time it is saved.
    /// </remarks>
    private string ToPersistedDataFile(string dataFile)
    {
        if (string.IsNullOrWhiteSpace(dataFile))
        {
            return dataFile;
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(dataFile));
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_dbPath));
        return string.Equals(Path.TrimEndingDirectorySeparator(directory ?? string.Empty), root, StringComparison.OrdinalIgnoreCase)
            ? Path.GetFileName(dataFile)
            : dataFile;
    }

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
        (catalog.Triggers?.Count ?? 0) > 0 ||
        (catalog.Sequences?.Count ?? 0) > 0 ||
        (catalog.Schemas?.Count ?? 0) > 0 ||
        (catalog.TableChecks?.Count ?? 0) > 0;
}
