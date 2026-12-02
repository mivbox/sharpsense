using FluentResults;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using SharpSense.Application.Shared.Abstractions;
using SharpSense.Application.Trace.GetCognitiveContext.Models;
using SharpSense.Application.Trace.Models;

namespace SharpSense.Cli.Ui.Api;

internal static class GetCognitiveContextEndpoint
{
    public static IEndpointRouteBuilder MapGetCognitiveContextEndpoint(this IEndpointRouteBuilder builder)
    {
        builder.MapPost("/cognitive-context", GetCognitiveContext)
            .WithName(nameof(GetCognitiveContext))
            .WithTags("Trace")
            .Produces<CognitiveContextResponse>()
            .ProducesProblem(400)
            .ProducesProblem(404)
            .ProducesProblem(409);

        return builder;
    }

    private static async Task<IResult> GetCognitiveContext(
        CognitiveContextRequest request,
        IQueryHandler<GetCognitiveContextQuery, Result<CognitiveContextResult>> handler,
        CancellationToken ct)
    {
        TraceDirection? direction = request.Direction?.ToLowerInvariant() switch
        {
            "caller" => TraceDirection.Caller,
            "callee" => TraceDirection.Callee,
            _ => null
        };
        if (direction is null || string.IsNullOrWhiteSpace(request.ExpectedAnchorCanonicalId))
        {
            return UiProblemResults.Invalid(
                "A caller/callee direction and the trace anchor canonical ID are required.");
        }

        var result = await handler.Handle(
            new GetCognitiveContextQuery(
                request.NodeId,
                direction.Value,
                request.MaxDepth,
                ExpectedAnchorCanonicalId: request.ExpectedAnchorCanonicalId),
            ct);
        if (result.IsFailed)
        {
            return UiProblemResults.Failure(result.Errors);
        }

        var brief = result.Value;
        if (brief is not
            {
                Reach: { } reach,
                Breadth: { } breadth,
                Contracts: { } contracts,
                StateReferences: { } stateReferences,
                Boundaries: { } boundaries
            })
        {
            throw new InvalidOperationException("The investigation did not return a neighborhood brief.");
        }

        return Results.Ok(
            new CognitiveContextResponse(
                brief.GraphRevision,
                brief.AnchorNodeId,
                brief.Traversal,
                reach,
                breadth,
                contracts,
                stateReferences,
                boundaries,
                brief.Symbols,
                new CognitiveContextAnalysisCoverage(
                    CognitiveContextCoverage.StateReferences,
                    CognitiveContextCoverage.NotAnalyzed,
                    CognitiveContextCoverage.NotAnalyzed,
                    CognitiveContextCoverage.NotAnalyzed)));
    }
}
