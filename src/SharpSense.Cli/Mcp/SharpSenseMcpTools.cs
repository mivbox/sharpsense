using FluentResults;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SharpSense.Application.CommandExecution.ExecuteProcess.Models;
using SharpSense.Application.CommandExecution.Models;
using SharpSense.Application.Context360.GetNodeContext.Models;
using SharpSense.Application.Context360.Models;
using SharpSense.Application.GraphStats.GetGraphStats.Models;
using SharpSense.Application.GraphStats.Models;
using SharpSense.Application.Inheritors.GetInheritors.Models;
using SharpSense.Application.Memory.GetNodeMemories.Models;
using SharpSense.Application.Shared.Abstractions;
using SharpSense.Application.Shared.Diagnostics;
using SharpSense.Application.Shared.Models;
using SharpSense.Application.Trace.Abstractions;
using SharpSense.Cli.Shared;
using SharpSense.Domain.KnowledgeGraph.Enums;
using SharpSense.Domain.KnowledgeGraph.Nodes;
using System.ComponentModel;
using System.Globalization;

namespace SharpSense.Cli.Mcp;

[McpServerToolType]
internal sealed partial class SharpSenseMcpTools
{
    private SharpSenseMcpTools()
    {
    }

    [McpServerTool(Name = McpToolNames.GraphStats, ReadOnly = true),
     Description(
         "Read workspace graph statistics, language and embedding coverage, the last successful index, indexing phase timings, and actionable diagnostics. Does not modify the graph. No node ID is required.")]
    public static async Task<GraphStatsSnapshot> GraphStats(
        IQueryHandler<GetGraphStatsQuery, GraphStatsSnapshot> handler,
        CancellationToken ct = default)
    {
        using var activity = SharpSenseTraceSpan.Start("mcp.tool.graph_stats");
        activity.AddTag("mcp.tool", "graph_stats");

        try
        {
            return await handler.Handle(new GetGraphStatsQuery(), ct);
        }
        catch (Exception exception)
        {
            activity.RecordExceptionAndErrorStatus(exception);
            throw;
        }
    }

    [McpServerTool(Name = McpToolNames.CtxExecute),
     Description(
         "Run an authorized build, test, or diagnostic command expected to produce large output and return bounded matching excerpts. Use semantic_search to discover code and ordinary source tools for small file reads.")]
    public static async Task<CallToolResult> CtxExecute(
        ICommandHandler<ExecuteProcessCommand, Result<CommandExecutionResult>> handler,
        [Description(
            "Executable followed by arguments. No implicit shell is used. Quote individual arguments containing spaces; pipelines, redirection, and chaining require an explicit shell.")]
        string command,
        [Description(
            "Optional FTS expression selecting relevant output lines, for example error OR warning OR failed. This is not a natural-language instruction. Missing or unmatched queries return a compact summary.")]
        string? query = null,
        CancellationToken ct = default)
    {
        using var activity = SharpSenseTraceSpan.Start("mcp.tool.ctx_execute");
        activity.AddTag("mcp.tool", "ctx_execute");
        activity.AddTag("execution.command", command);

        try
        {
            var result = await handler.Handle(new ExecuteProcessCommand(command, query), ct);

            if (result.IsFailed)
            {
                activity.AddTag("execution.success", false);

                return TextResult(
                    TokenObjectNotation.SerializeCommandExecutionFailure(
                        command,
                        GetErrorMessage(result.Errors)),
                    isError: true);
            }

            activity.AddTag("execution.success", result.Value.Success);
            activity.AddTag("execution.exit_code", result.Value.ExitCode);
            activity.AddTag("execution.matched_line_count", result.Value.MatchedLineCount);
            activity.AddTag("execution.block_count", result.Value.BlockCount);
            activity.AddTag("execution.truncated", result.Value.Truncated);

            return TextResult(TokenObjectNotation.SerializeCommandExecutionResult(result.Value));
        }
        catch (Exception ex)
        {
            activity.RecordExceptionAndErrorStatus(ex);
            throw;
        }
    }

