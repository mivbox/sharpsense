using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using SharpSense.Domain.KnowledgeGraph.Enums;
using SharpSense.Domain.KnowledgeGraph.Nodes;
using System.Security.Cryptography;
using System.Text;

namespace SharpSense.Infrastructure.Indexing.Markdown;

internal sealed partial class MarkdownIndexer : IMarkdownIndexer
{
    private const string DocumentRootSlug = "document-root";
    private static readonly string[] _externalLinkPrefixes = ["mailto:", "tel:", "data:", "file:"];

    private static readonly MarkdownPipeline _pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .Build();

    public MarkdownIndexResult Index(
        string rawText,
        string relativeFilePath)
    {
        ArgumentNullException.ThrowIfNull(rawText);
        ArgumentException.ThrowIfNullOrWhiteSpace(relativeFilePath);

        if (string.IsNullOrWhiteSpace(rawText))
        {
            return CreateDocumentRootOnlyResult(relativeFilePath);
        }

        var markdownDocument = Markdig.Markdown.Parse(rawText, _pipeline);
        if (markdownDocument.Count == 0)
        {
            return CreateDocumentRootOnlyResult(relativeFilePath);
        }

        var lineMap = new LineMap(rawText);
        var chunkBuilders = new List<MarkdownChunkBuilder>();
        var assignedSlugs = new HashSet<string>(StringComparer.Ordinal) { DocumentRootSlug };
        var currentChunk = MarkdownChunkBuilder.CreateDocumentRoot();
        var activeHeadings = new MarkdownChunkBuilder?[7];
        activeHeadings[0] = currentChunk;

        foreach (var block in markdownDocument)
        {
            if (!TryGetBlockSpan(block, rawText.Length, out var spanStart, out var spanEnd))
            {
                continue;
            }

            var blockStartLine = lineMap.GetLineNumber(spanStart);
            var blockEndLine = lineMap.GetLineNumber(spanEnd);
            var blockText = ExtractRawText(rawText, spanStart, spanEnd);

            if (block is HeadingBlock headingBlock)
            {
                chunkBuilders.Add(currentChunk);
                currentChunk = StartHeadingChunk(
                    headingBlock,
                    activeHeadings,
                    assignedSlugs,
                    blockText,
                    relativeFilePath,
                    (spanStart, spanEnd, blockStartLine, blockEndLine));
                continue;
            }

            currentChunk.AbsorbBlock(spanStart, spanEnd, blockStartLine, blockEndLine);
            currentChunk.AddLinkTargets(ExtractLinkTargets(block, blockText, relativeFilePath));
        }

        chunkBuilders.Add(currentChunk);

        var emittedChunks = chunkBuilders
            .Select(chunk => (Chunk: chunk, Node: ToCodeNode(chunk, rawText, relativeFilePath)))
            .Where(static candidate => candidate.Node.FullyQualifiedName.EndsWith(
                    $"#{DocumentRootSlug}",
                    StringComparison.Ordinal) ||
                !string.IsNullOrWhiteSpace(candidate.Node.Summary))
            .ToArray();
        var codeNodes = emittedChunks
            .Select(static candidate => candidate.Node)
            .ToArray();
        var edges = BuildDependencyEdges(
            emittedChunks.Select(static candidate => candidate.Chunk),
            relativeFilePath);

        return new MarkdownIndexResult(codeNodes, edges);
    }

    private static MarkdownIndexResult CreateDocumentRootOnlyResult(string relativeFilePath)
        => new([ToCodeNode(MarkdownChunkBuilder.CreateDocumentRoot(), string.Empty, relativeFilePath)], []);

    private static string CreateUniqueSlug(
        string headingName,
        int startLine,
        ISet<string> assignedSlugs)
    {
        var baseSlug = Slugify(headingName);
        if (assignedSlugs.Add(baseSlug))
        {
            return baseSlug;
        }

        var slugWithLine = $"{baseSlug}-l{startLine}";
        if (assignedSlugs.Add(slugWithLine))
        {
            return slugWithLine;
        }

        var duplicateIndex = 2;
        var candidateSlug = $"{slugWithLine}-{duplicateIndex}";

        while (!assignedSlugs.Add(candidateSlug))
        {
            duplicateIndex++;
            candidateSlug = $"{slugWithLine}-{duplicateIndex}";
        }

        return candidateSlug;
    }

