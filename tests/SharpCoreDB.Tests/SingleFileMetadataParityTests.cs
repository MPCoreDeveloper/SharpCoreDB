// <copyright file="SingleFileMetadataParityTests.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.IO;
using System.Linq;
using Xunit;

/// <summary>
/// Pins plan 008: <c>db is IMetadataProvider</c> answers the same for both storage modes, and the metadata
/// it returns agrees column for column. Before the change <c>SingleFileDatabase</c> had the methods (via
/// <c>IDatabase</c>) but not the interface, so the probe was true for a directory database and false for a
/// <c>.scdb</c> file — the roadmap item's explicit acceptance is that the two modes answer alike.
/// </summary>
public sealed class SingleFileMetadataParityTests : IDisposable
{
    private readonly DatabaseFactory _factory;
    private readonly string _dirPath;
    private readonly string _scdbPath;

    public SingleFileMetadataParityTests()
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _factory = services.BuildServiceProvider().GetRequiredService<DatabaseFactory>();
        _dirPath = Path.Combine(Path.GetTempPath(), $"SCDB_MetaParity_Dir_{Guid.NewGuid():N}");
        _scdbPath = Path.Combine(Path.GetTempPath(), $"SCDB_MetaParity_Scdb_{Guid.NewGuid():N}.scdb");
    }

    public void Dispose()
    {
        try { if (File.Exists(_scdbPath)) File.Delete(_scdbPath); } catch { }
        try { if (Directory.Exists(_dirPath)) Directory.Delete(_dirPath, true); } catch { }
    }

    [Fact]
    public void MetadataProvider_ProbeAndMetadata_AgreeAcrossStorageModes()
    {
        var singleFile = _factory.CreateWithOptions(_scdbPath, "pw", DatabaseOptions.CreateSingleFileDefault());
        var directory = _factory.Create(_dirPath, "pw");
        try
        {
            const string ddl = "CREATE TABLE docs (id INTEGER PRIMARY KEY, name TEXT, score REAL)";
            singleFile.ExecuteSQL(ddl);
            directory.ExecuteSQL(ddl);

            // The probe: both modes must answer yes (the .scdb side was false before the change).
            Assert.True(singleFile is IMetadataProvider, "single-file database must be an IMetadataProvider");
            Assert.True(directory is IMetadataProvider, "directory database must be an IMetadataProvider");

            var singleTables = ((IMetadataProvider)singleFile).GetTables();
            var dirTables = ((IMetadataProvider)directory).GetTables();
            Assert.Contains(singleTables, t => t.Name == "docs" && t.Type == "TABLE");
            Assert.Contains(dirTables, t => t.Name == "docs" && t.Type == "TABLE");

            // Column parity — the fields a schema tool reads, compared one for one.
            var singleColumns = ((IMetadataProvider)singleFile).GetColumns("docs")
                .Select(c => (c.Table, c.Name, c.DataType, c.Ordinal, c.IsNullable, c.Collation))
                .ToList();
            var dirColumns = ((IMetadataProvider)directory).GetColumns("docs")
                .Select(c => (c.Table, c.Name, c.DataType, c.Ordinal, c.IsNullable, c.Collation))
                .ToList();

            Assert.Equal(dirColumns, singleColumns);
            Assert.Equal(new[] { "id", "name", "score" }, singleColumns.Select(c => c.Name));
        }
        finally
        {
            (singleFile as IDisposable)?.Dispose();
            (directory as IDisposable)?.Dispose();
        }
    }
}
