using Microsoft.EntityFrameworkCore;
using SharpSense.Application.DependencyGraph.Abstractions;
using SharpSense.Application.DependencyGraph.Models;
using SharpSense.Infrastructure.Persistence;
using SharpSense.Infrastructure.Storage;
using System.Data.Common;
using System.Globalization;
using System.Text.Json;

namespace SharpSense.Infrastructure.DependencyGraph;

internal sealed partial class GraphPageRepository(SharpSenseDbContext context, IRepositoryWorkspace workspace)
    : IGraphPageRepository
{
    public Task<GraphNodesPage> GetNodesPage(GraphPageRequest request, CancellationToken ct)
        => ExecutePagedQuery(request, "nodes", page => LoadNodesPage(request, page, ct), ct);

    public Task<GraphEdgesPage> GetEdgesPage(GraphPageRequest request, CancellationToken ct)
        => ExecutePagedQuery(request, "edges", page => LoadEdgesPage(request, page, ct), ct);

    private async Task<GraphNodesPage> LoadNodesPage(
        GraphPageRequest request,
        PageQueryContext page,
        CancellationToken ct)
    {
        var rootSelected = await RootSelected(page.Directories, ct);
        var hasBoundary = !rootSelected || await HasBoundaryNodes(ct);
        var (nodes, next) = page.Directories.Length > 0
            ? await ReadPagedNodes(request.PageSize, page, rootSelected, hasBoundary, ct)
            : (new List<GraphPageNode>(), null);

        int? total = request.IncludeTotal
            ? await CountNodes(page.Directories, rootSelected, hasBoundary, ct)
            : null;

        return new GraphNodesPage(page.Revision, nodes, next?.Encode(), total);
    }

    private Task<bool> HasBoundaryNodes(CancellationToken ct)
        => context.GraphNodes
            .AsNoTracking()
            .AnyAsync(
                node => node.Kind == Persistence.Records.GraphNodeKind.Http ||
                    node.Kind == Persistence.Records.GraphNodeKind.Package,
                ct);

    private async Task<(List<GraphPageNode> Nodes, GraphPageCursor? Next)> ReadPagedNodes(
        int pageSize,
        PageQueryContext page,
        bool rootSelected,
        bool hasBoundary,
        CancellationToken ct)
    {
        var nodes = new List<GraphPageNode>();
        GraphPageCursor? next = null;

        if (page.Cursor?.Phase is null or 0)
        {
            var selected = await ReadNodes(
                page.Directories,
                false,
                rootSelected,
                page.Cursor?.NodeId ?? 0,
                pageSize + 1,
                ct);
            nodes.AddRange(selected.Take(pageSize));
            if (selected.Count > pageSize)
            {
                next = new(page.Key, page.Scope, page.Revision, "nodes", NodeId: nodes[^1].Id);
            }
        }

        if (next is null && hasBoundary)
        {
            var remaining = pageSize - nodes.Count;
            var external = await ReadNodes(
                page.Directories,
                true,
                rootSelected,
                page.Cursor?.Phase == 1 ? page.Cursor.NodeId : 0,
                remaining + 1,
                ct);
            nodes.AddRange(external.Take(remaining));
            if (external.Count > remaining)
            {
                next = new(
                    page.Key,
                    page.Scope,
                    page.Revision,
                    "nodes",
                    Phase: 1,
                    NodeId: remaining == 0 ? 0 : nodes[^1].Id);
            }
        }

        return (nodes, next);
    }

    private async Task<GraphEdgesPage> LoadEdgesPage(
        GraphPageRequest request,
        PageQueryContext page,
        CancellationToken ct)
    {
        var visible = $"({GraphPageSql.SelectedCaller} OR {GraphPageSql.SelectedCallee}) AND {GraphPageSql.ValidEdges}";
        var rootSelected = await RootSelected(page.Directories, ct);
        var scopeSql = GraphPageSql.Scope;
        if (!rootSelected)
        {
            // Seek through document and edge indexes for narrow scopes; scanning the
            // complete graph to return a small folder defeats incremental loading.
            scopeSql += GraphPageSql.SelectedNodes + GraphPageSql.VisibleEdges;
            visible += " AND (e.CallerNodeId, e.CalleeNodeId, e.EdgeType) IN (SELECT * FROM VisibleEdges)";
        }

        var (edges, storedTypes) = page.Directories.Length > 0
            ? await ReadEdgeSlice(scopeSql, visible, page, request.PageSize, ct)
            : (new List<GraphPageEdge>(), new List<string>());

        var next = BuildNextEdgeCursor(edges, storedTypes, page, request.PageSize);
        int? total = request.IncludeTotal
            ? await CountVisibleEdges(scopeSql, visible, page.Directories, ct)
            : null;

        return new GraphEdgesPage(page.Revision, edges, next, total);
    }

    private async Task<(List<GraphPageEdge> Edges, List<string> StoredTypes)> ReadEdgeSlice(
        string scopeSql,
        string visible,
        PageQueryContext page,
        int pageSize,
        CancellationToken ct)
    {
        var edges = new List<GraphPageEdge>();
        var storedTypes = new List<string>();

        // SQLite's composite primary key supports seeking directly to the next edge.
        await using var command = Command(
            $"""
             {scopeSql}
             SELECT e.CallerNodeId, e.CalleeNodeId, e.EdgeType, e.Metadata,
                 CASE WHEN {GraphPageSql.SelectedCaller} AND {GraphPageSql.SelectedCallee} THEN 1 ELSE 0 END
             {GraphPageSql.EdgeJoins}
             WHERE (e.CallerNodeId, e.CalleeNodeId, e.EdgeType) > ($caller, $callee, $type)
                 AND {visible}
             ORDER BY e.CallerNodeId, e.CalleeNodeId, e.EdgeType LIMIT $limit;
             """,
            ("$directories", JsonSerializer.Serialize(page.Directories)),
            ("$caller", page.Cursor?.CallerId ?? 0),
            ("$callee", page.Cursor?.CalleeId ?? 0),
            ("$type", page.Cursor?.EdgeType ?? ""),
            ("$limit", pageSize + 1));
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var type = reader.GetString(2);
            storedTypes.Add(type);
            var reason = await reader.IsDBNullAsync(3, ct) ? null : reader.GetString(3);
            edges.Add(
                new(
                    reader.GetInt32(0),
                    reader.GetInt32(1),
                    GraphProjection.EdgeType(type),
                    reader.GetInt32(4) == 1 ? "internal" : "boundary",
                    reason));
        }

        return (edges, storedTypes);
    }

    private static string? BuildNextEdgeCursor(
        List<GraphPageEdge> edges,
        List<string> storedTypes,
        PageQueryContext page,
        int pageSize)
    {
        if (edges.Count <= pageSize)
        {
            return null;
        }

        edges.RemoveAt(edges.Count - 1);
        var last = edges[^1];

        return new GraphPageCursor(
            page.Key,
            page.Scope,
            page.Revision,
            "edges",
            CallerId: last.Source,
            CalleeId: last.Target,
            EdgeType: storedTypes[edges.Count - 1]).Encode();
    }

    private async Task<int> CountVisibleEdges(
        string scopeSql,
        string visible,
        int[] directories,
        CancellationToken ct)
        => directories.Length == 0
            ? 0
            : await Count($"{scopeSql} SELECT COUNT(*) {GraphPageSql.EdgeJoins} WHERE {visible}", directories, ct);

    private async Task<TResult> ExecutePagedQuery<TResult>(
        GraphPageRequest request,
        string kind,
        Func<PageQueryContext, Task<TResult>> execute,
        CancellationToken ct)
    {
        var directories = Validate(request);
        var key = workspace.WorkspaceId?.ToString("D") ?? workspace.DatabasePath;
        var scope = GraphPageCursor.ScopeHash(directories);
        var cursor = GraphPageCursor.Decode(request.Cursor, request.Revision, key, scope, kind);
        await context.Database.OpenConnectionAsync(ct);
        try
        {
            var revision = await ReadRevision(ct);
            CheckRevision(cursor?.Revision ?? request.Revision, revision);

            var result = await execute(new(directories, key, scope, cursor, revision));
            CheckRevision(revision, await ReadRevision(ct));

            return result;
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }

    private sealed record PageQueryContext(
        int[] Directories,
        string Key,
        string Scope,
        GraphPageCursor? Cursor,
        string Revision);

    private async Task<List<GraphPageNode>> ReadNodes(
        int[] directories,
        bool boundary,
        bool rootSelected,
        int afterId,
        int limit,
        CancellationToken ct)
    {
        var sql = NodeQuery(boundary, rootSelected, count: false);
        await using var command = Command(
            sql,
            ("$directories", JsonSerializer.Serialize(directories)),
            ("$after", afterId),
            ("$limit", limit));
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new List<GraphPageNode>();
        while (await reader.ReadAsync(ct))
        {
            var node = GraphProjection.ReadNode(reader);
            result.Add(
                new(
                    node.Id,
                    node.Label,
                    node.Type,
                    node.RelativePath,
                    node.ProjectId,
                    boundary ? "external" : "selected",
                    !boundary,
                    node.CodeNodeId));
        }

        return result;
    }

    private async Task<int> CountNodes(
        int[] directories,
        bool rootSelected,
        bool hasBoundary,
        CancellationToken ct)
    {
        if (directories.Length == 0)
        {
            return 0;
        }

        var count = await Count(NodeQuery(false, rootSelected, count: true), directories, ct);

        return hasBoundary ? count + await Count(NodeQuery(true, rootSelected, count: true), directories, ct) : count;
    }

    private static string NodeQuery(
        bool boundary,
        bool rootSelected,
        bool count)
    {
        var withBoundary = boundary && !rootSelected;
        var filter = (boundary, rootSelected) switch
        {
            (true, true) => """
                            g.Kind IN ('Http', 'Package') AND (
                              EXISTS (SELECT 1 FROM DependencyEdges e WHERE e.CalleeNodeId = g.Id AND
                                  (e.CallerNodeId IN (SELECT Id FROM CodeNodes) OR e.CallerNodeId IN (SELECT Id FROM ProjectNodes)))
                              OR EXISTS (SELECT 1 FROM DependencyEdges e WHERE e.CallerNodeId = g.Id AND
                                  (e.CalleeNodeId IN (SELECT Id FROM CodeNodes) OR e.CalleeNodeId IN (SELECT Id FROM ProjectNodes)))
                            )
                            """,
            (true, false) => "g.Id IN (SELECT Id FROM BoundaryNodes)",
            (false, true) => GraphPageSql.SelectedNode,
            (false, false) => "g.Id IN (SELECT Id FROM SelectedNodes)"
        };

        return $"""
                {GraphPageSql.Scope}{(!rootSelected ? GraphPageSql.SelectedNodes : "")}{(withBoundary ? GraphPageSql.BoundaryNodes : "")}
                SELECT {(count ? "COUNT(*)" : GraphPageSql.NodeColumns)} {GraphPageSql.NodeJoins}
                WHERE {GraphPageSql.ValidNode} AND {filter}
                {(count ? "" : "AND g.Id > $after ORDER BY g.Id LIMIT $limit")};
                """;
    }

    private async Task<bool> RootSelected(int[] directories, CancellationToken ct)
        => await context.Directories
            .AsNoTracking()
            .AnyAsync(
                directory => directory.Path == "" &&
                    EF.Parameter(directories)
                        .Contains(directory.Id),
                ct);

    private async Task<int> Count(
        string sql,
        int[] directories,
        CancellationToken ct)
    {
        await using var command = Command(sql, ("$directories", JsonSerializer.Serialize(directories)));

        return Convert.ToInt32(await command.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture);
    }

    private async Task<string> ReadRevision(CancellationToken ct)
        => await context.IndexRunState
                .AsNoTracking()
                .Select(state => state.GraphRevision)
                .SingleOrDefaultAsync(ct) ??
            "initial";

    private static void CheckRevision(string? expected, string actual)
    {
        if (expected is not null && expected != actual)
        {
            throw new GraphRevisionChangedException();
        }
    }

    private DbCommand Command(string sql, params (string Name, object Value)[] parameters)
    {
        var command = context.Database.GetDbConnection()
            .CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }

        return command;
    }

    private static int[] Validate(GraphPageRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.DirectoryIds);
        if (request.PageSize is < 1 or > 5_000 || request.DirectoryIds.Any(id => id <= 0))
        {
            throw new ArgumentException(
                "Page size must be between 1 and 5000; directory IDs must be positive.",
                nameof(request));
        }

        if (request.Revision is { Length: 0 or > 64 })
        {
            throw new ArgumentException("Graph revision is invalid.", nameof(request));
        }

        return request.DirectoryIds
            .Distinct()
            .Order()
            .ToArray();
    }
}
