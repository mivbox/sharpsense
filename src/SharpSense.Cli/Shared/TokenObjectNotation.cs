using SharpSense.Application.CommandExecution.Models;
using SharpSense.Application.Context360.Models;
using SharpSense.Application.HybridSearch.Models;
using SharpSense.Application.ImpactAnalysis.Models;
using SharpSense.Application.Memory.ListMemories.Models;
using SharpSense.Application.Shared.Models;
using SharpSense.Domain.KnowledgeGraph.Enums;
using SharpSense.Domain.KnowledgeGraph.Nodes;
using System.Text;

namespace SharpSense.Cli.Shared;

internal static partial class TokenObjectNotation
{
    public static string SerializeSemanticSearch(IEnumerable<HybridSearchHit> results)
    {
        ArgumentNullException.ThrowIfNull(results);

        return SerializeGroupedNodes(
            results
                .Select(static result => new ToonNode(
                    result.Id,
                    result.NodeType,
                    result.DisplayName,
                    result.RelativeFilePath,
                    result.StartLine,
                    result.EndLine)));
    }

    public static string SerializeCalleeTrace(
        CodeNodeResult rootNode,
        IReadOnlyList<CodeNodeResult> callees,
        IReadOnlyDictionary<int, MemoryNode[]>? memoriesByNodeId = null,
        IReadOnlyList<ImpactedDependencyEdge>? dependencies = null,
        bool truncated = false)
    {
        ArgumentNullException.ThrowIfNull(rootNode);
        ArgumentNullException.ThrowIfNull(callees);

        var builder = new StringBuilder();
        AppendTraceLine(builder, 0, rootNode, memoriesByNodeId);

        if (callees.Count > 0 && dependencies is { Count: > 0 })
        {
            AppendCalleeTree(builder, rootNode, callees, dependencies, memoriesByNodeId);
        }
        else
        {
            foreach (var callee in callees)
            {
                builder.AppendLine();
                AppendTraceLine(builder, 1, callee, memoriesByNodeId);
            }
        }

        if (truncated)
        {
            builder.AppendLine()
                .AppendLine()
                .Append("truncated: true (reached 1000-node limit; reduce maxDepth to narrow results)");
        }

        AppendMemorySummary(builder, rootNode, callees, memoriesByNodeId);

        return builder.ToString();
    }

    public static string SerializeCallerTrace(
        CodeNodeResult rootNode,
        IReadOnlyList<CodeNodeResult> callers,
        IReadOnlyList<ImpactedDependencyEdge> dependencies,
        IReadOnlyDictionary<int, MemoryNode[]>? memoriesByNodeId = null)
    {
        ArgumentNullException.ThrowIfNull(rootNode);
        ArgumentNullException.ThrowIfNull(callers);
        ArgumentNullException.ThrowIfNull(dependencies);

        if (callers.Count == 0 || dependencies.Count == 0)
        {
            return SerializeCalleeTrace(rootNode, [], memoriesByNodeId);
        }

        var (nodeByCanonicalId, callersByCalleeId) = BuildTraceAdjacency(
            rootNode,
            callers,
            dependencies,
            static edge => edge.CalleeId,
            static edge => edge.CallerId);
        var chains = new List<CodeNodeResult[]>();
        var currentPath = new List<CodeNodeResult> { rootNode };
        var visitedCanonicalIds = new HashSet<string>(StringComparer.Ordinal) { rootNode.CanonicalId };

        BuildCallerChains(
            rootNode.CanonicalId,
            nodeByCanonicalId,
            callersByCalleeId,
            currentPath,
            visitedCanonicalIds,
            chains);

        if (chains.Count == 0)
        {
            return SerializeCalleeTrace(rootNode, [], memoriesByNodeId);
        }

        var builder = new StringBuilder();

        for (var chainIndex = 0; chainIndex < chains.Count; chainIndex++)
        {
            if (chainIndex > 0)
            {
                builder.AppendLine()
                    .AppendLine();
            }

            var chain = chains[chainIndex];

            for (var nodeIndex = 0; nodeIndex < chain.Length; nodeIndex++)
            {
                if (nodeIndex > 0)
                {
                    builder.AppendLine();
                }

                AppendTraceLine(builder, nodeIndex, chain[nodeIndex], memoriesByNodeId);
            }
        }

        var allCallerNodes = chains
            .SelectMany(static chain => chain)
            .ToArray();
        AppendMemorySummary(builder, rootNode, allCallerNodes, memoriesByNodeId);

        return builder.ToString();
    }