    [McpServerTool(Name = McpToolNames.Context, ReadOnly = true)]
    [Description(
        "Gets an instant 360-degree architectural snapshot of a node. Returns immediate callers, callees, and inheritance hierarchy for a persisted node ID, reporting totals when a bucket is truncated. Use sections to narrow output.")]
    public static async Task<CallToolResult> Context(
        IQueryHandler<GetNodeContextQuery, Result<Context360Result>> handler,
        IQueryHandler<GetNodeMemoriesQuery, Result<MemoryNode[]>> memoryHandler,
        [Description("The persisted integer ID of the target node.")]
        int nodeId,
        [Description(
            "Optional edge-category mask: None, Structural, Semantic or All. Defaults to Structural; use All to include memory metadata.")]
        EdgeCategory edgeCategories = EdgeCategory.Structural,
        [Description("Maximum related nodes per section (1-50). Defaults to 10.")]
        int limit = 10,
        [Description(
            "Optional subset of sections to return: Callers, Implementers, Callees, Inherits, Parents, Children. Omit for all sections.")]
        ContextSection[]? sections = null,
        CancellationToken ct = default)
    {
        using var activity = SharpSenseTraceSpan.Start("mcp.tool.context");
        activity.AddTag("mcp.tool", "context");
        activity.AddTag("context.node_id", nodeId);
        activity.AddTag("context.edge_categories", edgeCategories);

        try
        {
            var normalizedLimit = Math.Clamp(limit, 1, 50);
            var result = await handler.Handle(
                new GetNodeContextQuery(
                    nodeId,
                    normalizedLimit,
                    sections),
                ct);
            if (result.IsFailed)
            {
                activity.SetError();

                return TextResult($"context failed: {GetErrorMessage(result.Errors)}", isError: true);
            }

            var nodeContext = result.Value;
            MemoryNode[] semanticContext = [];
            if (edgeCategories.HasFlag(EdgeCategory.Semantic))
            {
                var memoriesResult = await memoryHandler.Handle(new GetNodeMemoriesQuery(nodeId), ct);
                if (memoriesResult.IsSuccess)
                {
                    semanticContext = memoriesResult.Value;
                }
            }

            activity.AddTag("context.callers.count", nodeContext.Callers.Length);
            activity.AddTag("context.callees.count", nodeContext.Callees.Length);
            activity.AddTag("context.implementers.count", nodeContext.Implementers.Length);
            activity.AddTag("context.inherits.count", nodeContext.Inherits.Length);
            activity.AddTag("context.semantic.count", semanticContext.Length);

            return TextResult(TokenObjectNotation.SerializeContext360(nodeContext, semanticContext));
        }
        catch (Exception ex)
        {
            activity.RecordExceptionAndErrorStatus(ex);
            throw;
        }
    }

    [McpServerTool(Name = McpToolNames.GetInheritors, ReadOnly = true),
     Description("Find direct derived classes or interface implementers for a persisted node ID.")]
    public static async Task<CallToolResult> GetInheritors(
        IQueryHandler<GetInheritorsQuery, CodeNodeResult[]> inheritorsHandler,
        ITraceNavigator traceNavigator,
        [Description("The integer ID of the target base class, abstract class, or interface.")]
        int nodeId,
        CancellationToken ct = default)
    {
        using var activity = SharpSenseTraceSpan.Start("mcp.tool.get_inheritors");
        activity.AddTag("mcp.tool", "get_inheritors");
        activity.AddTag("inheritors.node_id", nodeId);

        try
        {
            if (nodeId <= 0)
            {
                activity.SetError();

                return TextResult("get_inheritors failed: NodeId must be greater than zero.", isError: true);
            }

            var rootNode = await traceNavigator.GetRootNode(nodeId.ToString(CultureInfo.InvariantCulture), ct);
            if (rootNode is null)
            {
                activity.SetError();

                return TextResult($"get_inheritors failed: No persisted node exists for id {nodeId}.", isError: true);
            }

            var result = await inheritorsHandler.Handle(
                new GetInheritorsQuery(nodeId),
                ct);

            activity.AddTag("inheritors.result.count", result.Length);

            return TextResult(ToonOutputFormatter.Format(result));
        }
        catch (Exception ex)
        {
            activity.RecordExceptionAndErrorStatus(ex);
            throw;
        }
    }

    internal static CallToolResult TextResult(string text, bool isError = false)
        => new()
        {
            IsError = isError,
            Content = [new TextContentBlock { Text = text }]
        };

    internal static string GetErrorMessage(IEnumerable<IError> errors)
        => string.Join("; ", errors.Select(static error => error.Message));
}
