// <copyright file="VectorIndexIdentity.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Interfaces;

/// <summary>
/// The identity of the vector engine that built an index artifact: its id and revision (for example
/// <c>diskann</c> / <c>1.0.0-csharp-vamana</c>).
/// <para>
/// An artifact is a graph another process wrote; trusting one that another engine produced — or that an engine
/// revision produced whose graph format changed — answers with neighbours that are not nearest, which is worse than no
/// index at all. The engine therefore records this identity beside the artifact and compares it with what the optimizer
/// says it is now (issue #961).
/// </para>
/// </summary>
/// <param name="EngineId">The engine id (the same string the engine's artifact manifest carries).</param>
/// <param name="EngineRevision">The engine revision.</param>
public sealed record VectorIndexIdentity(string EngineId, string EngineRevision);
