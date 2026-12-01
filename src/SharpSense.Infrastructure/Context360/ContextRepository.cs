using Microsoft.EntityFrameworkCore;
using SharpSense.Application.Context360.Abstractions;
using SharpSense.Application.Context360.Models;
using SharpSense.Domain.KnowledgeGraph.Enums;
using SharpSense.Infrastructure.Persistence;
using SharpSense.Infrastructure.Persistence.Records;

namespace SharpSense.Infrastructure.Context360;

internal sealed class ContextRepository(IDbContextFactory<SharpSenseDbContext> dbContextFactory)
    : IContextRepository
{
    private static readonly ContextSection[] _allSections = Enum.GetValues<ContextSection>();

    public async Task<Context360Result?> GetNodeContext(
        int nodeId,
        int maxRelated,
        IReadOnlyCollection<ContextSection>? includedSections,
        CancellationToken ct)
    {
        if (nodeId <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(nodeId), nodeId, "NodeId must be greater than zero.");
        }

        if (maxRelated <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(maxRelated),
                maxRelated,
                "maxRelated must be greater than zero.");
        }

        var activeSections = includedSections is { Count: > 0 }
            ? includedSections
                .Distinct()
                .OrderBy(static section => section)
                .ToArray()
            : _allSections;
        var sectionSet = activeSections.ToHashSet();

        await using var context = await dbContextFactory.CreateDbContextAsync(ct);
        var targetNode = await LoadTargetNode(context, nodeId, ct);
        if (targetNode is null)
        {
            return null;
        }

        var sectionContext = new SectionLoadContext(context, sectionSet, maxRelated, ct);
        var callers = await LoadSection(
            sectionContext,
            ContextSection.Callers,
            edge =>
                edge.CalleeNodeId == nodeId &&
                edge.EdgeType != EdgeType.Implements &&
                edge.EdgeType != EdgeType.ParentOf,
            selectCaller: true);
        var implementers = await LoadSection(
            sectionContext,
            ContextSection.Implementers,
            edge => edge.CalleeNodeId == nodeId && edge.EdgeType == EdgeType.Implements,
            selectCaller: true);
        var callees = await LoadSection(
            sectionContext,
            ContextSection.Callees,
            edge =>
                edge.CallerNodeId == nodeId &&
                edge.EdgeType != EdgeType.Implements &&
                edge.EdgeType != EdgeType.ParentOf,
            selectCaller: false);
        var inherits = await LoadSection(
            sectionContext,
            ContextSection.Inherits,
            edge => edge.CallerNodeId == nodeId && edge.EdgeType == EdgeType.Implements,
            selectCaller: false);
        var parents = await LoadSection(
            sectionContext,
            ContextSection.Parents,
            edge => edge.CalleeNodeId == nodeId && edge.EdgeType == EdgeType.ParentOf,
            selectCaller: true,
            structural: true);
        var children = await LoadSection(
            sectionContext,
            ContextSection.Children,
            edge => edge.CallerNodeId == nodeId && edge.EdgeType == EdgeType.ParentOf,
            selectCaller: false,
            structural: true);

        return new Context360Result(
            targetNode,
            callers.Items,
            implementers.Items,
            callees.Items,
            inherits.Items,
            parents.Items,
            children.Items,
            new Context360Totals(
                callers.Total,
                implementers.Total,
                callees.Total,
                inherits.Total,
                parents.Total,
                children.Total),
            activeSections);
    }

    private static Task<Context360Node?> LoadTargetNode(
        SharpSenseDbContext context,
        int nodeId,
        CancellationToken ct)
    {
        var query =
            from codeNode in context.CodeNodes.AsNoTracking()
            join document in context.Documents.AsNoTracking() on codeNode.DocumentId equals document.Id
            where codeNode.Id == nodeId
            select new Context360Node(
                codeNode.Id,
                codeNode.DisplayName,
                codeNode.NodeType,
                document.RelativePath,
                codeNode.StartLine,
                codeNode.EndLine);

        return query.FirstOrDefaultAsync(ct);
    }

    private static Task<RelatedBucket> LoadSection(
        SectionLoadContext loadContext,
        ContextSection section,
        System.Linq.Expressions.Expression<Func<DependencyEdgeRecord, bool>> predicate,
        bool selectCaller,
        bool structural = false)
    {
        if (!loadContext.SectionSet.Contains(section))
        {
            return Task.FromResult(RelatedBucket.Empty);
        }

        var edges = loadContext.Context.DependencyEdges
            .AsNoTracking()
            .Where(predicate);

        return structural
            ? GetStructuralRelatedBucket(
                loadContext.Context,
                edges,
                selectCaller,
                loadContext.MaxRelated,
                loadContext.CancellationToken)
            : GetRelatedBucket(
                loadContext.Context,
                edges,
                selectCaller,
                loadContext.MaxRelated,
                loadContext.CancellationToken);
    }

    private sealed record SectionLoadContext(
        SharpSenseDbContext Context,
        HashSet<ContextSection> SectionSet,
        int MaxRelated,
        CancellationToken CancellationToken);

    private static async Task<RelatedBucket> GetRelatedBucket(
        SharpSenseDbContext context,
        IQueryable<DependencyEdgeRecord> edgeQuery,
        bool selectCaller,
        int maxRelated,
        CancellationToken ct)
    {
        var relatedNodeIds = (selectCaller
                ? edgeQuery.Select(static edge => edge.CallerNodeId)
                : edgeQuery.Select(static edge => edge.CalleeNodeId))
            .Distinct();
        var matchingNodes = context.CodeNodes
            .AsNoTracking()
            .Where(codeNode => relatedNodeIds.Contains(codeNode.Id));

        var orderedRows = QueryRelatedCodeNodes(context, matchingNodes);

        return await ReadRelatedBucket(orderedRows, matchingNodes.CountAsync, maxRelated, ct);
    }

    private static IQueryable<RelatedNodeRow> QueryRelatedCodeNodes(
        SharpSenseDbContext context,
        IQueryable<CodeNodeRecord> matchingNodes)
    {
        var query =
            from codeNode in matchingNodes
            join document in context.Documents.AsNoTracking() on codeNode.DocumentId equals document.Id
            orderby codeNode.FullyQualifiedName, codeNode.Id
            select new RelatedNodeRow
            {
                Id = codeNode.Id,
                NodeType = codeNode.NodeType,
                Name = codeNode.DisplayName,
                CodeNodeId = codeNode.Id,
                RelativeFilePath = document.RelativePath,
                StartLine = codeNode.StartLine
            };

        return query;
    }

    private static async Task<RelatedBucket> GetStructuralRelatedBucket(
        SharpSenseDbContext context,
        IQueryable<DependencyEdgeRecord> edgeQuery,
        bool selectCaller,
        int maxRelated,
        CancellationToken ct)
    {
        var combined = QueryStructuralRelatedNodes(context, edgeQuery, selectCaller);
        var orderedRows = combined
            .OrderBy(static node => node.Name)
            .ThenBy(static node => node.Id);

        return await ReadRelatedBucket(orderedRows, combined.CountAsync, maxRelated, ct);
    }

    private static async Task<RelatedBucket> ReadRelatedBucket(
        IQueryable<RelatedNodeRow> orderedRows,
        Func<CancellationToken, Task<int>> countTotal,
        int maxRelated,
        CancellationToken ct)
    {
        var probe = await orderedRows
            .Take(maxRelated + 1)
            .ToArrayAsync(ct);
        var items = probe
            .Select(static row => new Context360RelatedNode(
                row.Id,
                FormatDisplayName(row.NodeType, row.Name),
                row.CodeNodeId,
                row.RelativeFilePath,
                row.StartLine))
            .ToArray();

        if (items.Length <= maxRelated)
        {
            return new RelatedBucket(items, items.Length);
        }

        var total = await countTotal(ct);

        return new RelatedBucket(items[..maxRelated], total);
    }

    private static IQueryable<RelatedNodeRow> QueryStructuralRelatedNodes(
        SharpSenseDbContext context,
        IQueryable<DependencyEdgeRecord> edgeQuery,
        bool selectCaller)
    {
        var relatedNodeIds = (selectCaller
                ? edgeQuery.Select(static edge => edge.CallerNodeId)
                : edgeQuery.Select(static edge => edge.CalleeNodeId))
            .Distinct();

        var codeNodes =
            from codeNode in context.CodeNodes.AsNoTracking()
            join document in context.Documents.AsNoTracking() on codeNode.DocumentId equals document.Id
            where relatedNodeIds.Contains(codeNode.Id)
            select new RelatedNodeRow
            {
                Id = codeNode.Id,
                NodeType = codeNode.NodeType,
                Name = codeNode.DisplayName,
                CodeNodeId = codeNode.Id,
                RelativeFilePath = document.RelativePath,
                StartLine = codeNode.StartLine
            };
        var projectNodes = context.ProjectNodes
            .AsNoTracking()
            .Where(projectNode => relatedNodeIds.Contains(projectNode.Id))
            .Select(static projectNode => new RelatedNodeRow
            {
                Id = projectNode.Id,
                NodeType = null,
                Name = projectNode.Name,
                CodeNodeId = null,
                RelativeFilePath = null,
                StartLine = null
            });

        return codeNodes.Concat(projectNodes);
    }

    private static string FormatDisplayName(NodeType? nodeType, string displayName)
    {
        if (nodeType != NodeType.Method)
        {
            return displayName;
        }

        var parameterStart = displayName.IndexOf('(', StringComparison.Ordinal);

        return parameterStart >= 0 ? displayName[..parameterStart] : displayName;
    }

    private sealed class RelatedNodeRow
    {
        public int Id { get; init; }
        public NodeType? NodeType { get; init; }
        public string Name { get; init; } = string.Empty;
        public int? CodeNodeId { get; init; }
        public string? RelativeFilePath { get; init; }
        public int? StartLine { get; init; }
    }

    private readonly record struct RelatedBucket(Context360RelatedNode[] Items, int Total)
    {
        public static RelatedBucket Empty { get; } = new([], 0);
    }
}
