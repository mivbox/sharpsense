using FluentResults;
using SharpSense.Application.Shared.Abstractions;
using SharpSense.Application.Shared.Errors;
using SharpSense.Application.Trace.Abstractions;
using SharpSense.Application.Trace.GetCognitiveContext.Models;
using SharpSense.Application.Trace.Models;
using SharpSense.Domain.KnowledgeGraph.Enums;

namespace SharpSense.Application.Trace.GetCognitiveContext;

internal sealed class GetCognitiveContextQueryHandler(ICognitiveContextRepository repository)
    : IQueryHandler<GetCognitiveContextQuery, Result<CognitiveContextResult>>
{
    public async Task<Result<CognitiveContextResult>> Handle(GetCognitiveContextQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        ct.ThrowIfCancellationRequested();
        if (query.NodeId <= 0 ||
            query.FocusNodeId is <= 0 ||
            query.MaxDepth is < 1 or > 10 ||
            query.Direction is not (TraceDirection.Caller or TraceDirection.Callee) ||
            query.ExpectedAnchorCanonicalId is { } canonicalId && string.IsNullOrWhiteSpace(canonicalId))
        {
            return Result.Fail(
                new ServiceError(
                    ServiceErrorCode.InvalidArgument,
                    "Use positive node IDs, a caller/callee direction, and a depth between 1 and 10."));
        }

        var result = await repository.GetCognitiveContext(query, ct);
        if (result.IsFailed)
        {
            return Result.Fail(result.Errors);
        }

        var facts = result.Value;
        var focus = BuildFocus(query.FocusNodeId, facts.Reached);
        var reach = focus is null
            ? new CognitiveContextReach(
                facts.Reached.Values.Count(static hop => hop.Distance == 1),
                facts.Reached.Values.Count(static hop => hop.Distance > 1))
            : null;
        var scope = focus switch
        {
            null => "neighborhood",
            { PathFromAnchor.Count: > 0 } => "witness",
            _ => "none"
        };

        return Result.Ok(
            new CognitiveContextResult(
                facts.GraphRevision,
                scope,
                query.NodeId,
                focus,
                new CognitiveContextTraversal(
                    query.Direction,
                    EdgeType.MethodCall,
                    query.MaxDepth,
                    facts.NodeLimit,
                    facts.StopReason),
                reach,
                facts.Breadth,
                MapLeads(facts.Contracts, facts.Reached),
                MapLeads(facts.StateReferences, facts.Reached),
                MapLeads(facts.Boundaries, facts.Reached),
                facts.Symbols));
    }

    private static CognitiveContextFocus? BuildFocus(
        int? focusNodeId,
        IReadOnlyDictionary<int, CognitiveContextHop> reached)
    {
        if (focusNodeId is not { } targetId)
        {
            return null;
        }

        return reached.ContainsKey(targetId)
            ? new CognitiveContextFocus(targetId, "found", BuildPath(targetId, reached))
            : new CognitiveContextFocus(targetId, "not_observed", []);
    }

    private static CognitiveContextLeads? MapLeads(
        CognitiveContextRelations? relations,
        IReadOnlyDictionary<int, CognitiveContextHop> reached)
        => relations is null
            ? null
            : new CognitiveContextLeads(
                relations.Count,
                [
                    .. relations.Sample.Select(relation => new CognitiveContextLead(
                        relation.SourceId,
                        relation.TargetId,
                        relation.EdgeKind,
                        relation.InScopeNodeId,
                        BuildPath(relation.InScopeNodeId, reached),
                        ReasonFor(relation.EdgeKind)))
                ]);

    private static int[] BuildPath(int nodeId, IReadOnlyDictionary<int, CognitiveContextHop> reached)
    {
        var path = new int[reached[nodeId].Distance + 1];
        for (var index = path.Length - 1; index >= 0; index--)
        {
            path[index] = nodeId;
            if (reached[nodeId].ParentId is { } parentId)
            {
                nodeId = parentId;
            }
        }

        return path;
    }

    private static string ReasonFor(EdgeType edgeKind)
        => edgeKind switch
        {
            EdgeType.Implements => "inspect_contract",
            EdgeType.FieldAccess => "inspect_field_or_property",
            EdgeType.HttpRequest => "inspect_outbound_http",
            EdgeType.Import => "inspect_package_import",
            _ => throw new InvalidOperationException($"Unexpected investigation edge: {edgeKind}.")
        };
}
