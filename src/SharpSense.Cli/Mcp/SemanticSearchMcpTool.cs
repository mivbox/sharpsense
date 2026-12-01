using FluentResults;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SharpSense.Application.HybridSearch.HybridSearch.Models;
using SharpSense.Application.HybridSearch.Models;
using SharpSense.Application.Shared.Abstractions;
using SharpSense.Application.Shared.Diagnostics;
using SharpSense.Cli.Shared;
using SharpSense.Domain.KnowledgeGraph.Enums;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;

namespace SharpSense.Cli.Mcp;

[McpServerToolType]
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal sealed class SemanticSearchMcpTool(IQueryHandler<HybridSearchQuery, Result<HybridSearchResult>> searchHandler)
{
    [McpServerTool(ReadOnly = true),
     Description(
         "Find code implementing a behavior or concept when its symbol name or file location is unknown. Use for discovery during debugging, feature work, refactoring, and review. Returns source locations and node IDs for inspection. Use ordinary text search for exact strings and exhaustive occurrence checks.")]
    public async Task<CallToolResult> semantic_search(
        [Description(
            "A concise behavior, concept, or distinctive symbol to locate. Plain text only; FTS operators and column selectors are not supported.")]
        string query,
        [Description("Maximum number of hits to return (1-50). Defaults to 10.")]
        int limit = 10,
        [Description("Optional project name or canonical project ID to scope results.")]
        string? project = null,
        [Description(
            "Optional node types to include (Class, Interface, Method, Property, Field, Document, Component).")]
        NodeType[]? nodeTypes = null,
        [Description("When true, persisted memory content and tags also contribute to ranking.")]
        bool includeMemories = false,
        [Description("Optional memory tag filters applied when includeMemories is true.")]
        string[]? tags = null,
        CancellationToken ct = default)
    {
        using var activity = SharpSenseTraceSpan.Start("mcp.tool.semantic_search");
        activity.AddTag("mcp.tool", "semantic_search");
        activity.AddTag("search.query", query);

        try
        {
            var normalizedLimit = Math.Clamp(limit, 1, 50);
            var result = await searchHandler.Handle(
                new HybridSearchQuery(
                    query,
                    normalizedLimit,
                    project,
                    nodeTypes,
                    includeMemories,
                    tags),
                ct);

            if (result.IsFailed)
            {
                activity.SetError();

                return SharpSenseMcpTools.TextResult(
                    $"semantic_search failed: {SharpSenseMcpTools.GetErrorMessage(result.Errors)}",
                    isError: true);
            }

            activity.AddTag("search.result.count", result.Value.Hits.Length);

            return SharpSenseMcpTools.TextResult(TokenObjectNotation.SerializeSemanticSearch(result.Value.Hits));
        }
        catch (Exception ex)
        {
            activity.RecordExceptionAndErrorStatus(ex);
            throw;
        }
    }
}
