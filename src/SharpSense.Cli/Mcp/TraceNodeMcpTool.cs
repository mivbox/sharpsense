using FluentResults;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SharpSense.Application.Memory.Abstractions;
using SharpSense.Application.Shared.Abstractions;
using SharpSense.Application.Shared.Diagnostics;
using SharpSense.Application.Shared.Models;
using SharpSense.Application.Trace.GetTraceGraph.Models;
using SharpSense.Application.Trace.Models;
using SharpSense.Cli.Shared;
using SharpSense.Domain.KnowledgeGraph.Enums;
using SharpSense.Domain.KnowledgeGraph.Nodes;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;

namespace SharpSense.Cli.Mcp;

[McpServerToolType]
[SuppressMessage("ReSharper", "InconsistentNaming")]
internal sealed class TraceNodeMcpTool(
    IQueryHandler<GetTraceGraphQuery, Result<TraceGraphResult>> traceGraphHandler,
    IMemoryRepository memoryRepository)
{
    [McpServerTool(ReadOnly = true),
     Description(
         "Trace dependencies for a persisted integer Node ID. Use direction='caller' for upstream blast radius (default depth 3) or direction='callee' for downstream dependencies (default depth 1). Static relationships do not establish execution order.")]
    public async Task<CallToolResult> trace_node(
        [Description("The persisted integer ID of the target node to trace.")] int nodeId,
        [Description("Direction of the trace: 'caller' (upstream) or 'callee' (downstream). Defaults to 'callee'.")]
        TraceDirection direction = TraceDirection.Callee,
        [Description(
            "Optional edge-category mask: None, Structural, Semantic or All. Defaults to Structural; use All to include memory metadata.")]
        EdgeCategory edgeCategories = EdgeCategory.Structural,
        [Description("Maximum traversal depth (1-10). Defaults to 3 for caller traces and 1 for callee traces.")]
        int? maxDepth = null,
        [Description("When true, include ParentOf structural containment edges in addition to functional edges.")]
        bool includeStructural = false,
        [Description("Optional explicit edge types to traverse (overrides includeStructural).")]
        EdgeType[]? includedEdgeTypes = null,
        CancellationToken ct = default)
    {
        using var activity = SharpSenseTraceSpan.Start("mcp.tool.trace_node");
        activity.AddTag("mcp.tool", "trace_node");
        activity.AddTag("trace.node_id", nodeId);

        try
        {
            activity.AddTag("trace.direction", direction);
            activity.AddTag("trace.edge_categories", edgeCategories);

            var resolvedDepth = maxDepth ?? (direction == TraceDirection.Caller ? 3 : 1);
            var normalizedDepth = Math.Clamp(resolvedDepth, 1, 10);
            EdgeType[]? resolvedEdgeTypes = null;
            if (includedEdgeTypes is { Length: > 0 })
            {
                resolvedEdgeTypes = includedEdgeTypes;
            }
            else if (includeStructural)
            {
                resolvedEdgeTypes = KnowledgeGraphEdgeTypes.All;
            }

            var graphResult = await traceGraphHandler.Handle(
                new GetTraceGraphQuery(
                    nodeId,
                    direction,
                    normalizedDepth,
                    resolvedEdgeTypes),
                ct);
            if (graphResult.IsFailed)
            {
                activity.SetError();

                return SharpSenseMcpTools.TextResult(
                    $"trace_node failed: {SharpSenseMcpTools.GetErrorMessage(graphResult.Errors)}",
                    isError: true);
            }

            var graph = graphResult.Value;
            var memoriesByNodeId = edgeCategories.HasFlag(EdgeCategory.Semantic)
                ? await LoadTraceMemories(graph.Root, graph.Nodes, ct)
                : new Dictionary<int, MemoryNode[]>();

            activity.AddTag("trace.node.count", graph.Nodes.Length);
            activity.AddTag("trace.edge.count", graph.Dependencies.Length);
            activity.AddTag("trace.truncated", graph.Truncated);
            activity.AddTag("trace.semantic.count", memoriesByNodeId.Values.Sum(static memories => memories.Length));

            var output = direction switch
            {
                TraceDirection.Caller => TokenObjectNotation.SerializeCallerTrace(
                    graph.Root,
                    graph.Nodes,
                    graph.Dependencies,
                    memoriesByNodeId),
                TraceDirection.Callee => TokenObjectNotation.SerializeCalleeTrace(
                    graph.Root,
                    graph.Nodes,
                    memoriesByNodeId,
                    graph.Dependencies,
                    graph.Truncated),
                _ => throw new ArgumentOutOfRangeException(nameof(direction), direction, null)
            };

            return SharpSenseMcpTools.TextResult(output);
        }
        catch (Exception ex)
        {
            activity.RecordExceptionAndErrorStatus(ex);
            throw;
        }
    }

    private Task<IReadOnlyDictionary<int, MemoryNode[]>> LoadTraceMemories(
        CodeNodeResult rootNode,
        IReadOnlyList<CodeNodeResult> nodes,
        CancellationToken ct)
        => memoryRepository.GetNodeMemories(
            [rootNode.Id, .. nodes.Select(static node => node.Id)],
            intents: null,
            ct);
}
