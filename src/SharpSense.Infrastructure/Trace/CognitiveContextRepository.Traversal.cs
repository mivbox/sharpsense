using Microsoft.EntityFrameworkCore;
using SharpSense.Application.Trace.GetCognitiveContext.Models;
using SharpSense.Application.Trace.Models;
using SharpSense.Domain.KnowledgeGraph.Enums;
using SharpSense.Infrastructure.Persistence;

namespace SharpSense.Infrastructure.Trace;

internal sealed partial class CognitiveContextRepository
{
    private const int NodeLimit = 500;

    private static async Task<string> WalkMethodCalls(
        SharpSenseDbContext db,
        GetCognitiveContextQuery query,
        Dictionary<int, CognitiveContextHop> reached,
        CancellationToken ct)
    {
        if (query.FocusNodeId == query.NodeId)
        {
            return "focus_found";
        }

        var frontier = new[] { query.NodeId };
        for (var depth = 1; depth <= query.MaxDepth && frontier.Length > 0; depth++)
        {
            var remaining = NodeLimit - (reached.Count - 1);
            var next = await ReadLayer(
                db,
                query.Direction,
                frontier,
                reached.Keys.ToArray(),
                remaining + 1,
                ct);
            frontier = next.Take(remaining)
                .Select(static candidate => candidate.NodeId)
                .ToArray();
            foreach (var candidate in next.Take(remaining))
            {
                reached.Add(candidate.NodeId, new CognitiveContextHop(depth, candidate.ParentId));
            }

            if (query.FocusNodeId is { } focusId && reached.ContainsKey(focusId))
            {
                return "focus_found";
            }

            if (next.Length > remaining)
            {
                return "node_limit";
            }
        }

        var beyondDepth = frontier.Length == 0
            ? []
            : await ReadLayer(
                db,
                query.Direction,
                frontier,
                reached.Keys.ToArray(),
                1,
                ct);

        return beyondDepth.Length == 0 ? "complete" : "depth_limit";
    }

    private static Task<CallCandidate[]> ReadLayer(
        SharpSenseDbContext db,
        TraceDirection direction,
        int[] frontier,
        int[] visited,
        int take,
        CancellationToken ct)
    {
        var edges = db.DependencyEdges.AsNoTracking()
            .Where(static edge => edge.EdgeType == EdgeType.MethodCall);
        var links = direction == TraceDirection.Callee
            ? edges.Where(edge => EF.Parameter(frontier).Contains(edge.CallerNodeId))
                .Select(static edge => new
                {
                    Parent = edge.CallerNodeId,
                    Next = edge.CalleeNodeId
                })
            : edges.Where(edge => EF.Parameter(frontier).Contains(edge.CalleeNodeId))
                .Select(static edge => new
                {
                    Parent = edge.CalleeNodeId,
                    Next = edge.CallerNodeId
                });
        var candidates =
            from link in links
            join node in db.CodeNodes.AsNoTracking() on link.Next equals node.Id
            where (node.NodeType == NodeType.Method || node.NodeType == NodeType.Component) &&
                !EF.Parameter(visited).Contains(link.Next)
            group link by link.Next
            into paths
            orderby paths.Key
            select new CallCandidate(paths.Key, paths.Min(static path => path.Parent));

        return candidates.Take(take)
            .ToArrayAsync(ct);
    }

    private sealed record CallCandidate(int NodeId, int ParentId);
}
