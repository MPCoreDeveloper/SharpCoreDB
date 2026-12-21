// <copyright file="DialectProfileTestHost.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Microsoft.Extensions.DependencyInjection;
using SharpCoreDB.Interfaces;
using System;
using System.Globalization;
using System.IO;

/// <summary>Shared database factory and temp-root lifetime for the dialect profile test classes.</summary>
internal sealed class DialectProfileTestHost : IDisposable
{
    private readonly ServiceProvider _provider;
    private readonly string _root;
    private readonly string _filePrefix;

    internal DialectProfileTestHost(string rootPrefix, string filePrefix)
    {
        var services = new ServiceCollection();
        services.AddSharpCoreDB();
        _provider = services.BuildServiceProvider();
        Factory = _provider.GetRequiredService<DatabaseFactory>();
        _root = Path.Combine(Path.GetTempPath(), $"{rootPrefix}_{Guid.NewGuid():N}");
        _filePrefix = filePrefix;
        Directory.CreateDirectory(_root);
    }

    internal DatabaseFactory Factory { get; }

    internal string Root => _root;

    internal IDatabase Open(SqlDialectKind dialect, bool singleFile) => Factory.Create(
        Path.Combine(_root, singleFile ? _filePrefix + ".scdb" : _filePrefix + "dir"), "pw",
        config: new DatabaseConfig { SqlDialect = dialect });

    internal static string Text(object? value) => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "NULL";

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
        _provider.Dispose();
    }
}