    private static MarkdownChunkBuilder StartHeadingChunk(
        HeadingBlock headingBlock,
        MarkdownChunkBuilder?[] activeHeadings,
        HashSet<string> assignedSlugs,
        string blockText,
        string relativeFilePath,
        (int Start, int End, int StartLine, int EndLine) span)
    {
        var level = Math.Clamp(headingBlock.Level, 1, 6);
        var parentChunk = FindParentHeading(activeHeadings, level);
        var headingName = ExtractHeadingName(headingBlock, blockText);
        var slug = CreateUniqueSlug(headingName, span.StartLine, assignedSlugs);
        var chunk = MarkdownChunkBuilder.CreateChunk(
            slug,
            parentChunk?.Slug,
            span.Start,
            span.End,
            span.StartLine,
            span.EndLine);
        chunk.AddLinkTargets(ExtractLinkTargets(headingBlock, blockText, relativeFilePath));
        activeHeadings[level] = chunk;
        Array.Clear(activeHeadings, level + 1, activeHeadings.Length - level - 1);

        return chunk;
    }

    private static MarkdownChunkBuilder? FindParentHeading(MarkdownChunkBuilder?[] activeHeadings, int level)
    {
        for (var index = level - 1; index >= 0; index--)
        {
            if (activeHeadings[index] is { } parent)
            {
                return parent;
            }
        }

        return null;
    }

    private static string Slugify(string headingName)
    {
        var builder = new StringBuilder(headingName.Length);
        var previousWasSeparator = false;

        foreach (var character in headingName.Trim()
                     .ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(character))
            {
                builder.Append(character);
                previousWasSeparator = false;
                continue;
            }

            if (previousWasSeparator)
            {
                continue;
            }

            builder.Append('-');
            previousWasSeparator = true;
        }

