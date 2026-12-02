using SharpSense.Application.Context360.Models;
using SharpSense.Application.ImpactAnalysis.Models;
using SharpSense.Application.Shared.Models;
using SharpSense.Domain.KnowledgeGraph.Enums;
using SharpSense.Domain.KnowledgeGraph.Nodes;
using System.Text;

namespace SharpSense.Cli.Shared;

internal static partial class TokenObjectNotation
{
    private static string SerializeGroupedNodes(IEnumerable<ToonNode> results)
    {
        var directoryGroups = new Dictionary<string, DirectoryGroup>(StringComparer.Ordinal);
        var directoryOrder = new List<string>();

        foreach (var result in results)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(result.RelativeFilePath);

            var directoryPath = GetDirectoryPath(result.RelativeFilePath);
            var fileName = Path.GetFileName(result.RelativeFilePath);
            ArgumentException.ThrowIfNullOrWhiteSpace(fileName);

            if (!directoryGroups.TryGetValue(directoryPath, out var directoryGroup))
            {
                directoryGroup = new DirectoryGroup();
                directoryGroups[directoryPath] = directoryGroup;
                directoryOrder.Add(directoryPath);
            }

            if (!directoryGroup.Files.TryGetValue(fileName, out var fileResults))
            {
                fileResults = [];
                directoryGroup.Files[fileName] = fileResults;
                directoryGroup.FileOrder.Add(fileName);
            }

            fileResults.Add(result);
        }

        var builder = new StringBuilder();

        for (var directoryIndex = 0; directoryIndex < directoryOrder.Count; directoryIndex++)
        {
            if (directoryIndex > 0)
            {
                builder.AppendLine();
            }

            var directoryPath = directoryOrder[directoryIndex];
            var directoryGroup = directoryGroups[directoryPath];
            builder.Append(directoryPath)
                .AppendLine(":");

            foreach (var fileName in directoryGroup.FileOrder)
            {
                builder.Append("  ")
                    .Append(fileName)
                    .AppendLine(":");

                foreach (var result in directoryGroup.Files[fileName])
                {
                    builder
                        .Append("    - [")
                        .Append(GetNodeTypeShorthand(result.Kind))
                        .Append("] `")
                        .Append(result.Id)
                        .Append("` ")
                        .Append(SanitizeDisplayName(result.Kind, result.DisplayName))
                        .Append(' ')
                        .Append(FormatLineSpan(result.StartLine, result.EndLine))
                        .AppendLine();
                }
            }
        }

        if (builder.Length > 0)
        {
            builder.Length -= Environment.NewLine.Length;
        }

