using FluentResults;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SharpSense.Application.Memory.ListMemories.Models;
using SharpSense.Application.Shared.Abstractions;
using SharpSense.Application.Shared.Diagnostics;
using SharpSense.Cli.Shared;
using SharpSense.Domain.KnowledgeGraph.Enums;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;

namespace SharpSense.Cli.Mcp;

[McpServerToolType]
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal sealed class ListMemoriesMcpTool(IQueryHandler<ListMemoriesQuery, Result<ListMemoriesResult>> handler)
{
    [McpServerTool(ReadOnly = true),
     Description(
         "List persisted semantic memories across the workspace with optional intent, tag, staleness, text, and paging filters. Returns metadata and short previews; fetch full Markdown with get_memory or get_memories.")]
    public async Task<CallToolResult> list_memories(
        [Description("Optional intent filter: Convention, Invariant, Todo, Warning, or Decision.")]
        MemoryIntent[]? intents = null,
        [Description("Optional tags; all supplied tags must match.")]
        string[]? tags = null,
        [Description("When true, returns only memories whose target node hash has changed.")]
        bool staleOnly = false,
        [Description("Optional case-insensitive text matched against content, target symbol, path, and tags.")]
        string? searchText = null,
        [Description("Maximum number of memories to return (1-200). Defaults to 50.")]
        int limit = 50,
        [Description("Number of matching memories to skip for pagination. Defaults to 0.")]
        int offset = 0,
        CancellationToken ct = default)
    {
        using var activity = SharpSenseTraceSpan.Start("mcp.tool.list_memories");
        activity.AddTag("mcp.tool", "list_memories");
        activity.AddTag("memory.stale_only", staleOnly);

        try
        {
            var result = await handler.Handle(
                new ListMemoriesQuery(intents, tags, staleOnly, searchText, limit, offset),
                ct);
            if (result.IsFailed)
            {
                activity.SetError();

                return SharpSenseMcpTools.TextResult(
                    $"list_memories failed: {SharpSenseMcpTools.GetErrorMessage(result.Errors)}",
                    isError: true);
            }

            activity.AddTag("memory.returned", result.Value.Items.Length);
            activity.AddTag("memory.total", result.Value.TotalCount);
            activity.AddTag("memory.stale_count", result.Value.StaleCount);

            return SharpSenseMcpTools.TextResult(TokenObjectNotation.SerializeMemoryList(result.Value));
        }
        catch (Exception ex)
        {
            activity.RecordExceptionAndErrorStatus(ex);
            throw;
        }
    }
}
