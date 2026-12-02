using FluentResults;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SharpSense.Application.Memory.AttachMemory.Models;
using SharpSense.Application.Memory.DeleteMemory.Models;
using SharpSense.Application.Memory.GetMemories.Models;
using SharpSense.Application.Memory.GetMemory.Models;
using SharpSense.Application.Shared.Abstractions;
using SharpSense.Application.Shared.Diagnostics;
using SharpSense.Cli.Shared;
using SharpSense.Domain.KnowledgeGraph.Enums;
using SharpSense.Domain.KnowledgeGraph.Nodes;
using System.ComponentModel;
using Result = FluentResults.Result;

namespace SharpSense.Cli.Mcp;

internal sealed partial class SharpSenseMcpTools
{
    [McpServerTool(Name = McpToolNames.AttachMemory),
     Description(
         "Attach persistent semantic memory to a persisted code node id. Returns the created memory GUID. The intent classifies the memory so it can be filtered at retrieval time.")]
    public static async Task<CallToolResult> AttachMemory(
        ICommandHandler<AttachMemoryCommand, Result<MemoryNode>> handler,
        [Description("The persisted integer ID of the target node.")]
        int nodeId,
        [Description("The markdown-formatted memory payload to attach.")]
        string content,
        [Description("Optional tags used for filtering and classification.")]
        string[]? tags = null,
        [Description(
            "The memory's intent classification. One of: Convention, Invariant, Todo, Warning, Decision. Defaults to Convention.")]
        MemoryIntent intent = MemoryIntent.Convention,
        CancellationToken ct = default)
    {
        using var activity = SharpSenseTraceSpan.Start("mcp.tool.attach_memory");
        activity.AddTag("mcp.tool", "attach_memory");
        activity.AddTag("memory.node_id", nodeId);
        activity.AddTag("memory.intent", intent.ToString());

        try
        {
            var result = await handler.Handle(
                new AttachMemoryCommand(nodeId, content, tags, intent),
                ct);

            activity.AddTag("memory.success", result.IsSuccess);
            if (result.IsSuccess)
            {
                activity.AddTag("memory.id", result.Value.Id);
            }

            if (result.IsFailed)
            {
                return TextResult($"attach_memory failed: {GetErrorMessage(result.Errors)}", isError: true);
            }

            var staleText = result.Value.IsStale ? "true" : "false";

            return TextResult(
                $"attached memory {result.Value.Id} to node {nodeId} (intent={result.Value.Intent}, stale={staleText})",
                isError: false);
        }
        catch (Exception ex)
        {
            activity.RecordExceptionAndErrorStatus(ex);
            throw;
        }
    }

    [McpServerTool(Name = McpToolNames.DeleteMemory),
     Description("Remove a previously attached semantic memory by its persistent Guid.")]
    public static async Task<CallToolResult> DeleteMemory(
        ICommandHandler<DeleteMemoryCommand, Result> handler,
        [Description("The persistent Guid of the memory to remove.")]
        Guid memoryId,
        CancellationToken ct = default)
    {
        using var activity = SharpSenseTraceSpan.Start("mcp.tool.delete_memory");
        activity.AddTag("mcp.tool", "delete_memory");
        activity.AddTag("memory.id", memoryId);

        try
        {
            var result = await handler.Handle(new DeleteMemoryCommand(memoryId), ct);
            activity.AddTag("memory.success", result.IsSuccess);

            return TextResult(
                result.IsSuccess
                    ? $"deleted memory {memoryId}"
                    : $"delete_memory failed: {GetErrorMessage(result.Errors)}",
                isError: result.IsFailed);
        }
        catch (Exception ex)
        {
            activity.RecordExceptionAndErrorStatus(ex);
            throw;
        }
    }

    [McpServerTool(Name = McpToolNames.GetMemory, ReadOnly = true),
     Description(
         "Fetch the full markdown content of a previously attached semantic memory by its persistent Guid. Use this after context or trace surfaces a memory id and you need the full text.")]
    public static async Task<CallToolResult> GetMemory(
        IQueryHandler<GetMemoryQuery, Result<MemoryNode>> handler,
        [Description("The persistent Guid of the memory to fetch.")]
        Guid memoryId,
        CancellationToken ct = default)
    {
        using var activity = SharpSenseTraceSpan.Start("mcp.tool.get_memory");
        activity.AddTag("mcp.tool", "get_memory");
        activity.AddTag("memory.id", memoryId);

        try
        {
            var result = await handler.Handle(new GetMemoryQuery(memoryId), ct);
            if (result.IsFailed)
            {
                activity.AddTag("memory.success", false);

                return TextResult($"get_memory failed: {GetErrorMessage(result.Errors)}", isError: true);
            }

            activity.AddTag("memory.success", true);
            activity.AddTag("memory.stale", result.Value.IsStale);

            return TextResult(TokenObjectNotation.SerializeMemory(result.Value));
        }
        catch (Exception ex)
        {
            activity.RecordExceptionAndErrorStatus(ex);
            throw;
        }
    }

    [McpServerTool(Name = McpToolNames.GetMemories, ReadOnly = true),
     Description(
         "Batch-fetch the full content of multiple memories by their persistent Guids. Returns one rendered memory block per id, in a single round-trip. Use this after a multi-step trace surfaces a list of memory ids.")]
    public static async Task<CallToolResult> GetMemories(
        IQueryHandler<GetMemoriesQuery, Result<IReadOnlyDictionary<Guid, MemoryNode>>> handler,
        [Description("The persistent Guids of the memories to fetch.")]
        Guid[] memoryIds,
        CancellationToken ct = default)
    {
        using var activity = SharpSenseTraceSpan.Start("mcp.tool.get_memories");
        activity.AddTag("mcp.tool", "get_memories");
        activity.AddTag("memory.count", memoryIds?.Length ?? 0);

        try
        {
            var result = await handler.Handle(new GetMemoriesQuery(memoryIds ?? []), ct);
            if (result.IsFailed)
            {
                activity.AddTag("memory.success", false);

                return TextResult($"get_memories failed: {GetErrorMessage(result.Errors)}", isError: true);
            }

            activity.AddTag("memory.success", true);
            activity.AddTag("memory.returned", result.Value.Count);

            return TextResult(TokenObjectNotation.SerializeMemories(result.Value));
        }
        catch (Exception ex)
        {
            activity.RecordExceptionAndErrorStatus(ex);
            throw;
        }
    }
}
