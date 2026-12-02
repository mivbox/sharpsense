using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using SharpSense.Domain.KnowledgeGraph.Edges;
using SharpSense.Domain.KnowledgeGraph.Enums;

namespace SharpSense.Infrastructure.Indexing.Markdown;

internal sealed partial class MarkdownIndexer
{
    private static DependencyEdge[] BuildDependencyEdges(
        IEnumerable<MarkdownChunkBuilder> chunks,
        string relativeFilePath)
    {
        var edgeKeys = new HashSet<(string CallerId, string CalleeId, EdgeType EdgeType)>();
        var edges = new List<DependencyEdge>();

        foreach (var chunk in chunks)
        {
            var chunkId = BuildDocumentNodeId(relativeFilePath, chunk.Slug);

            if (chunk.ParentSlug is not null)
            {
                var parentId = BuildDocumentNodeId(relativeFilePath, chunk.ParentSlug);
                TryAddEdge(
                    parentId,
                    chunkId,
                    EdgeType.ParentOf,
                    edgeKeys,
                    edges);
            }

            foreach (var calleeId in chunk.LinkTargets)
            {
                TryAddEdge(
                    chunkId,
                    calleeId,
                    EdgeType.DocumentLink,
                    edgeKeys,
                    edges);
            }
        }

        return
        [
            .. edges
                .OrderBy(static edge => edge.CallerId, StringComparer.Ordinal)
                .ThenBy(static edge => edge.CalleeId, StringComparer.Ordinal)
                .ThenBy(static edge => edge.EdgeType)
        ];
    }

    private static IEnumerable<string> ExtractLinkTargets(
        Block block,
        string blockText,
        string relativeFilePath)
    {
        foreach (var linkInline in EnumerateLinkInlines(block))
        {
            if (TryNormalizeLinkTarget(linkInline, relativeFilePath, out var targetId))
            {
                yield return targetId;
            }
        }

        foreach (var rawWikiLink in EnumerateWikiLinks(block, blockText))
        {
            if (TryNormalizeWikiLinkTarget(rawWikiLink, relativeFilePath, out var targetId))
            {
                yield return targetId;
            }
        }
    }

    private static IEnumerable<LinkInline> EnumerateLinkInlines(Block block)
    {
        if (block is LeafBlock { Inline: not null } leafBlock)
        {
            foreach (var linkInline in EnumerateLinkInlines(leafBlock.Inline))
            {
                yield return linkInline;
            }
        }

        if (block is ContainerBlock containerBlock)
        {
            foreach (var childBlock in containerBlock)
            {
                foreach (var linkInline in EnumerateLinkInlines(childBlock))
                {
                    yield return linkInline;
                }
            }
        }
    }

    private static IEnumerable<LinkInline> EnumerateLinkInlines(ContainerInline containerInline)
    {
        for (var child = containerInline.FirstChild; child is not null; child = child.NextSibling)
        {
            switch (child)
            {
                case LinkInline { IsImage: false } linkInline:
                    yield return linkInline;
                    break;

                case ContainerInline childContainer:
                    foreach (var nestedLink in EnumerateLinkInlines(childContainer))
                    {
                        yield return nestedLink;
                    }

                    break;
            }
        }
    }

    private static IEnumerable<string> EnumerateWikiLinks(
        Block block,
        string blockText)
    {
        if (string.IsNullOrWhiteSpace(blockText))
        {
            yield break;
        }

        var rawText = blockText.ToCharArray();
        var blockStart = block.Span.Start;
        if (blockStart >= 0)
        {
            foreach (var span in EnumerateIgnoredWikiLinkSpans(block))
            {
                if (span.Start < 0 || span.End < span.Start)
                {
                    continue;
                }

                var relativeStart = Math.Clamp(span.Start - blockStart, 0, rawText.Length - 1);
                var relativeEnd = Math.Clamp(span.End - blockStart, relativeStart, rawText.Length - 1);

                for (var index = relativeStart; index <= relativeEnd; index++)
                {
                    rawText[index] = ' ';
                }
            }
        }

        foreach (var rawWikiLink in EnumerateWikiLinks(new string(rawText)))
        {
            yield return rawWikiLink;
        }
    }

