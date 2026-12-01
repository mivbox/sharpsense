using FluentResults;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using SharpSense.Application.Memory.ListMemories.Models;
using SharpSense.Application.Shared.Abstractions;
using SharpSense.Domain.KnowledgeGraph.Enums;

namespace SharpSense.Cli.Ui.Api;

internal static class ListMemoriesEndpoint
{
    public static IEndpointRouteBuilder MapListMemoriesEndpoint(this IEndpointRouteBuilder builder)
    {
        builder.MapGet("/list", ListMemories)
            .WithName(nameof(ListMemories))
            .Produces<ListMemoriesResult>()
            .ProducesProblem(400);

        return builder;
    }

    private static async Task<IResult> ListMemories(
        [AsParameters] ListMemoriesQueryParameters query,
        IQueryHandler<ListMemoriesQuery, Result<ListMemoriesResult>> handler,
        CancellationToken ct)
    {
        var intentFilter = new List<MemoryIntent>();
        foreach (var raw in (query.Intents ?? string.Empty).Split(
                     ',',
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Enum.TryParse<MemoryIntent>(raw, ignoreCase: true, out var intent) || !Enum.IsDefined(intent))
            {
                return UiProblemResults.Invalid($"Unknown memory intent '{raw}'.");
            }

            intentFilter.Add(intent);
        }

        var tagFilter = (query.Tags ?? string.Empty).Split(
            ',',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var result = await handler.Handle(
            new ListMemoriesQuery(
                intentFilter.Count == 0 ? null : intentFilter.ToArray(),
                tagFilter.Length == 0 ? null : tagFilter,
                query.StaleOnly ?? false,
                query.SearchText,
                query.Limit ?? 50,
                query.Offset ?? 0),
            ct);

        return result.IsSuccess ? Results.Ok(result.Value) : UiProblemResults.Failure(result.Errors);
    }

    private sealed record ListMemoriesQueryParameters(
        [property: FromQuery(Name = "intents")]
        string? Intents,
        [property: FromQuery(Name = "tags")]
        string? Tags,
        [property: FromQuery(Name = "staleOnly")]
        bool? StaleOnly,
        [property: FromQuery(Name = "searchText")]
        string? SearchText,
        [property: FromQuery(Name = "limit")]
        int? Limit,
        [property: FromQuery(Name = "offset")]
        int? Offset);
}
