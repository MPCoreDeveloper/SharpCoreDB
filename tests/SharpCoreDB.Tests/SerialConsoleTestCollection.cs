// <copyright file="SerialConsoleTestCollection.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper and GitHub Copilot. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Tests;

using Xunit;

/// <summary>
/// Collection definition for tests that redirect <see cref="Console.Out"/>: the redirect is process-wide
/// state, so these tests cannot run beside any other collection that writes to the console.
/// </summary>
[CollectionDefinition("SerialConsoleTests", DisableParallelization = true)]
public class SerialConsoleTestCollection;
