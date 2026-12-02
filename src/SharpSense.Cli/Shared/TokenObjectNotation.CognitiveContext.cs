using SharpSense.Application.Trace.GetCognitiveContext.Models;
using SharpSense.Application.Trace.Models;
using System.Text;

namespace SharpSense.Cli.Shared;

internal static partial class TokenObjectNotation
{
    public static string SerializeCognitiveContext(CognitiveContextResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        var builder = new StringBuilder()
            .AppendLine($"graph_revision: {result.GraphRevision}")
            .AppendLine($"scope: {result.Scope}")
            .AppendLine($"anchor: {result.AnchorNodeId}");
        if (result.Focus is { } focus)
        {
            builder.AppendLine("focus:")
                .AppendLine($"  id: {focus.NodeId}")
                .AppendLine($"  status: {focus.Status}");
            if (focus.PathFromAnchor.Count > 0)
            {
                builder.AppendLine($"  path_from_anchor: [{string.Join(", ", focus.PathFromAnchor)}]");
            }
        }

        var traversal = result.Traversal;
        var direction = traversal.Direction == TraceDirection.Caller ? "caller" : "callee";
        builder.AppendLine("traversal:")
            .AppendLine($"  direction: {direction}")
            .AppendLine($"  edge: {traversal.EdgeKind}")
            .AppendLine($"  max_depth: {traversal.MaxDepth}")
            .AppendLine($"  node_limit: {traversal.NodeLimit}")
            .AppendLine($"  stop_reason: {traversal.StopReason}");
        if (result.Reach is { } reach)
        {
            builder.AppendLine("reach:")
                .AppendLine($"  direct: {reach.Direct}")
                .AppendLine($"  transitive: {reach.Transitive}");
        }

        if (result.Breadth is { } breadth)
        {
            builder.AppendLine("breadth:")
                .AppendLine($"  code_symbols: {breadth.CodeSymbols}")
                .AppendLine($"  files: {breadth.Files}")
                .AppendLine($"  projects: {breadth.Projects}")
                .AppendLine($"  symbols_without_project: {breadth.SymbolsWithoutProject}");
        }

        builder.AppendLine("coverage:")
            .AppendLine("  paths: static indexed relationships, not runtime order")
            .AppendLine($"  state_references: {CognitiveContextCoverage.StateReferences}")
            .AppendLine($"  body_structure: {CognitiveContextCoverage.NotAnalyzed}")
            .AppendLine($"  control_flow: {CognitiveContextCoverage.NotAnalyzed}")
            .AppendLine($"  data_flow: {CognitiveContextCoverage.NotAnalyzed}");
        AppendInvestigationLeads(builder, "contracts", result.Contracts);
        AppendInvestigationLeads(builder, "state_references", result.StateReferences);
        AppendInvestigationLeads(builder, "boundaries", result.Boundaries);

        builder.AppendLine("symbols:");
        foreach (var symbol in result.Symbols)
        {
            builder.AppendLine(
                $"  - [{GetNodeTypeShorthand(symbol.Kind)}] `{symbol.NodeId}` " +
                $"{SanitizeDisplayName(symbol.Kind, symbol.Name)} {symbol.RelativeFilePath} " +
                FormatLineSpan(symbol.StartLine, symbol.EndLine));
        }

        return builder.ToString().TrimEnd();
    }

    private static void AppendInvestigationLeads(
        StringBuilder builder,
        string title,
        CognitiveContextLeads? leads)
    {
        if (leads is null)
        {
            return;
        }

        builder.AppendLine($"{title}: {leads.Items.Count} of {leads.ObservedRelations}");
        foreach (var lead in leads.Items)
        {
            builder.AppendLine($"  {lead.EdgeKind} {lead.SourceId} -> {lead.TargetId} (at {lead.InScopeNodeId})")
                .AppendLine($"    path_from_anchor: [{string.Join(", ", lead.PathFromAnchor)}]")
                .AppendLine($"    reason: {lead.Reason}");
        }
    }
}
