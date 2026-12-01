using SharpSense.Application.Indexing.Models;
using static SharpSense.Infrastructure.Indexing.GraphPaths;
using static SharpSense.Infrastructure.Indexing.PersistedGraphBuilder;

namespace SharpSense.Infrastructure.Indexing;

internal static class GraphSnapshot
{
    internal static ExtractedNodes CanonicalizeSnapshot(ExtractedNodes extractedNodes)
    {
        ArgumentNullException.ThrowIfNull(extractedNodes);

        var normalizedProjects = extractedNodes.Projects
            .Select(static project
                => project with { RelativeFilePath = NormalizeRelativePath(project.RelativeFilePath) })
            .GroupBy(static project => project.Id, StringComparer.Ordinal)
            .Select(static group => group.Last())
            .OrderBy(static project => project.Name, StringComparer.Ordinal)
            .ThenBy(static project => project.Id, StringComparer.Ordinal)
            .ToArray();
        var normalizedCodeNodes = extractedNodes.CodeNodes
            .Select(static codeNode
                => codeNode with { RelativeFilePath = NormalizeRelativePath(codeNode.RelativeFilePath) })
            .GroupBy(static codeNode => codeNode.CanonicalId, StringComparer.Ordinal)
            .Select(static group => group.Last())
            .OrderBy(static codeNode => codeNode.FullyQualifiedName, StringComparer.Ordinal)
            .ThenBy(static codeNode => codeNode.CanonicalId, StringComparer.Ordinal)
            .ToArray();
        var callerNodeIds = normalizedProjects
            .Select(static project => project.Id)
            .Concat(normalizedCodeNodes.Select(static codeNode => codeNode.CanonicalId))
            .ToHashSet(StringComparer.Ordinal);
        var syntheticNodeIds = GetSyntheticNodeIds(extractedNodes.Edges);
        var persistedNodeIds = callerNodeIds.Concat(syntheticNodeIds)
            .ToHashSet(StringComparer.Ordinal);
        var normalizedEdges = extractedNodes.Edges
            .Where(edge => callerNodeIds.Contains(edge.CallerId) && persistedNodeIds.Contains(edge.CalleeId))
            .GroupBy(static edge => (edge.CallerId, edge.CalleeId, edge.EdgeType))
            .Select(static group => group.Last())
            .OrderBy(static edge => edge.CallerId, StringComparer.Ordinal)
            .ThenBy(static edge => edge.CalleeId, StringComparer.Ordinal)
            .ThenBy(static edge => edge.EdgeType)
            .ToArray();

        return new ExtractedNodes(
            normalizedProjects,
            normalizedCodeNodes,
            normalizedEdges,
            extractedNodes.Diagnostics);
    }

    internal static string? DescribeSnapshotDifference(
        ExtractedNodes currentSnapshot,
        ExtractedNodes updatedSnapshot)
    {
        return DescribeProjectDifference(currentSnapshot.Projects, updatedSnapshot.Projects) ??
            DescribeCodeNodeDifference(currentSnapshot.CodeNodes, updatedSnapshot.CodeNodes) ??
            DescribeEdgeDifference(currentSnapshot.Edges, updatedSnapshot.Edges);
    }

    private static string? DescribeProjectDifference(
        IReadOnlyList<IndexedProject> currentProjects,
        IReadOnlyList<IndexedProject> updatedProjects)
        => DescribeListDifference(
            "project",
            currentProjects,
            updatedProjects,
            static (
                    index, current,
                    updated)
                => CompareText($"project[{index}] id", current.Id, updated.Id) ??
                CompareText($"project[{index}] name", current.Name, updated.Name) ??
                CompareText($"project[{index}] relative path", current.RelativeFilePath, updated.RelativeFilePath) ??
                CompareText($"project[{index}] content hash", current.ContentHash, updated.ContentHash));

    private static string? DescribeCodeNodeDifference(
        IReadOnlyList<IndexedCodeNode> currentCodeNodes,
        IReadOnlyList<IndexedCodeNode> updatedCodeNodes)
        => DescribeListDifference(
            "code node",
            currentCodeNodes,
            updatedCodeNodes,
            static (
                    index, current,
                    updated)
                => CompareText($"code node[{index}] canonical id", current.CanonicalId, updated.CanonicalId) ??
                CompareText($"code node[{index}] project id", current.ProjectId, updated.ProjectId) ??
                CompareText(
                    $"code node[{index}] fully qualified name",
                    current.FullyQualifiedName,
                    updated.FullyQualifiedName) ??
                CompareText($"code node[{index}] display name", current.DisplayName, updated.DisplayName) ??
                CompareText(
                    $"code node[{index}] node type",
                    current.NodeType.ToString(),
                    updated.NodeType.ToString()) ??
                CompareText($"code node[{index}] relative path", current.RelativeFilePath, updated.RelativeFilePath) ??
                CompareInt($"code node[{index}] start line", current.StartLine, updated.StartLine) ??
                CompareInt($"code node[{index}] end line", current.EndLine, updated.EndLine) ??
                CompareText($"code node[{index}] summary", current.Summary, updated.Summary) ??
                CompareText($"code node[{index}] search text", current.SearchText, updated.SearchText) ??
                CompareText($"code node[{index}] body hash", current.BodyHash, updated.BodyHash) ??
                (VectorsEqual(current.VectorEmbedding, updated.VectorEmbedding)
                    ? null
                    : $"code node[{index}] vector differs"));

    private static string? DescribeEdgeDifference(
        IReadOnlyList<IndexedDependency> currentEdges,
        IReadOnlyList<IndexedDependency> updatedEdges)
        => DescribeListDifference(
            "dependency edge",
            currentEdges,
            updatedEdges,
            static (
                    index, current,
                    updated)
                => CompareText($"edge[{index}] caller", current.CallerId, updated.CallerId) ??
                CompareText($"edge[{index}] callee", current.CalleeId, updated.CalleeId) ??
                CompareText($"edge[{index}] type", current.EdgeType.ToString(), updated.EdgeType.ToString()) ??
                CompareText($"edge[{index}] metadata", current.Metadata, updated.Metadata));

    private static string? DescribeListDifference<T>(
        string label,
        IReadOnlyList<T> currentItems,
        IReadOnlyList<T> updatedItems,
        Func<int, T, T, string?> compareItem)
    {
        if (currentItems.Count != updatedItems.Count)
        {
            return $"{label} count differs: persisted={currentItems.Count}, updated={updatedItems.Count}";
        }

        for (var index = 0; index < currentItems.Count; index++)
        {
            var difference = compareItem(index, currentItems[index], updatedItems[index]);
            if (difference is not null)
            {
                return difference;
            }
        }

        return null;
    }

    private static string? CompareText(
        string label,
        string? current,
        string? updated)
        => string.Equals(current, updated, StringComparison.Ordinal)
            ? null
            : $"{label} differs: persisted='{current}', updated='{updated}'";

    private static string? CompareInt(
        string label,
        int current,
        int updated)
        => current == updated
            ? null
            : $"{label} differs: persisted={current}, updated={updated}";

    private static bool VectorsEqual(
        float[]? currentVector,
        float[]? updatedVector)
    {
        return currentVector is null && updatedVector is null ||
            currentVector is not null && updatedVector is not null && currentVector.SequenceEqual(updatedVector);
    }
}