    private static IEnumerable<string> EnumerateWikiLinks(string text)
    {
        var currentIndex = 0;
        while (currentIndex < text.Length - 1)
        {
            var startIndex = text.IndexOf("[[", currentIndex, StringComparison.Ordinal);
            if (startIndex < 0)
            {
                yield break;
            }

            var endIndex = text.IndexOf("]]", startIndex + 2, StringComparison.Ordinal);
            if (endIndex < 0)
            {
                yield break;
            }

            var rawWikiLink = text[(startIndex + 2)..endIndex].Trim();
            if (!string.IsNullOrWhiteSpace(rawWikiLink))
            {
                yield return rawWikiLink;
            }

            currentIndex = endIndex + 2;
        }
    }

    private static IEnumerable<SourceSpan> EnumerateIgnoredWikiLinkSpans(Block block)
    {
        if (block is CodeBlock)
        {
            yield return block.Span;
            yield break;
        }

        if (block is LeafBlock { Inline: not null } leafBlock)
        {
            foreach (var inline in EnumerateIgnoredWikiLinkInlines(leafBlock.Inline))
            {
                yield return inline.Span;
            }
        }

        if (block is ContainerBlock containerBlock)
        {
            foreach (var childBlock in containerBlock)
            {
                foreach (var span in EnumerateIgnoredWikiLinkSpans(childBlock))
                {
                    yield return span;
                }
            }
        }
    }

    private static IEnumerable<Inline> EnumerateIgnoredWikiLinkInlines(ContainerInline containerInline)
    {
        for (var child = containerInline.FirstChild; child is not null; child = child.NextSibling)
        {
            switch (child)
            {
                case CodeInline codeInline:
                    yield return codeInline;
                    break;

                case LinkInline linkInline:
                    yield return linkInline;
                    break;

                case ContainerInline childContainer:
                    foreach (var inline in EnumerateIgnoredWikiLinkInlines(childContainer))
                    {
                        yield return inline;
                    }

                    break;
            }
        }
    }

    private static bool TryNormalizeWikiLinkTarget(
        string rawWikiLink,
        string relativeFilePath,
        out string targetId)
    {
        targetId = string.Empty;

        if (string.IsNullOrWhiteSpace(rawWikiLink))
        {
            return false;
        }

        var aliasSeparatorIndex = rawWikiLink.IndexOf('|');
        var targetWithFragment = aliasSeparatorIndex >= 0
            ? rawWikiLink[..aliasSeparatorIndex]
            : rawWikiLink;
        if (string.IsNullOrWhiteSpace(targetWithFragment))
        {
            return false;
        }

        var fragmentSeparatorIndex = targetWithFragment.IndexOf('#');
        var rawPath = fragmentSeparatorIndex >= 0
            ? targetWithFragment[..fragmentSeparatorIndex]
            : targetWithFragment;
        var rawFragment = fragmentSeparatorIndex >= 0
            ? targetWithFragment[(fragmentSeparatorIndex + 1)..]
            : string.Empty;

        rawPath = rawPath.Trim();
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            targetId = BuildDocumentNodeId(relativeFilePath, NormalizeFragment(rawFragment));

            return true;
        }

        var normalizedPath = NormalizeWikiLinkPath(relativeFilePath, rawPath);
        if (string.IsNullOrWhiteSpace(normalizedPath))
        {
            return false;
        }

        targetId = BuildDocumentNodeId(normalizedPath, NormalizeFragment(rawFragment));

