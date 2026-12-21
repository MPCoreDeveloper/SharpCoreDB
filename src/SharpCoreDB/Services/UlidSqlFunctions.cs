// <copyright file="UlidSqlFunctions.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace SharpCoreDB.Services;

using System;
using System.Collections.Generic;
using System.Globalization;

/// <summary>
/// The SQL surface of a ULID's embedded timestamp: <c>ULID()</c>/<c>ULID_NEW()</c>/<c>NEWULID()</c>,
/// <c>ULID_EPOCH(ulid)</c> and <c>ULID_TIMESTAMP(ulid)</c>. Shared by the scalar-expression evaluator and the
/// AST/function fallback so every path answers the same value.
/// </summary>
internal static class UlidSqlFunctions
{
    /// <summary>The scalar functions this class answers (upper-case names).</summary>
    internal static bool IsUlidFunction(string upperName) => upperName switch
    {
        "ULID" or "ULID_NEW" or "NEWULID" or "ULID_EPOCH" or "ULID_TIMESTAMP" => true,
        _ => false,
    };

    /// <summary>Evaluates one of the ULID SQL functions.</summary>
    /// <param name="upperName">The upper-case function name.</param>
    /// <param name="arguments">The evaluated arguments.</param>
    /// <returns>The function result; <see langword="null"/> for a NULL or invalid ULID argument.</returns>
    /// <exception cref="InvalidOperationException">The function received the wrong number of arguments.</exception>
    internal static object? Evaluate(string upperName, IReadOnlyList<object?> arguments)
    {
        switch (upperName)
        {
            case "ULID":
            case "ULID_NEW":
            case "NEWULID":
                RequireCount(upperName, arguments, 0);
                return Ulid.NewUlid().Value;

            case "ULID_EPOCH":
                RequireCount(upperName, arguments, 1);
                return TryGetEpoch(arguments[0], out long epoch) ? epoch : null;

            case "ULID_TIMESTAMP":
                RequireCount(upperName, arguments, 1);
                return TryGetEpoch(arguments[0], out long timestamp)
                    ? DateTimeOffset.FromUnixTimeMilliseconds(timestamp).UtcDateTime
                        .ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)
                    : null;

            default:
                throw new ArgumentOutOfRangeException(nameof(upperName), upperName, "not a ULID SQL function");
        }
    }

    private static void RequireCount(string upperName, IReadOnlyList<object?> arguments, int expected)
    {
        if (arguments.Count != expected)
        {
            throw new InvalidOperationException(
                $"wrong number of arguments to function {upperName.ToLowerInvariant()}()");
        }
    }

    private static bool TryGetEpoch(object? value, out long epoch)
    {
        epoch = 0;
        switch (value)
        {
            case null:
            case DBNull:
                return false;
            case Ulid ulid when ulid.HasValue():
                epoch = ulid.ToEpoch();
                return true;
            default:
                var text = Convert.ToString(value, CultureInfo.InvariantCulture);
                if (text is null || !Ulid.TryParse(text, out var parsed) || parsed is null)
                {
                    return false;
                }

                epoch = parsed.ToEpoch();
                return true;
        }
    }
}