    public static string SerializeContext360(
        Context360Result result,
        IReadOnlyList<MemoryNode>? semanticContext = null)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(result.TargetNode);
        ArgumentNullException.ThrowIfNull(result.Callers);
        ArgumentNullException.ThrowIfNull(result.Implementers);
        ArgumentNullException.ThrowIfNull(result.Callees);
        ArgumentNullException.ThrowIfNull(result.Inherits);
        ArgumentNullException.ThrowIfNull(result.Parents);
        ArgumentNullException.ThrowIfNull(result.Children);
        ArgumentException.ThrowIfNullOrWhiteSpace(result.TargetNode.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(result.TargetNode.RelativeFilePath);

        var includedSections = result.IncludedSections is { Length: > 0 }
            ? result.IncludedSections.ToHashSet()
            : Enum.GetValues<ContextSection>().ToHashSet();
        var omittedSections = Enum.GetValues<ContextSection>()
            .Where(section => !includedSections.Contains(section))
            .ToArray();

        var builder = new StringBuilder();
        builder.AppendLine("node:");
        builder.Append("  id: ")
            .Append(result.TargetNode.Id)
            .AppendLine();
        builder.Append("  name: ")
            .Append(result.TargetNode.Name)
            .AppendLine();
        builder.Append("  kind: ")
            .Append(GetNodeTypeShorthand(result.TargetNode.Kind))
            .AppendLine();
        builder.Append("  file: ")
            .Append(result.TargetNode.RelativeFilePath)
            .Append(':')
            .Append(result.TargetNode.StartLine)
            .Append('-')
            .Append(result.TargetNode.EndLine);

        AppendContextGroup(
            builder,
            includedSections,
            "incoming:",
            (ContextSection.Callers, "callers", result.Callers, result.Totals?.Callers),
            (ContextSection.Implementers, "implementers", result.Implementers, result.Totals?.Implementers));
        AppendContextGroup(
            builder,
            includedSections,
            "outgoing:",
            (ContextSection.Callees, "callees", result.Callees, result.Totals?.Callees),
            (ContextSection.Inherits, "inherits", result.Inherits, result.Totals?.Inherits));
        AppendContextGroup(
            builder,
            includedSections,
            "structural:",
            (ContextSection.Parents, "parents", result.Parents, result.Totals?.Parents),
            (ContextSection.Children, "children", result.Children, result.Totals?.Children));

        if (omittedSections.Length > 0)
        {
            builder.AppendLine();
            builder.AppendLine();
            builder.Append("omitted_sections: [")
                .Append(string.Join(", ", omittedSections))
                .Append(']');
        }

        if (semanticContext is { Count: > 0 })
        {
            AppendContext360SemanticContext(builder, semanticContext, omittedSections.Length > 0);
        }

        return builder.ToString();
    }

    private static void AppendContext360SemanticContext(
        StringBuilder builder,
        IReadOnlyList<MemoryNode> semanticContext,
        bool hasOmittedSections)
    {
        var staleCount = semanticContext.Count(static memory => memory.IsStale);
        if (!hasOmittedSections)
        {
            builder.AppendLine()
                .Append("  memories: ");
        }
        else
        {
            builder.AppendLine()
                .AppendLine()
                .Append("memories: ");
        }

        builder.Append(semanticContext.Count)
            .Append(" (")
            .Append(staleCount)
            .Append(" stale; use get_memory <id> to fetch content)");
        builder.AppendLine();
        builder.AppendLine();
        builder.AppendLine("semantic_context:");
        builder.AppendLine("  memories:");

        foreach (var memory in semanticContext)
        {
            builder.Append("    - [")
                .Append(GetNodeTypeShorthand(NodeType.Memory))
                .Append("] id=")
                .Append(memory.Id)
                .Append(" intent=")
                .Append(memory.Intent)
                .Append(" stale=")
                .Append(memory.IsStale ? "true" : "false")
                .Append(" tags=")
                .Append(FormatTags(memory.Tags));
            if (memory.IsStale)
            {
                builder.Append(" hint=\"verify memory against current source before replacing or deleting\"");
            }

            builder.AppendLine();
        }

        builder.Length -= Environment.NewLine.Length;
    }

    public static string SerializeMemory(MemoryNode memory)
    {
        ArgumentNullException.ThrowIfNull(memory);

        return SerializeMemoryBlock(memory, prefix: string.Empty);
    }

    public static string SerializeMemories(IReadOnlyDictionary<Guid, MemoryNode> memories)
    {
        ArgumentNullException.ThrowIfNull(memories);

        if (memories.Count == 0)
        {
            return "memories: 0";
        }

        var builder = new StringBuilder()
            .Append("memories: ")
            .Append(memories.Count)
            .AppendLine();
        foreach (var memory in memories.Values.OrderBy(static m => m.CreatedAt, Comparer<DateTimeOffset>.Default))
        {
            builder.Append(SerializeMemoryBlock(memory, prefix: "  "));
            builder.AppendLine();
        }

        builder.Length -= Environment.NewLine.Length;

        return builder.ToString();
    }

