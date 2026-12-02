using FluentResults;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using SharpSense.Application.Shared.Errors;
using SharpSense.Application.Trace.Abstractions;
using SharpSense.Application.Trace.GetCognitiveContext.Models;
using SharpSense.Domain.KnowledgeGraph.Enums;
using SharpSense.Infrastructure.Persistence;

namespace SharpSense.Infrastructure.Trace;

internal sealed partial class CognitiveContextRepository(IDbContextFactory<SharpSenseDbContext> contextFactory)
    : ICognitiveContextRepository
{
    public async Task<Result<CognitiveContextFacts>> GetCognitiveContext(
        GetCognitiveContextQuery query,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);

        await using var db = await contextFactory.CreateDbContextAsync(ct);
        await db.Database.OpenConnectionAsync(ct);
        await using var snapshot = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
        await using var transaction = await db.Database.UseTransactionAsync(snapshot, ct);
        var graphRevision = await db.IndexRunState.AsNoTracking()
                .Select(static state => state.GraphRevision)
                .SingleOrDefaultAsync(ct) ??
            "initial";

        var targetIds = query.FocusNodeId is { } focusId && focusId != query.NodeId
            ? new[] { query.NodeId, focusId }
            : [query.NodeId];
        var targets = await ReadTargets(db, targetIds, ct);
        foreach (var nodeId in targetIds)
        {
            if (!targets.TryGetValue(nodeId, out var target))
            {
                return Result.Fail(
                    new ServiceError(ServiceErrorCode.NotFound, $"No indexed code node exists for id {nodeId}."));
            }

            if (nodeId == query.NodeId &&
                query.ExpectedAnchorCanonicalId is { } expected &&
                !string.Equals(expected, target.CanonicalId, StringComparison.Ordinal))
            {
                return Result.Fail(
                    new ServiceError(
                        ServiceErrorCode.Conflict,
                        "The trace anchor changed in the index. Run Trace again before investigating."));
            }

            if (target.NodeType is not (NodeType.Method or NodeType.Component))
            {
                return Result.Fail(
                    new ServiceError(
                        ServiceErrorCode.InvalidArgument,
                        $"Node {nodeId} is not an indexed method or component."));
            }
        }

        var reached = new Dictionary<int, CognitiveContextHop> { [query.NodeId] = new(0, null) };
        var stopReason = await WalkMethodCalls(db, query, reached, ct);
        var scope = SelectScope(query.FocusNodeId, reached);
        if (scope.Length == 0)
        {
            return Result.Ok(
                new CognitiveContextFacts(
                    graphRevision,
                    stopReason,
                    NodeLimit,
                    reached,
                    null,
                    null,
                    null,
                    null,
                    await ReadSymbols(db, targetIds, ct)));
        }

        var breadth = await ReadBreadth(db, scope, ct);
        var (contracts, state, boundaries) = await ReadLeads(db, scope, reached, ct);
        var symbolIds = targetIds.ToHashSet();
        foreach (var relation in contracts.Sample.Concat(state.Sample).Concat(boundaries.Sample))
        {
            symbolIds.Add(relation.SourceId);
            symbolIds.Add(relation.TargetId);
            AddWitness(relation.InScopeNodeId, reached, symbolIds);
        }

        if (query.FocusNodeId is { } focusedNodeId)
        {
            AddWitness(focusedNodeId, reached, symbolIds);
        }

        return Result.Ok(
            new CognitiveContextFacts(
                graphRevision,
                stopReason,
                NodeLimit,
                reached,
                breadth,
                contracts,
                state,
                boundaries,
                await ReadSymbols(db, symbolIds.ToArray(), ct)));
    }

    private static Task<Dictionary<int, TargetNode>> ReadTargets(
        SharpSenseDbContext db,
        int[] nodeIds,
        CancellationToken ct)
    {
        var query =
            from node in db.CodeNodes.AsNoTracking()
            join graphNode in db.GraphNodes.AsNoTracking() on node.Id equals graphNode.Id
            where EF.Parameter(nodeIds).Contains(node.Id)
            select new TargetNode(node.Id, graphNode.CanonicalId, node.NodeType);

        return query.ToDictionaryAsync(static node => node.Id, ct);
    }

    private static int[] SelectScope(int? focusId, Dictionary<int, CognitiveContextHop> reached)
    {
        if (focusId is not { } targetId)
        {
            return reached.OrderBy(static pair => pair.Value.Distance)
                .ThenBy(static pair => pair.Key)
                .Select(static pair => pair.Key)
                .ToArray();
        }

        if (!reached.ContainsKey(targetId))
        {
            return [];
        }

        var nodes = new HashSet<int>();
        AddWitness(targetId, reached, nodes);

        return nodes.OrderBy(id => reached[id].Distance)
            .ToArray();
    }

    private static void AddWitness(
        int nodeId,
        IReadOnlyDictionary<int, CognitiveContextHop> reached,
        HashSet<int> nodeIds)
    {
        for (int? current = nodeId; current is { } id; current = reached[id].ParentId)
        {
            nodeIds.Add(id);
        }
    }

    private static async Task<CognitiveContextBreadth> ReadBreadth(
        SharpSenseDbContext db,
        int[] scope,
        CancellationToken ct)
    {
        var locations = await db.CodeNodes.AsNoTracking()
            .Where(node => EF.Parameter(scope).Contains(node.Id))
            .Select(static node => new
            {
                node.DocumentId,
                node.ProjectNodeId
            })
            .ToArrayAsync(ct);

        return new CognitiveContextBreadth(
            locations.Length,
            locations.Select(static location => location.DocumentId).Distinct().Count(),
            locations.Select(static location => location.ProjectNodeId).OfType<int>().Distinct().Count(),
            locations.Count(static location => location.ProjectNodeId is null));
    }

    private static Task<CognitiveContextSymbol[]> ReadSymbols(
        SharpSenseDbContext db,
        int[] nodeIds,
        CancellationToken ct)
    {
        var symbols =
            from node in db.CodeNodes.AsNoTracking()
            join document in db.Documents.AsNoTracking() on node.DocumentId equals document.Id
            where EF.Parameter(nodeIds).Contains(node.Id)
            orderby node.Id
            select new CognitiveContextSymbol(
                node.Id,
                node.DisplayName,
                node.NodeType,
                document.RelativePath,
                node.StartLine,
                node.EndLine);

        return symbols.ToArrayAsync(ct);
    }

    private sealed record TargetNode(
        int Id,
        string CanonicalId,
        NodeType NodeType);
}
