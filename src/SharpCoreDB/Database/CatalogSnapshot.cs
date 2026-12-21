// <copyright file="CatalogSnapshot.cs" company="MPCoreDeveloper">
// Copyright (c) 2026 MPCoreDeveloper. All rights reserved.
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>
namespace SharpCoreDB;

using SharpCoreDB.Services;

/// <summary>
/// Converts between the parser's live catalog registries (views, stored procedures) and the persisted
/// <see cref="DatabaseCatalogDto"/> — one resolver for both storage layouts, so a client cannot be told two different
/// things about the same database depending on how it was opened.
/// </summary>
internal static class CatalogSnapshot
{
    /// <summary>
    /// Captures the parser's registries into a catalog document.
    /// </summary>
    /// <param name="parser">The parser whose registries are authoritative, or <see langword="null"/> when this handle
    /// never created one (a read-only metadata open) — in which case the document as loaded is returned unchanged.</param>
    /// <param name="loaded">The catalog document as loaded, whose layout-specific parts are carried through.</param>
    /// <returns>The catalog document to persist.</returns>
    internal static DatabaseCatalogDto Capture(SqlParser? parser, DatabaseCatalogDto? loaded)
    {
        if (parser is null)
        {
            return loaded ?? new DatabaseCatalogDto();
        }

        List<PersistedViewDto> views =
        [
            .. parser.GetRegisteredViews().Select(static view => new PersistedViewDto
            {
                Name = view.Name,
                SelectQuery = view.SelectQuery,
                IsMaterialized = view.IsMaterialized,
                Columns = view.Columns is null ? null : new List<string>(view.Columns),
                WithCheckOption = view.WithCheckOption,
            }),
        ];

        List<PersistedProcedureDto> procedures =
        [
            .. parser.GetRegisteredProcedures().Select(static procedure => new PersistedProcedureDto
            {
                Name = procedure.Name,
                Body = procedure.Body,
                Parameters =
                [
                    .. procedure.Parameters.Select(static parameter => new PersistedProcedureParameterDto
                    {
                        Name = parameter.Name,
                        TypeName = parameter.TypeName,
                        Mode = parameter.Mode,
                    }),
                ],
            }),
        ];

        List<PersistedTriggerDto> triggers =
        [
            .. parser.GetRegisteredTriggers().Select(static trigger => new PersistedTriggerDto
            {
                Name = trigger.Name,
                TableName = trigger.TableName,
                Timing = trigger.Timing.ToString().ToUpperInvariant(),
                Event = trigger.Event.ToString().ToUpperInvariant(),
                Body = trigger.Body,
            }),
        ];

        List<PersistedSequenceDto> sequences =
        [
            .. parser.GetRegisteredSequences().Select(static sequence => new PersistedSequenceDto
            {
                Name = sequence.Name,
                StartWith = sequence.StartWith,
                IncrementBy = sequence.IncrementBy,
                CurrentValue = sequence.CurrentValue,
            }),
        ];

        return new DatabaseCatalogDto
        {
            Version = DatabaseCatalogDto.CurrentVersion,
            Views = views,
            Procedures = procedures,
            Triggers = triggers,
            Sequences = sequences,
            Schemas = [.. parser.GetRegisteredSchemas()],

            // Table-level CHECK constraints belong to the storage layout, not to the parser: carried through verbatim.
            TableChecks = loaded?.TableChecks,
            TableIdentitySeeds = loaded?.TableIdentitySeeds,
            TableIdentitySteps = loaded?.TableIdentitySteps,
        };
    }

    /// <summary>
    /// Seeds a freshly created parser with a persisted catalog. Registration is not DDL, so a read-only database
    /// restores its views and procedures too.
    /// </summary>
    /// <param name="catalog">The catalog document as loaded, or <see langword="null"/> when there is none.</param>
    /// <param name="parser">The parser to seed.</param>
    internal static void Restore(DatabaseCatalogDto? catalog, SqlParser parser)
    {
        ArgumentNullException.ThrowIfNull(parser);

        if (catalog is null)
        {
            return;
        }

        foreach (var view in catalog.Views ?? [])
        {
            if (string.IsNullOrWhiteSpace(view?.Name) || string.IsNullOrWhiteSpace(view.SelectQuery))
            {
                continue;
            }

            parser.RegisterPersistedView(
                view.Name, view.SelectQuery, view.IsMaterialized, view.Columns, view.WithCheckOption);
        }

        foreach (var procedure in catalog.Procedures ?? [])
        {
            if (string.IsNullOrWhiteSpace(procedure?.Name) || string.IsNullOrWhiteSpace(procedure.Body))
            {
                continue;
            }

            List<ProcedureParameter> parameters = [];
            foreach (var parameter in procedure.Parameters ?? [])
            {
                if (!string.IsNullOrWhiteSpace(parameter?.Name))
                {
                    parameters.Add(new ProcedureParameter(parameter.Name, parameter.TypeName ?? "TEXT", parameter.Mode));
                }
            }

            parser.RegisterPersistedProcedure(procedure.Name, parameters, procedure.Body);
        }

        foreach (var trigger in catalog.Triggers ?? [])
        {
            // A trigger the document cannot describe (no name or table, an unknown timing or event) is skipped rather
            // than making the database unopenable, as a view or procedure entry without its defining text is.
            if (string.IsNullOrWhiteSpace(trigger?.Name) || string.IsNullOrWhiteSpace(trigger.TableName) ||
                !Enum.TryParse<TriggerTiming>(trigger.Timing, ignoreCase: true, out var timing) ||
                !Enum.TryParse<TriggerEvent>(trigger.Event, ignoreCase: true, out var triggerEvent))
            {
                continue;
            }

            parser.RegisterPersistedTrigger(trigger.Name, trigger.TableName, timing, triggerEvent, trigger.Body ?? string.Empty);
        }

        foreach (var sequence in catalog.Sequences ?? [])
        {
            if (string.IsNullOrWhiteSpace(sequence?.Name))
            {
                continue;
            }

            parser.RegisterPersistedSequence(sequence.Name, sequence.StartWith, sequence.IncrementBy, sequence.CurrentValue);
        }

        foreach (var schema in catalog.Schemas ?? [])
        {
            if (!string.IsNullOrWhiteSpace(schema))
            {
                parser.RegisterPersistedSchema(schema);
            }
        }
    }
}