    public static string SerializeMemoryList(ListMemoriesResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(result.Items);

        var builder = new StringBuilder()
            .Append("memories: ")
            .Append(result.Items.Length)
            .Append(" of ")
            .Append(result.TotalCount)
            .Append(" (stale: ")
            .Append(result.StaleCount)
            .Append(", has_more: ")
            .Append(result.HasMore ? "true" : "false")
            .Append(')');

        foreach (var memory in result.Items)
        {
            builder.AppendLine()
                .Append("- [")
                .Append(GetNodeTypeShorthand(NodeType.Memory))
                .Append("] id=")
                .Append(memory.Id)
                .Append(" node=")
                .Append(memory.TargetCodeNodeId)
                .Append(" intent=")
                .Append(memory.Intent)
                .Append(" stale=")
                .Append(memory.IsStale ? "true" : "false")
                .Append(" tags=")
                .Append(FormatTags(memory.Tags))
                .Append(" target=")
                .Append(memory.TargetFullyQualifiedName)
                .Append(" @ ")
                .Append(memory.TargetRelativeFilePath);
            if (!string.IsNullOrWhiteSpace(memory.ContentPreview))
            {
                builder.AppendLine()
                    .Append("  preview: ")
                    .Append(memory.ContentPreview);
            }
        }

        return builder.ToString();
    }

    private static string SerializeMemoryBlock(MemoryNode memory, string prefix)
    {
        var builder = new StringBuilder()
            .Append(prefix)
            .Append("- memory:")
            .AppendLine()
            .Append(prefix)
            .Append("  id: ")
            .Append(memory.Id)
            .AppendLine()
            .Append(prefix)
            .Append("  target: ")
            .Append(memory.TargetFullyQualifiedName)
            .AppendLine()
            .Append(prefix)
            .Append("  intent: ")
            .Append(memory.Intent)
            .AppendLine()
            .Append(prefix)
            .Append("  stale: ")
            .Append(memory.IsStale ? "true" : "false")
            .AppendLine()
            .Append(prefix)
            .Append("  tags: ")
            .Append(FormatTags(memory.Tags))
            .AppendLine()
            .Append(prefix)
            .Append("  created_at: ")
            .Append(memory.CreatedAt.ToString("O"))
            .AppendLine()
            .Append(prefix)
            .Append("  content: |")
            .AppendLine();
        foreach (var line in memory.Content.Split('\n'))
        {
            builder.Append(prefix)
                .Append("    ")
                .Append(line.TrimEnd('\r'))
                .AppendLine();
        }

        if (memory.IsStale)
        {
            builder.AppendLine()
                .Append(prefix)
                .Append("  hint: verify memory against current source before replacing or deleting");
        }

        return builder.ToString();
    }

    public static string SerializeCommandExecutionResult(CommandExecutionResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(result.Blocks);
        ArgumentException.ThrowIfNullOrWhiteSpace(result.Command);
        ArgumentException.ThrowIfNullOrWhiteSpace(result.WorkingDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(result.Status);
        ArgumentException.ThrowIfNullOrWhiteSpace(result.Summary);

        var builder = new StringBuilder();
        builder.Append("command: ")
            .AppendLine(result.Command);
        builder.Append("status: ")
            .AppendLine(result.Status);
        builder.Append("exit_code: ")
            .AppendLine(result.ExitCode.ToString());
        builder.Append("working_directory: ")
            .AppendLine(result.WorkingDirectory);

        if (!string.IsNullOrWhiteSpace(result.Query))
        {
            builder.Append("query: ")
                .AppendLine(result.Query);
        }

        builder.AppendLine("metrics:");
        builder.Append("  captured_lines: ")
            .AppendLine(result.TotalLines.ToString());
        builder.Append("  matched_lines: ")
            .AppendLine(result.MatchedLineCount.ToString());
        builder.Append("  block_count: ")
            .AppendLine(result.BlockCount.ToString());
        builder.Append("  truncated: ")
            .AppendLine(
                result.Truncated.ToString()
                    .ToLowerInvariant());
        builder.Append("summary: ")
            .AppendLine(result.Summary);

        if (result.Blocks.Length == 0)
        {
            builder.Length -= Environment.NewLine.Length;

            return builder.ToString();
        }

        builder.AppendLine("output:");

        foreach (var block in result.Blocks)
        {
            builder.Append("  - span: ")
                .Append(block.StartLine)
                .Append('-')
                .AppendLine(block.EndLine.ToString());
            builder.AppendLine("    text: |");

            using var reader = new StringReader(block.Text);
            while (reader.ReadLine() is { } line)
            {
                builder.Append("      ")
                    .AppendLine(line);
            }
        }

        builder.Length -= Environment.NewLine.Length;

        return builder.ToString();
    }

    public static string SerializeCommandExecutionFailure(
        string command,
        string errorMessage)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(command);
        ArgumentException.ThrowIfNullOrWhiteSpace(errorMessage);

        return "command: " +
            command +
            Environment.NewLine +
            "status: error" +
            Environment.NewLine +
            "error_message: " +
            errorMessage;
    }
}
