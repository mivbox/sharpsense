using Microsoft.EntityFrameworkCore;
using SharpSense.Application.Trace.GetCognitiveContext.Models;
using SharpSense.Domain.KnowledgeGraph.Enums;
using SharpSense.Infrastructure.Persistence;
using SharpSense.Infrastructure.Persistence.Records;

namespace SharpSense.Infrastructure.Trace;

internal sealed partial class CognitiveContextRepository
{
    private const int SampleLimit = 3;

    private static async Task<(
        CognitiveContextRelations Contracts,
        CognitiveContextRelations StateReferences,
        CognitiveContextRelations Boundaries)> ReadLeads(
        SharpSenseDbContext db,
        int[] scope,
        IReadOnlyDictionary<int, CognitiveContextHop> reached,
        CancellationToken ct)
    {
        var layers = scope.GroupBy(id => reached[id].Distance)
            .Select(static layer => layer.ToArray())
            .ToArray();
        var edges = db.DependencyEdges.AsNoTracking();
        var code = db.CodeNodes.AsNoTracking();
        var contracts = edges.Where(edge => edge.EdgeType == EdgeType.Implements &&
            code.Any(node => node.Id == edge.CallerNodeId) &&
            code.Any(node => node.Id == edge.CalleeNodeId));
        var stateReferences = edges.Where(edge => edge.EdgeType == EdgeType.FieldAccess &&
            code.Any(node => node.Id == edge.CalleeNodeId &&
                (node.NodeType == NodeType.Field || node.NodeType == NodeType.Property)));
        var graph = db.GraphNodes.AsNoTracking();
        var boundaries = edges.Where(edge =>
            (edge.EdgeType == EdgeType.HttpRequest &&
                graph.Any(node => node.Id == edge.CalleeNodeId && node.Kind == GraphNodeKind.Http)) ||
            (edge.EdgeType == EdgeType.Import &&
                graph.Any(node => node.Id == edge.CalleeNodeId && node.Kind == GraphNodeKind.Package)));

        return (
            await ReadBucket(contracts, scope, layers, includeIncoming: true, ct),
            await ReadBucket(stateReferences, scope, layers, includeIncoming: false, ct),
            await ReadBucket(boundaries, scope, layers, includeIncoming: false, ct));
    }

    private static async Task<CognitiveContextRelations> ReadBucket(
        IQueryable<DependencyEdgeRecord> edges,
        int[] scope,
        int[][] layers,
        bool includeIncoming,
        CancellationToken ct)
    {
        var outgoingIds = edges.Where(edge => EF.Parameter(scope).Contains(edge.CallerNodeId))
            .Select(static edge => edge.CallerNodeId);
        var scopedIds = includeIncoming
            ? outgoingIds.Concat(
                edges.Where(edge => EF.Parameter(scope).Contains(edge.CalleeNodeId) &&
                        !EF.Parameter(scope).Contains(edge.CallerNodeId))
                    .Select(static edge => edge.CallerNodeId))
            : outgoingIds;
        var count = await scopedIds.CountAsync(ct);
        var sampleTarget = Math.Min(count, SampleLimit);
        var sample = new List<CognitiveContextRelation>(sampleTarget);
        var visitedCount = 0;

        foreach (var layer in layers)
        {
            if (sample.Count == sampleTarget)
            {
                break;
            }

            var nearer = includeIncoming ? scope[..visitedCount] : [];
            var outgoing = edges.Where(edge => EF.Parameter(layer).Contains(edge.CallerNodeId));
            // Assign contracts to the nearer endpoint, breaking same-hop ties by node ID.
            if (includeIncoming)
            {
                outgoing = outgoing.Where(edge => !EF.Parameter(nearer).Contains(edge.CalleeNodeId) &&
                    (!EF.Parameter(layer).Contains(edge.CalleeNodeId) || edge.CallerNodeId <= edge.CalleeNodeId));
            }

            var candidates = outgoing.Select(static edge => new
            {
                edge.CallerNodeId,
                edge.CalleeNodeId,
                edge.EdgeType,
                InScopeNodeId = edge.CallerNodeId
            });
            if (includeIncoming)
            {
                var incoming = edges.Where(edge => EF.Parameter(layer).Contains(edge.CalleeNodeId) &&
                        !EF.Parameter(nearer).Contains(edge.CallerNodeId) &&
                        (!EF.Parameter(layer).Contains(edge.CallerNodeId) || edge.CalleeNodeId < edge.CallerNodeId))
                    .Select(static edge => new
                    {
                        edge.CallerNodeId,
                        edge.CalleeNodeId,
                        edge.EdgeType,
                        InScopeNodeId = edge.CalleeNodeId
                    });
                candidates = candidates.Concat(incoming);
            }

            sample.AddRange(
                await candidates.OrderBy(static candidate => candidate.InScopeNodeId)
                    .ThenBy(static candidate => candidate.EdgeType)
                    .ThenBy(static candidate => candidate.CallerNodeId)
                    .ThenBy(static candidate => candidate.CalleeNodeId)
                    .Take(sampleTarget - sample.Count)
                    .Select(static candidate => new CognitiveContextRelation(
                        candidate.CallerNodeId,
                        candidate.CalleeNodeId,
                        candidate.EdgeType,
                        candidate.InScopeNodeId))
                    .ToArrayAsync(ct));
            visitedCount += layer.Length;
        }

        return new CognitiveContextRelations(count, sample);
    }
}