        return builder.ToString()
            .Trim('-') is { Length: > 0 } slug
            ? slug
            : "section";
    }

    private static string ExtractHeadingName(
        HeadingBlock headingBlock,
        string blockText)
    {
        if (headingBlock.Inline is null)
        {
            return blockText.Trim();
        }

        var builder = new StringBuilder();
        AppendInlineText(builder, headingBlock.Inline);

        return string.IsNullOrWhiteSpace(builder.ToString())
            ? blockText.Trim()
            : builder.ToString()
                .Trim();
    }

    private static void AppendInlineText(
        StringBuilder builder,
        ContainerInline containerInline)
    {
        for (var child = containerInline.FirstChild; child is not null; child = child.NextSibling)
        {
            switch (child)
            {
                case LiteralInline literalInline:
                    builder.Append(literalInline.Content.ToString());
                    break;

                case CodeInline codeInline:
                    builder.Append(codeInline.Content);
                    break;

                case LineBreakInline:
                    builder.Append(' ');
                    break;

                case ContainerInline childContainer:
                    AppendInlineText(builder, childContainer);
                    break;
            }
        }
    }

    private static bool TryGetBlockSpan(
        Block block,
        int textLength,
        out int spanStart,
        out int spanEnd)
    {
        spanStart = -1;
        spanEnd = -1;

        var span = block.Span;
        if (span.Start < 0 || span.End < span.Start || textLength == 0)
        {
            return false;
        }

        spanStart = Math.Clamp(span.Start, 0, textLength - 1);
        spanEnd = Math.Clamp(span.End, spanStart, textLength - 1);

        return true;
    }

    private static string ExtractRawText(
        string rawText,
        int spanStart,
        int spanEnd)
        => rawText.Substring(spanStart, spanEnd - spanStart + 1);

    private static CodeNode ToCodeNode(
        MarkdownChunkBuilder chunk,
        string rawText,
        string relativeFilePath)
    {
        var summary = chunk.StartIndex is null || chunk.EndIndex is null
            ? string.Empty
            : ExtractRawText(rawText, chunk.StartIndex.Value, chunk.EndIndex.Value)
                .Trim();

        return new CodeNode
        {
            CanonicalId = BuildDocumentNodeId(relativeFilePath, chunk.Slug),
            ProjectId = null,
            FullyQualifiedName = $"{relativeFilePath}#{chunk.Slug}",
            DisplayName = BuildDocumentDisplayName(relativeFilePath, chunk.Slug),
            NodeType = NodeType.Document,
            RelativeFilePath = relativeFilePath,
            StartLine = chunk.StartLine,
            EndLine = chunk.EndLine,
            Summary = summary,
            // The root represents the entire document; section memories track their own content.
            BodyHash = Convert.ToHexStringLower(
                SHA256.HashData(Encoding.UTF8.GetBytes(chunk.Slug == DocumentRootSlug ? rawText : summary)))
        };
    }

    private static string BuildDocumentDisplayName(string relativeFilePath, string slug)
    {
        var normalizedPath = relativeFilePath.Replace('\\', '/');
        if (normalizedPath.StartsWith("docs/wiki/", StringComparison.OrdinalIgnoreCase))
        {
            normalizedPath = normalizedPath["docs/wiki/".Length..];
        }
        else if (normalizedPath.StartsWith("docs/", StringComparison.OrdinalIgnoreCase))
        {
            normalizedPath = normalizedPath["docs/".Length..];
        }

        var extension = Path.GetExtension(normalizedPath);
        var pathWithoutExtension = string.IsNullOrEmpty(extension)
            ? normalizedPath
            : normalizedPath[..^extension.Length];

        return string.Equals(slug, DocumentRootSlug, StringComparison.Ordinal)
            ? pathWithoutExtension
            : $"{pathWithoutExtension}#{slug}";
    }

    private sealed class MarkdownChunkBuilder(
        string slug,
        string? parentSlug,
        int? startIndex,
        int? endIndex,
        int startLine,
        int endLine)
    {
        private readonly HashSet<string> _linkTargets = new(StringComparer.Ordinal);

        public string Slug { get; } = slug;

        public string? ParentSlug { get; } = parentSlug;

        public int? StartIndex { get; private set; } = startIndex;

        public int? EndIndex { get; private set; } = endIndex;

        public int StartLine { get; private set; } = startLine;

        public int EndLine { get; private set; } = endLine;

        public IEnumerable<string> LinkTargets => _linkTargets;

        public static MarkdownChunkBuilder CreateDocumentRoot()
            => new(DocumentRootSlug, null, null, null, 1, 1);

        public static MarkdownChunkBuilder CreateChunk(
            string slug,
            string? parentSlug,
            int startIndex,
            int endIndex,
            int startLine,
            int endLine)
            => new(slug, parentSlug, startIndex, endIndex, startLine, endLine);

        public void AbsorbBlock(
            int startIndex,
            int endIndex,
            int startLine,
            int endLine)
        {
            if (StartIndex is null)
            {
                StartIndex = startIndex;
                StartLine = startLine;
            }

            EndIndex = endIndex;
            EndLine = endLine;
        }

        public void AddLinkTargets(IEnumerable<string> linkTargets)
        {
            foreach (var linkTarget in linkTargets)
            {
                _linkTargets.Add(linkTarget);
            }
        }
    }

    private sealed class LineMap
    {
        private readonly int[] _lineStarts;

        public LineMap(string rawText)
        {
            var lineStarts = new List<int> { 0 };

            var index = 0;
            while (index < rawText.Length)
            {
                switch (rawText[index])
                {
                    case '\r' when index + 1 < rawText.Length && rawText[index + 1] == '\n':
                        lineStarts.Add(index + 2);
                        index += 2;
                        break;

                    case '\r':
                    case '\n':
                        lineStarts.Add(index + 1);
                        index++;
                        break;

                    default:
                        index++;
                        break;
                }
            }

            _lineStarts = [.. lineStarts];
        }

        public int GetLineNumber(int characterIndex)
        {
            if (characterIndex <= 0)
            {
                return 1;
            }

            var lookupIndex = Array.BinarySearch(_lineStarts, characterIndex);

            return lookupIndex >= 0 ? lookupIndex + 1 : ~lookupIndex;
        }
    }
}
