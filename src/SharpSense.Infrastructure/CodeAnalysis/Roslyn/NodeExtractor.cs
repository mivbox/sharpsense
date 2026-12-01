using Microsoft.CodeAnalysis;
using SharpSense.Application.Shared.Diagnostics;
using SharpSense.Application.Shared.Models;
using SharpSense.Domain.KnowledgeGraph.Nodes;
using SharpSense.Infrastructure.Storage;
using System.Collections.Concurrent;

namespace SharpSense.Infrastructure.CodeAnalysis.Roslyn;

internal static class NodeExtractor
{
    public static async Task<NodeExtractionResult> Extract(
        IReadOnlyList<Project> orderedProjects,
        IRepositoryWorkspace repositoryWorkspace,
        IReadOnlyDictionary<ProjectId, string> projectIds,
        ConcurrentQueue<string> diagnostics,
        IProgress<IndexingProgress>? progress,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(orderedProjects);
        ArgumentNullException.ThrowIfNull(repositoryWorkspace);
        ArgumentNullException.ThrowIfNull(projectIds);
        ArgumentNullException.ThrowIfNull(diagnostics);

        using var codeNodeActivity = SharpSenseTraceSpan.Start("roslyn.build-code-nodes");
        var codeNodesByCanonicalId = new Dictionary<string, CodeNode>(StringComparer.Ordinal);
        var declaredSymbols = new List<DeclaredSymbolContext>();
        var extraction = new NodeExtractionState(
            repositoryWorkspace,
            diagnostics,
            codeNodesByCanonicalId,
            declaredSymbols);

        for (var projectIndex = 0; projectIndex < orderedProjects.Count; projectIndex++)
        {
            var project = orderedProjects[projectIndex];
            var currentCount = projectIndex + 1;
            progress?.Report(
                new IndexingProgress(
                    $"Parsing {project.Name}...",
                    currentCount,
                    orderedProjects.Count));

            await ExtractProject(
                extraction,
                project,
                currentCount,
                orderedProjects.Count,
                projectIds,
                ct);
        }

        foreach (var declarations in declaredSymbols.GroupBy(declaration => declaration.NodeId, StringComparer.Ordinal))
        {
            codeNodesByCanonicalId[declarations.Key].BodyHash = RoslynSymbolUtilities.ComputeBodyHash(
                declarations.Select(declaration
                    => RoslynSyntaxNodeExtractor.GetHashSyntax(declaration.DeclarationSyntax)));
        }

        var codeNodes = codeNodesByCanonicalId.Values
            .OrderBy(static codeNode => codeNode.FullyQualifiedName, StringComparer.Ordinal)
            .ThenBy(static codeNode => codeNode.CanonicalId, StringComparer.Ordinal)
            .ToArray();
        codeNodeActivity.AddTag("index.code_node.count", codeNodes.Length);

        return new NodeExtractionResult(codeNodes, declaredSymbols);
    }

    private static async Task ExtractProject(
        NodeExtractionState extraction,
        Project project,
        int currentCount,
        int totalProjects,
        IReadOnlyDictionary<ProjectId, string> projectIds,
        CancellationToken ct)
    {
        using var projectActivity = SharpSenseTraceSpan.Start("roslyn.parse-project");
        projectActivity.AddTag("project.name", project.Name);
        projectActivity.AddTag("project.language", project.Language);
        projectActivity.AddTag("project.index", currentCount);
        projectActivity.AddTag("project.total", totalProjects);

        if (!projectIds.TryGetValue(project.Id, out var projectId))
        {
            projectActivity.AddTag("project.skipped", true);

            return;
        }

        if (!string.Equals(project.Language, LanguageNames.CSharp, StringComparison.Ordinal))
        {
            projectActivity.AddTag("project.skipped", true);
            projectActivity.AddTag("project.skip_reason", "unsupported-language");

            return;
        }

        try
        {
            var compilation = await project.GetCompilationAsync(ct);
            if (compilation is null)
            {
                extraction.Diagnostics.Enqueue($"Unable to create a compilation for project '{project.Name}'.");

                return;
            }

            var syntaxTrees = compilation.SyntaxTrees
                .OrderBy(static syntaxTree => syntaxTree.FilePath, StringComparer.Ordinal)
                .ToArray();
            var codeNodeCountBeforeProject = extraction.CodeNodesByCanonicalId.Count;

            projectActivity.AddTag("project.document.count", syntaxTrees.Length);

            foreach (var syntaxTree in syntaxTrees)
            {
                ct.ThrowIfCancellationRequested();

                await RoslynSyntaxNodeExtractor.ExtractSyntaxTree(
                    extraction,
                    project,
                    syntaxTree,
                    compilation,
                    projectId,
                    ct);
            }

            projectActivity.AddTag(
                "project.code_node.count",
                extraction.CodeNodesByCanonicalId.Count - codeNodeCountBeforeProject);
        }
        catch (Exception ex)
        {
            projectActivity.RecordExceptionAndErrorStatus(ex);
            throw;
        }
    }
}
