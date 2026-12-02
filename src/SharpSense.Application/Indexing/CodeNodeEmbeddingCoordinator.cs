using SharpSense.Application.Indexing.Models;
using SharpSense.Application.Shared.Abstractions;
using SharpSense.Application.Shared.Models;
using SharpSense.Application.Shared.Options;

namespace SharpSense.Application.Indexing;

internal static class CodeNodeEmbeddingCoordinator
{
    public static async Task<EmbeddingPopulationResult> Populate(
        IReadOnlyList<IndexedCodeNode> codeNodes,
        IReadOnlyList<IndexedCodeNode> persistedCodeNodes,
        WorkspaceExecutionOptions options,
        IEmbeddingGenerator embeddingGenerator,
        IProgress<EmbeddingGenerationProgress>? progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(codeNodes);
        ArgumentNullException.ThrowIfNull(persistedCodeNodes);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(embeddingGenerator);

        if (codeNodes.Count == 0)
        {
            return new EmbeddingPopulationResult([], 0, 0);
        }

        var persistedCodeNodesByCanonicalId = options.DisableEmbeddingCache || persistedCodeNodes.Count == 0
            ? null
            : persistedCodeNodes
                .ToDictionary(
                    static codeNode => codeNode.CanonicalId,
                    StringComparer.Ordinal);
        var updatedCodeNodes = new IndexedCodeNode[codeNodes.Count];
        var embeddingRequests = new List<(int Index, string SearchText)>();
        var reusedEmbeddingCount = 0;

        for (var index = 0; index < codeNodes.Count; index++)
        {
            var codeNode = codeNodes[index];
            if (persistedCodeNodesByCanonicalId is not null &&
                persistedCodeNodesByCanonicalId.TryGetValue(codeNode.CanonicalId, out var persistedCodeNode) &&
                CanReuseEmbedding(codeNode, persistedCodeNode))
            {
                updatedCodeNodes[index] = codeNode with { VectorEmbedding = persistedCodeNode.VectorEmbedding };
                reusedEmbeddingCount++;
                continue;
            }

            if (options.SkipEmbeddings)
            {
                updatedCodeNodes[index] = codeNode with { VectorEmbedding = null };
                continue;
            }

            embeddingRequests.Add((index, codeNode.SearchText));
            updatedCodeNodes[index] = codeNode;
        }

        if (embeddingRequests.Count == 0)
        {
            return new EmbeddingPopulationResult(updatedCodeNodes, reusedEmbeddingCount, 0);
        }

        var embeddings = await embeddingGenerator.GenerateBatch(
            embeddingRequests.Select(static request => request.SearchText),
            progress,
            ct);
        if (embeddings.Count != embeddingRequests.Count)
        {
            throw new InvalidOperationException("The embeddings generator returned an unexpected number of vectors.");
        }

        for (var index = 0; index < embeddingRequests.Count; index++)
        {
            var request = embeddingRequests[index];
            updatedCodeNodes[request.Index] = updatedCodeNodes[request.Index] with
            {
                VectorEmbedding = embeddings[index].Vector
            };
        }

        return new EmbeddingPopulationResult(updatedCodeNodes, reusedEmbeddingCount, embeddings.Count);
    }

    internal sealed record EmbeddingPopulationResult(
        IReadOnlyList<IndexedCodeNode> CodeNodes,
        int ReusedCount,
        int GeneratedCount);

    private static bool CanReuseEmbedding(
        IndexedCodeNode codeNode,
        IndexedCodeNode persistedCodeNode)
    {
        return persistedCodeNode.VectorEmbedding is { Length: > 0 } &&
            string.Equals(codeNode.SearchText, persistedCodeNode.SearchText, StringComparison.Ordinal) &&
            string.Equals(codeNode.BodyHash, persistedCodeNode.BodyHash, StringComparison.Ordinal);
    }
}
