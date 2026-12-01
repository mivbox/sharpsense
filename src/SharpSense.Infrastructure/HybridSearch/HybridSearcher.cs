using FluentResults;
using Microsoft.EntityFrameworkCore;
using SharpSense.Application.HybridSearch.Abstractions;
using SharpSense.Application.HybridSearch.HybridSearch.Models;
using SharpSense.Application.HybridSearch.Models;
using SharpSense.Application.Shared.Abstractions;
using SharpSense.Application.Shared.Errors;
using SharpSense.Domain.KnowledgeGraph.Enums;
using SharpSense.Infrastructure.Persistence;
using SharpSense.Infrastructure.Persistence.Records;
using SharpSense.Infrastructure.Shared;
using System.Data;
using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;

namespace SharpSense.Infrastructure.HybridSearch;

/// <summary>
/// Runs the persisted hybrid-search pipeline against <c>CodeNodes</c>. A single SQLite CTE ranks candidates using
/// Reciprocal Rank Fusion of BM25 keyword scores (FTS5 over <c>CodeNodeSearch</c>) and vector cosine distance
/// (sqlite-vec over <c>CodeNodes.VectorEmbedding</c>). When <c>IncludeMemories</c> is set, the keyword match
/// query and query vector are also evaluated against the <c>MemoryNodes</c> table — joined to the owning
/// <c>CodeNodes</c> row — so memory-tagged content can promote its target node. Project/NodeType filters and
/// the optional tag filter push into the CTEs so ranking only happens over the relevant subset.
/// </summary>
internal sealed class HybridSearcher(
    IDbContextFactory<SharpSenseDbContext> dbContextFactory,
    IEmbeddingGenerator embeddingsService,
    IKeywordCandidateProvider keywordProvider)
    : IHybridSearcher
{
    private const int CandidateLimitMultiplier = 20;
    private const int MinimumCandidateLimit = 50;
    private const int MaximumCandidateLimit = 250;
    private const int RrfConstant = 60;

    public async Task<Result<HybridSearchResult>> Search(HybridSearchQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (string.IsNullOrWhiteSpace(query.SearchText))
        {
            return Result.Fail<HybridSearchResult>(
                new ServiceError(
                    ServiceErrorCode.InvalidArgument,
                    "A search query is required."));
        }

        if (query.Limit <= 0)
        {
            return new HybridSearchResult(query.SearchText, []);
        }

        await using var context = await dbContextFactory.CreateDbContextAsync(ct);
        var candidateLimit = GetCandidateLimit(query.Limit);

        int[] projectNodeIds = [];
        if (!string.IsNullOrWhiteSpace(query.ProjectId))
        {
            projectNodeIds = await ResolveProjectNodeIds(context, query.ProjectId.Trim(), ct);
            if (projectNodeIds.Length == 0)
            {
                return new HybridSearchResult(query.SearchText, []);
            }
        }

        var matchQuery = await keywordProvider.GetMatchQuery(query, ct);
        if (string.IsNullOrWhiteSpace(matchQuery))
        {
            return new HybridSearchResult(query.SearchText, []);
        }

        var embedding = await embeddingsService.Generate(query.SearchText, ct)
            .ConfigureAwait(false);
        var queryVector = embedding.Vector;

        var rankedIds = await ExecuteHybridRanking(
            context,
            matchQuery,
            query.SearchText,
            queryVector,
            projectNodeIds,
            query.IncludedNodeTypes ?? [],
            query.TagFilters,
            query.IncludeMemories,
            candidateLimit,
            query.Limit,
            ct);

        if (rankedIds.Length == 0)
        {
            return new HybridSearchResult(query.SearchText, []);
        }

        var codeNodesQuery = context.CodeNodes.AsNoTracking();
        var projectedQuery = CodeNodeNavigationQueries.ProjectCodeNodes(context, codeNodesQuery);
        var projectedById = await projectedQuery
            .Where(codeNode => rankedIds.Contains(codeNode.Id))
            .ToDictionaryAsync(static codeNode => codeNode.Id, ct);

        var orderedNodes = rankedIds
            .Where(projectedById.ContainsKey)
            .Select(id => projectedById[id])
            .ToArray();

        return new HybridSearchResult(
            query.SearchText,
            HybridSearchMapper.ToSearchHit(orderedNodes));
    }

    private static async Task<int[]> ResolveProjectNodeIds(
        SharpSenseDbContext context,
        string projectFilter,
        CancellationToken ct)
    {
        var byCanonicalId = await context.GraphNodes
            .AsNoTracking()
            .Where(graphNode => graphNode.Kind == GraphNodeKind.Project && graphNode.CanonicalId == projectFilter)
            .Select(static graphNode => graphNode.Id)
            .ToArrayAsync(ct);
        if (byCanonicalId.Length > 0)
        {
            return byCanonicalId;
        }

        var normalizedName = projectFilter.ToLowerInvariant();
        var byName = await context.ProjectNodes
            .AsNoTracking()
            .Where(project => project.Name.ToLower() == normalizedName)
            .Select(static project => project.Id)
            .ToArrayAsync(ct);
        if (byName.Length > 0)
        {
            return byName;
        }

        var projectsWithPaths = await (
                from project in context.ProjectNodes.AsNoTracking()
                join document in context.Documents.AsNoTracking() on project.ProjectDocumentId equals document.Id
                select new
                {
                    project.Id,
                    document.RelativePath
                })
            .ToArrayAsync(ct);

        return projectsWithPaths
            .Where(project =>
            {
                var normalizedPath = project.RelativePath.Replace('\\', '/');
                var directory = Path.GetDirectoryName(normalizedPath)?.Replace('\\', '/');
                var directoryName = string.IsNullOrWhiteSpace(directory)
                    ? null
                    : Path.GetFileName(directory.TrimEnd('/'));

                return string.Equals(directoryName, projectFilter, StringComparison.OrdinalIgnoreCase);
            })
            .Select(static project => project.Id)
            .ToArray();
    }

    private static async Task<int[]> ExecuteHybridRanking(
        SharpSenseDbContext context,
        string matchQuery,
        string searchText,
        float[] queryVector,
        IReadOnlyCollection<int> projectNodeIds,
        IReadOnlyCollection<NodeType> includedNodeTypes,
        string[]? tagFilters,
        bool includeMemories,
        int candidateLimit,
        int resultLimit,
        CancellationToken ct)
    {
        var connection = context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await context.Database.OpenConnectionAsync(ct);
        }

        await using var command = connection.CreateCommand();
        command.CommandText = BuildRrfQuery(tagFilters, includeMemories);

        AddParameter(command, "@matchQuery", matchQuery);
        AddParameter(command, "@queryVector", ConvertToBytes(queryVector));
        AddParameter(command, "@projectNodeIds", SerializeProjectNodeIds(projectNodeIds));
        AddParameter(command, "@projectNodeIdCount", projectNodeIds.Count);
        AddParameter(command, "@nodeTypes", SerializeNodeTypes(includedNodeTypes));
        AddParameter(command, "@nodeTypeCount", includedNodeTypes.Count);
        AddParameter(command, "@candidateLimit", candidateLimit);
        AddParameter(command, "@resultLimit", resultLimit);
        AddParameter(command, "@rrf", RrfConstant);
        AddParameter(
            command,
            "@memorySearchText",
            searchText.Trim()
                .Trim('"')
                .ToLowerInvariant());

        MemorySearchSql.AddTagFilterParameters(command, tagFilters);

        var rankedIds = new List<int>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)
                   .ConfigureAwait(false))
        {
            if (!reader.IsDBNull(0))
            {
                rankedIds.Add(Convert.ToInt32(reader.GetValue(0), CultureInfo.InvariantCulture));
            }
        }

        return rankedIds.ToArray();
    }

    private static string BuildRrfQuery(string[]? tagFilters, bool includeMemories)
    {
        var memoryTagFilterClause = includeMemories
            ? MemorySearchSql.BuildTagFilterClause(tagFilters, "m.TagsJson")
            : string.Empty;

        var memoryCtes = includeMemories
            ? $$"""

                ,
                memory_bm25 AS (
                    SELECT c.Id AS Id, ROW_NUMBER() OVER (ORDER BY memory_hits.score DESC) AS rank
                    FROM (
                        SELECT m.TargetCodeNodeId AS node_id,
                               (CASE WHEN instr(lower(m.Content), @memorySearchText) > 0 THEN 12 ELSE 0 END
                                + CASE WHEN instr(lower(owner.FullyQualifiedName), @memorySearchText) > 0 THEN 8 ELSE 0 END
                                + CASE WHEN EXISTS (SELECT 1 FROM json_each(m.TagsJson) AS tag WHERE instr(lower(CAST(tag.value AS TEXT)), @memorySearchText) > 0) THEN 10 ELSE 0 END
                               ) AS score
                        FROM MemoryNodes m
                        INNER JOIN CodeNodes owner ON owner.Id = m.TargetCodeNodeId
                        WHERE (instr(lower(m.Content), @memorySearchText) > 0
                               OR instr(lower(owner.FullyQualifiedName), @memorySearchText) > 0
                               OR EXISTS (SELECT 1 FROM json_each(m.TagsJson) AS tag WHERE instr(lower(CAST(tag.value AS TEXT)), @memorySearchText) > 0)){{memoryTagFilterClause}}
                    ) memory_hits
                    INNER JOIN CodeNodes c ON c.Id = memory_hits.node_id
                    WHERE (@projectNodeIdCount = 0 OR c.ProjectNodeId IN (SELECT value FROM json_each(@projectNodeIds)))
                      AND (@nodeTypeCount = 0 OR c.NodeType IN (SELECT value FROM json_each(@nodeTypes)))
                    ORDER BY memory_hits.score DESC
                    LIMIT @candidateLimit
                ),
                memory_vec AS (
                    SELECT c.Id AS Id, ROW_NUMBER() OVER (ORDER BY vec_distance_cosine(m.VectorEmbedding, vec_f32(@queryVector)) ASC) AS rank
                    FROM MemoryNodes m
                    INNER JOIN CodeNodes c ON c.Id = m.TargetCodeNodeId
                    WHERE m.VectorEmbedding IS NOT NULL{{memoryTagFilterClause}}
                      AND (@projectNodeIdCount = 0 OR c.ProjectNodeId IN (SELECT value FROM json_each(@projectNodeIds)))
                      AND (@nodeTypeCount = 0 OR c.NodeType IN (SELECT value FROM json_each(@nodeTypes)))
                    ORDER BY vec_distance_cosine(m.VectorEmbedding, vec_f32(@queryVector)) ASC
                    LIMIT @candidateLimit
                )
                """
            : string.Empty;

        var rankedSourcesUnion = includeMemories
            ? """
                SELECT 'code_bm25' AS src, Id, rank FROM code_bm25
                UNION ALL
                SELECT 'code_vec', Id, rank FROM code_vec
                UNION ALL
                SELECT 'memory_bm25', Id, rank FROM memory_bm25
                UNION ALL
                SELECT 'memory_vec', Id, rank FROM memory_vec
              """
            : """
                SELECT 'code_bm25' AS src, Id, rank FROM code_bm25
                UNION ALL
                SELECT 'code_vec', Id, rank FROM code_vec
              """;

        return
            $$"""
              WITH code_bm25 AS (
                  SELECT CAST(c.Id AS INTEGER) AS Id, ROW_NUMBER() OVER (ORDER BY bm25(CodeNodeSearch) ASC) AS rank
                  FROM CodeNodeSearch
                  INNER JOIN CodeNodes c ON c.Id = CodeNodeSearch.Id
                  WHERE CodeNodeSearch MATCH @matchQuery
                    AND (@projectNodeIdCount = 0 OR c.ProjectNodeId IN (SELECT value FROM json_each(@projectNodeIds)))
                    AND (@nodeTypeCount = 0 OR c.NodeType IN (SELECT value FROM json_each(@nodeTypes)))
                  ORDER BY bm25(CodeNodeSearch) ASC
                  LIMIT @candidateLimit
              ),
              code_vec AS (
                  SELECT c.Id AS Id, ROW_NUMBER() OVER (ORDER BY vec_distance_cosine(c.VectorEmbedding, vec_f32(@queryVector)) ASC) AS rank
                  FROM CodeNodes c
                  WHERE c.VectorEmbedding IS NOT NULL
                    AND (@projectNodeIdCount = 0 OR c.ProjectNodeId IN (SELECT value FROM json_each(@projectNodeIds)))
                    AND (@nodeTypeCount = 0 OR c.NodeType IN (SELECT value FROM json_each(@nodeTypes)))
                  ORDER BY vec_distance_cosine(c.VectorEmbedding, vec_f32(@queryVector)) ASC
                  LIMIT @candidateLimit
              ){{memoryCtes}},
              ranked_sources AS (
              {{rankedSourcesUnion}}
              )
              SELECT Id
              FROM ranked_sources
              GROUP BY Id
              ORDER BY SUM(1.0 / (@rrf + rank)) DESC
              LIMIT @resultLimit;
              """;
    }

    private static void AddParameter(
        DbCommand command,
        string name,
        object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private static string SerializeProjectNodeIds(IReadOnlyCollection<int> projectNodeIds)
        => projectNodeIds.Count == 0
            ? "[]"
            : "[" +
            string.Join(
                ",",
                projectNodeIds.Select(static id => id.ToString(CultureInfo.InvariantCulture))) +
            "]";

    private static string SerializeNodeTypes(IReadOnlyCollection<NodeType> nodeTypes)
        => nodeTypes.Count == 0
            ? "[]"
            : "[" +
            string.Join(
                ",",
                nodeTypes.Select(static nodeType => $"\"{nodeType}\"")) +
            "]";

    private static byte[] ConvertToBytes(float[] vector)
    {
        var bytes = new byte[vector.Length * sizeof(float)];
        Buffer.BlockCopy(vector, 0, bytes, 0, bytes.Length);

        return bytes;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetCandidateLimit(int limit)
        => Math.Clamp(limit * CandidateLimitMultiplier, MinimumCandidateLimit, MaximumCandidateLimit);
}