        return builder.ToString();
    }

    private static string FormatLineSpan(int startLine, int endLine)
        => startLine == endLine
            ? $"L{startLine}"
            : $"L{startLine}-{endLine}";

    private static void AppendTraceLine(
        StringBuilder builder,
        int depth,
        CodeNodeResult node,
        IReadOnlyDictionary<int, MemoryNode[]>? memoriesByNodeId = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(node);
        ArgumentException.ThrowIfNullOrWhiteSpace(node.DisplayName);
        ArgumentException.ThrowIfNullOrWhiteSpace(node.RelativeFilePath);

        if (depth == 0)
        {
            builder.Append("- ");
        }
        else
        {
            builder.Append(' ', depth * 2)
                .Append("-> ");
        }

        builder
            .Append('[')
            .Append(GetNodeTypeShorthand(node.NodeType))
            .Append("] `")
            .Append(node.Id)
            .Append("` ")
            .Append(SanitizeDisplayName(node.NodeType, node.DisplayName))
            .Append(" @ ")
            .Append(node.RelativeFilePath)
            .Append(':')
            .Append(FormatLineSpan(node.StartLine, node.EndLine));

        AppendTraceMemoryMetadata(builder, depth, node.Id, memoriesByNodeId);
    }

    private static void BuildCallerChains(
        string currentCalleeId,
        IReadOnlyDictionary<string, CodeNodeResult> nodeByCanonicalId,
        IReadOnlyDictionary<string, string[]> callersByCalleeId,
        List<CodeNodeResult> currentPath,
        HashSet<string> visitedCanonicalIds,
        List<CodeNodeResult[]> chains)
    {
        if (!callersByCalleeId.TryGetValue(currentCalleeId, out var callerIds) || callerIds.Length == 0)
        {
            chains.Add(
            [
                .. currentPath.AsEnumerable()
                    .Reverse()
            ]);

            return;
        }

        foreach (var callerId in callerIds)
        {
            if (!visitedCanonicalIds.Add(callerId))
            {
                continue;
            }

            currentPath.Add(nodeByCanonicalId[callerId]);
            BuildCallerChains(
                callerId,
                nodeByCanonicalId,
                callersByCalleeId,
                currentPath,
                visitedCanonicalIds,
                chains);
            currentPath.RemoveAt(currentPath.Count - 1);
            visitedCanonicalIds.Remove(callerId);
        }
    }

    internal static string GetNodeTypeShorthand(NodeType nodeType) =>
        nodeType switch
        {
            NodeType.Method => "M",
            NodeType.Class => "C",
            NodeType.Component => "UI",
            NodeType.Interface => "I",
            NodeType.Property => "P",
            NodeType.Field => "F",
            NodeType.Document => "D",
            NodeType.Memory => "*",
            _ => throw new InvalidOperationException($"Unsupported node type '{nodeType}'.")
        };

    private static string SanitizeDisplayName(NodeType nodeType, string displayName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);

        if (nodeType is not NodeType.Method)
        {
            return displayName;
        }

        var parameterListStart = displayName.IndexOf('(');

        return parameterListStart < 0
            ? displayName
            : displayName[..parameterListStart].TrimEnd();
    }

    private static void AppendMemorySummary(
        StringBuilder builder,
        CodeNodeResult rootNode,
        IReadOnlyList<CodeNodeResult> nodes,
        IReadOnlyDictionary<int, MemoryNode[]>? memoriesByNodeId)
    {
        if (memoriesByNodeId is null)
        {
            return;
        }

        var allMemoryIds = new HashSet<Guid>();
        var staleMemoryIds = new HashSet<Guid>();
        CollectMemoryIds(memoriesByNodeId, rootNode.Id, allMemoryIds, staleMemoryIds);
        foreach (var node in nodes)
        {
            CollectMemoryIds(memoriesByNodeId, node.Id, allMemoryIds, staleMemoryIds);
        }

        if (allMemoryIds.Count == 0)
        {
            return;
        }

        builder.AppendLine()
            .AppendLine()
            .Append("memories: ")
            .Append(allMemoryIds.Count)
            .Append(" (")
            .Append(staleMemoryIds.Count)
            .Append(" stale; use get_memory <id> to fetch content)");
    }

    private static void CollectMemoryIds(
        IReadOnlyDictionary<int, MemoryNode[]> memoriesByNodeId,
        int nodeId,
        HashSet<Guid> allIds,
        HashSet<Guid> staleIds)
    {
        if (!memoriesByNodeId.TryGetValue(nodeId, out var memories))
        {
            return;
        }

        foreach (var memory in memories)
        {
            allIds.Add(memory.Id);
            if (memory.IsStale)
            {
                staleIds.Add(memory.Id);
            }
        }
    }

    private static void AppendTraceMemoryMetadata(
        StringBuilder builder,
        int depth,
        int nodeId,
        IReadOnlyDictionary<int, MemoryNode[]>? memoriesByNodeId)
    {
        if (memoriesByNodeId is null || !memoriesByNodeId.TryGetValue(nodeId, out var memories) || memories.Length == 0)
        {
            return;
        }

        foreach (var memory in memories)
        {
            builder.AppendLine();
            builder.Append(' ', (depth + 1) * 2)
                .Append("semantic: [")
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
        }
    }

    private static string FormatTags(IReadOnlyList<string> tags)
        => tags.Count == 0
            ? "[]"
            : $"[{string.Join(", ", tags)}]";

    private static string GetDirectoryPath(string relativeFilePath)
    {
        var directoryPath = Path.GetDirectoryName(relativeFilePath);

        return string.IsNullOrWhiteSpace(directoryPath)
            ? "./"
            : NormalizePathSeparators(directoryPath) + "/";
    }

    private static string NormalizePathSeparators(string path)
        => path
            .Replace('\\', '/')
            .Replace(Path.DirectorySeparatorChar, '/')
            .Replace(Path.AltDirectorySeparatorChar, '/');

    private static void AppendContextBucket(
        StringBuilder builder,
        string name,
        IReadOnlyList<Context360RelatedNode> items,
        int? total)
    {
        builder.AppendLine()
            .Append("  ")
            .Append(name);
        if (total is { } totalCount && totalCount > items.Count)
        {
            builder.Append(" (")
                .Append(items.Count)
                .Append(" of ")
                .Append(totalCount)
                .Append(')');
        }

        builder.Append(": ")
            .Append(FormatContext360RelatedNodes(items));
    }

    private static void AppendCalleeTree(
        StringBuilder builder,
        CodeNodeResult rootNode,
        IReadOnlyList<CodeNodeResult> callees,
        IReadOnlyList<ImpactedDependencyEdge> dependencies,
        IReadOnlyDictionary<int, MemoryNode[]>? memoriesByNodeId)
    {
        var (nodeByCanonicalId, calleesByCallerId) = BuildTraceAdjacency(
            rootNode,
            callees,
            dependencies,
            static edge => edge.CallerId,
            static edge => edge.CalleeId);
        var distances = ComputeShortestDistances(rootNode.CanonicalId, calleesByCallerId);
        var visited = new HashSet<string>(StringComparer.Ordinal) { rootNode.CanonicalId };

        var tree = new CalleeTreeContext(
            nodeByCanonicalId,
            calleesByCallerId,
            distances,
            visited,
            memoriesByNodeId);

        AppendCalleeChildren(builder, rootNode.CanonicalId, 1, tree);

        foreach (var remaining in callees
                     .Where(callee => visited.Add(callee.CanonicalId))
                     .OrderBy(static callee => callee.FullyQualifiedName, StringComparer.Ordinal)
                     .ThenBy(static callee => callee.Id))
        {
            builder.AppendLine();
            AppendTraceLine(builder, 1, remaining, memoriesByNodeId);
        }
    }

    private static void AppendContextGroup(
        StringBuilder builder,
        HashSet<ContextSection> includedSections,
        string heading,
        (ContextSection Section, string Label, IReadOnlyList<Context360RelatedNode> Nodes, int? Total) first,
        (ContextSection Section, string Label, IReadOnlyList<Context360RelatedNode> Nodes, int? Total) second)
    {
        var includeFirst = includedSections.Contains(first.Section);
        var includeSecond = includedSections.Contains(second.Section);
        if (!includeFirst && !includeSecond)
        {
            return;
        }

        builder.AppendLine();
        builder.AppendLine();
        builder.Append(heading);
        if (includeFirst)
        {
            AppendContextBucket(builder, first.Label, first.Nodes, first.Total);
        }

        if (includeSecond)
        {
            AppendContextBucket(builder, second.Label, second.Nodes, second.Total);
        }
    }

    private static (Dictionary<string, CodeNodeResult> NodesByCanonicalId, Dictionary<string, string[]> Adjacency)
        BuildTraceAdjacency(
            CodeNodeResult rootNode,
            IReadOnlyList<CodeNodeResult> relatedNodes,
            IReadOnlyList<ImpactedDependencyEdge> dependencies,
            Func<ImpactedDependencyEdge, string> groupKeySelector,
            Func<ImpactedDependencyEdge, string> neighborSelector)
    {
        var nodesByCanonicalId = relatedNodes
            .Concat([rootNode])
            .GroupBy(static node => node.CanonicalId, StringComparer.Ordinal)
            .ToDictionary(static group => group.Key, static group => group.First(), StringComparer.Ordinal);
        var adjacency = dependencies
            .Where(edge =>
                nodesByCanonicalId.ContainsKey(edge.CallerId) && nodesByCanonicalId.ContainsKey(edge.CalleeId))
            .GroupBy(groupKeySelector, StringComparer.Ordinal)
            .ToDictionary(
                static group => group.Key,
                group => group
                    .Select(neighborSelector)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(neighborId => nodesByCanonicalId[neighborId].FullyQualifiedName, StringComparer.Ordinal)
                    .ThenBy(neighborId => nodesByCanonicalId[neighborId].Id)
                    .ToArray(),
                StringComparer.Ordinal);

        return (nodesByCanonicalId, adjacency);
    }

    private static Dictionary<string, int> ComputeShortestDistances(
        string rootCanonicalId,
        IReadOnlyDictionary<string, string[]> calleesByCallerId)
    {
        var distances = new Dictionary<string, int>(StringComparer.Ordinal) { [rootCanonicalId] = 0 };
        var queue = new Queue<string>();
        queue.Enqueue(rootCanonicalId);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (!calleesByCallerId.TryGetValue(current, out var children))
            {
                continue;
            }

            var nextDistance = distances[current] + 1;
            foreach (var child in children.Where(child => distances.TryAdd(child, nextDistance)))
            {
                queue.Enqueue(child);
            }
        }

        return distances;
    }

    private static void AppendCalleeChildren(
        StringBuilder builder,
        string callerCanonicalId,
        int depth,
        CalleeTreeContext tree)
    {
        if (!tree.CalleesByCallerId.TryGetValue(callerCanonicalId, out var childIds))
        {
            return;
        }

        foreach (var childId in childIds)
        {
            if (!tree.Distances.TryGetValue(childId, out var shortestDepth) || shortestDepth != depth)
            {
                continue;
            }

            if (!tree.Visited.Add(childId))
            {
                continue;
            }

            builder.AppendLine();
            AppendTraceLine(builder, depth, tree.NodeByCanonicalId[childId], tree.MemoriesByNodeId);
            AppendCalleeChildren(builder, childId, depth + 1, tree);
        }
    }

    private sealed record CalleeTreeContext(
        IReadOnlyDictionary<string, CodeNodeResult> NodeByCanonicalId,
        IReadOnlyDictionary<string, string[]> CalleesByCallerId,
        IReadOnlyDictionary<string, int> Distances,
        HashSet<string> Visited,
        IReadOnlyDictionary<int, MemoryNode[]>? MemoriesByNodeId);

    private static string FormatContext360RelatedNodes(IReadOnlyList<Context360RelatedNode> nodes)
    {
        if (nodes.Count == 0)
        {
            return "[]";
        }

        var builder = new StringBuilder("[");

        for (var index = 0; index < nodes.Count; index++)
        {
            var node = nodes[index];
            ArgumentException.ThrowIfNullOrWhiteSpace(node.Name);

            if (index > 0)
            {
                builder.Append(", ");
            }

            builder.Append(node.Name)
                .Append(" (Id:")
                .Append(node.Id);
            if (!string.IsNullOrWhiteSpace(node.RelativeFilePath))
            {
                builder.Append(" @ ")
                    .Append(NormalizePathSeparators(node.RelativeFilePath));
                if (node.StartLine is > 0)
                {
                    builder.Append(':')
                        .Append(node.StartLine.Value);
                }
            }

            builder.Append(')');
        }

        builder.Append(']');

        return builder.ToString();
    }

    private sealed class DirectoryGroup
    {
        public List<string> FileOrder { get; } = [];
        public Dictionary<string, List<ToonNode>> Files { get; } = new(StringComparer.Ordinal);
    }

    private readonly record struct ToonNode(
        int Id,
        NodeType Kind,
        string DisplayName,
        string RelativeFilePath,
        int StartLine,
        int EndLine);
}
