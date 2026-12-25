// <copyright file="MvccRow.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Storage.Mvcc;

/// <summary>One visible row of a table scan on the MVCC store: the row key and its encoded value.</summary>
/// <param name="Key">The row key (the table's primary key as invariant text).</param>
/// <param name="Value">The row's encoded value.</param>
public readonly record struct MvccRow(string Key, byte[] Value);