        return true;
    }

    private static bool TryNormalizeLinkTarget(
        LinkInline linkInline,
        string relativeFilePath,
        out string targetId)
    {
        targetId = string.Empty;

        if (linkInline.IsImage || string.IsNullOrWhiteSpace(linkInline.Url))
        {
            return false;
        }

        var rawTarget = linkInline.Url.Trim();
        if (IsExternalLink(rawTarget))
        {
            return false;
        }

        var queryIndex = rawTarget.IndexOf('?');
        var fragmentIndex = rawTarget.IndexOf('#');
        var pathEndIndex = queryIndex >= 0 && (fragmentIndex < 0 || queryIndex < fragmentIndex)
            ? queryIndex
            : fragmentIndex;
        var rawPath = pathEndIndex >= 0 ? rawTarget[..pathEndIndex] : rawTarget;
        var rawFragment = fragmentIndex >= 0 ? rawTarget[(fragmentIndex + 1)..] : string.Empty;

        if (string.IsNullOrWhiteSpace(rawPath))
        {
            targetId = BuildDocumentNodeId(relativeFilePath, NormalizeFragment(rawFragment));

            return true;
        }

        rawPath = Uri.UnescapeDataString(rawPath);
        if (rawPath.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || !MarkdownFileTypes.IsMarkdown(rawPath))
        {
            return false;
        }

        var normalizedPath = ResolveRelativePath(relativeFilePath, rawPath);
        if (string.IsNullOrEmpty(normalizedPath))
        {
            return false;
        }

        targetId = BuildDocumentNodeId(normalizedPath, NormalizeFragment(rawFragment));

        return true;
    }

    private static string NormalizeWikiLinkPath(
        string relativeFilePath,
        string rawPath)
    {
        var normalizedPath = rawPath.Replace('\\', '/')
            .Trim();
        if (string.IsNullOrWhiteSpace(normalizedPath) || normalizedPath.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            return string.Empty;
        }

        if (string.IsNullOrEmpty(Path.GetExtension(normalizedPath)))
        {
            normalizedPath = $"{normalizedPath}.md";
        }

        if (!MarkdownFileTypes.IsMarkdown(normalizedPath))
        {
            return string.Empty;
        }

        if (Path.IsPathRooted(normalizedPath))
        {
            return normalizedPath.TrimStart('/', '\\');
        }

        if (normalizedPath.StartsWith("./", StringComparison.Ordinal) ||
            normalizedPath.StartsWith("../", StringComparison.Ordinal))
        {
            return ResolveRelativePath(relativeFilePath, normalizedPath);
        }

        if (relativeFilePath.StartsWith("docs/wiki/", StringComparison.OrdinalIgnoreCase))
        {
            return ResolveRelativePath("docs/wiki/index.md", normalizedPath);
        }

        return ResolveRelativePath(relativeFilePath, normalizedPath);
    }

    private static void TryAddEdge(
        string callerId,
        string calleeId,
        EdgeType edgeType,
        ISet<(string CallerId, string CalleeId, EdgeType EdgeType)> edgeKeys,
        ICollection<DependencyEdge> edges)
    {
        if (!edgeKeys.Add((callerId, calleeId, edgeType)))
        {
            return;
        }

        edges.Add(
            new DependencyEdge
            {
                CallerId = callerId,
                CalleeId = calleeId,
                EdgeType = edgeType
            });
    }

    private static bool IsExternalLink(string rawTarget)
    {
        if (rawTarget.StartsWith("//", StringComparison.Ordinal))
        {
            return true;
        }

        if (rawTarget.IndexOf("://", StringComparison.Ordinal) > 1)
        {
            return true;
        }

        return _externalLinkPrefixes.Any(prefix => rawTarget.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private static string ResolveRelativePath(
        string currentFilePath,
        string targetPath)
    {
        var normalizedTargetPath = targetPath.Replace('\\', '/')
            .Trim();
        if (Path.IsPathRooted(normalizedTargetPath))
        {
            return normalizedTargetPath.TrimStart('/', '\\');
        }

        var repositoryRoot = GetSyntheticRepositoryRoot();
        var currentAbsolutePath = Path.Combine(
            repositoryRoot,
            currentFilePath.Replace(
                '/',
                Path.DirectorySeparatorChar));
        var currentDirectoryPath = Path.GetDirectoryName(currentAbsolutePath) ?? repositoryRoot;
        try
        {
            var resolvedAbsolutePath = Path.GetFullPath(
                normalizedTargetPath.Replace('/', Path.DirectorySeparatorChar),
                currentDirectoryPath);

            return Path.GetRelativePath(repositoryRoot, resolvedAbsolutePath)
                .Replace('\\', '/');
        }
        catch (Exception exception) when (exception is ArgumentException or
                                              NotSupportedException or
                                              PathTooLongException)
        {
            return string.Empty;
        }
    }

    private static string GetSyntheticRepositoryRoot()
    {
        var rootPath = Path.GetPathRoot(Environment.CurrentDirectory);
        if (string.IsNullOrWhiteSpace(rootPath))
        {
            rootPath = Path.GetFullPath(Path.DirectorySeparatorChar.ToString());
        }

        return Path.Combine(rootPath, "__sharpsense_markdown_root__");
    }

    private static string BuildDocumentNodeId(
        string relativeFilePath,
        string? fragment)
        => $"code:doc:{relativeFilePath}#{(string.IsNullOrWhiteSpace(fragment) ? DocumentRootSlug : fragment)}";

    private static string NormalizeFragment(string rawFragment)
        => string.IsNullOrWhiteSpace(rawFragment)
            ? DocumentRootSlug
            : Slugify(
                Uri.UnescapeDataString(rawFragment)
                    .Trim());
}
