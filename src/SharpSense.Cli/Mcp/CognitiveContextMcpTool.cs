using FluentResults;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using SharpSense.Application.Shared.Abstractions;
using SharpSense.Application.Shared.Diagnostics;
using SharpSense.Application.Trace.GetCognitiveContext.Models;
using SharpSense.Application.Trace.Models;
using SharpSense.Cli.Shared;
using System.ComponentModel;

namespace SharpSense.Cli.Mcp;

[McpServerToolType]
internal sealed class CognitiveContextMcpTool(
    IQueryHandler<GetCognitiveContextQuery, Result<CognitiveContextResult>> handler)
{
    [McpServerTool(Name = McpToolNames.CognitiveContext, ReadOnly = true),
     Description(
         "Find what to inspect before changing an indexed method or component. Shows contract, state and boundary evidence with static call paths and coverage limits. Optionally restricts the brief to one witness path to a focus node. Does not predict runtime behavior or change safety.")]
    public async Task<CallToolResult> CognitiveContext(
        [Description("Persisted node ID of the anchor method or component.")] int nodeId,
        [Description("Caller for upstream or callee for downstream. Defaults to callee.")]
        TraceDirection direction = TraceDirection.Callee,
        [Description("Maximum static call depth, between 1 and 10. Defaults to 3.")]
        int maxDepth = 3,
        [Description("Optional persisted ID of a method or component to focus the investigation on.")]
        int? focusNodeId = null,
        CancellationToken ct = default)
    {
        using var activity = SharpSenseTraceSpan.Start("mcp.tool.cognitive_context");
        activity.AddTag("mcp.tool", McpToolNames.CognitiveContext);
        activity.AddTag("trace.node_id", nodeId);

        try
        {
            activity.AddTag("trace.direction", direction);
            activity.AddTag("trace.max_depth", maxDepth);

            var result = await handler.Handle(
                new GetCognitiveContextQuery(
                    nodeId,
                    direction,
                    maxDepth,
                    focusNodeId),
                ct);
            if (result.IsFailed)
            {
                activity.SetError();

                return SharpSenseMcpTools.TextResult(
                    $"cognitive_context failed: {SharpSenseMcpTools.GetErrorMessage(result.Errors)}",
                    isError: true);
            }

            activity.AddTag("trace.scope", result.Value.Scope);
            activity.AddTag("trace.stop_reason", result.Value.Traversal.StopReason);

            return SharpSenseMcpTools.TextResult(TokenObjectNotation.SerializeCognitiveContext(result.Value));
        }
        catch (Exception ex)
        {
            activity.RecordExceptionAndErrorStatus(ex);
            throw;
        }
    }
}
