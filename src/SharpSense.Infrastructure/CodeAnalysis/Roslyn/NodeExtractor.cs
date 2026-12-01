using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpSense.Application.Shared.Diagnostics;
using SharpSense.Application.Shared.Models;
using SharpSense.Domain.KnowledgeGraph.Enums;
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
        var extraction = new ExtractionContext(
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
                declarations.Select(declaration => GetHashSyntax(declaration.DeclarationSyntax)));
        }

        var codeNodes = codeNodesByCanonicalId.Values
            .OrderBy(static codeNode => codeNode.FullyQualifiedName, StringComparer.Ordinal)
            .ThenBy(static codeNode => codeNode.CanonicalId, StringComparer.Ordinal)
            .ToArray();
        codeNodeActivity.AddTag("index.code_node.count", codeNodes.Length);

        return new NodeExtractionResult(codeNodes, declaredSymbols);
    }

    private static async Task ExtractProject(
        ExtractionContext extraction,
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

                await ExtractSyntaxTree(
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

    private static SyntaxNode GetHashSyntax(SyntaxNode syntax)
    {
        // A field shares its type, modifiers and attributes with its siblings, but
        // another variable's initializer must not invalidate this field's memories.
        if (syntax is VariableDeclaratorSyntax
            {
                Parent: VariableDeclarationSyntax { Parent: BaseFieldDeclarationSyntax field } declaration
            } variable)
        {
            return field.WithDeclaration(
                declaration.WithVariables(
                    Microsoft.CodeAnalysis.CSharp.SyntaxFactory.SingletonSeparatedList(variable)));
        }

        return syntax;
    }

    private static async Task ExtractSyntaxTree(
        ExtractionContext extraction,
        Project project,
        SyntaxTree syntaxTree,
        Compilation compilation,
        string projectId,
        CancellationToken ct)
    {
        var syntaxRoot = await syntaxTree.GetRootAsync(ct);
        var semanticModel = compilation.GetSemanticModel(syntaxTree);
        ExtractSyntaxRoot(
            extraction,
            project,
            syntaxTree,
            syntaxRoot,
            semanticModel,
            projectId);
    }

    private static void ExtractSyntaxRoot(
        ExtractionContext extraction,
        Project project,
        SyntaxTree syntaxTree,
        SyntaxNode syntaxRoot,
        SemanticModel semanticModel,
        string projectId)
    {
        var relativeFilePath = RoslynPathUtilities.GetRelativeSyntaxTreePath(
            project,
            syntaxTree,
            extraction.RepositoryWorkspace,
            extraction.Diagnostics);
        if (relativeFilePath is null)
        {
            return;
        }

        var treeContext = new SyntaxTreeContext(semanticModel, projectId, relativeFilePath);

        foreach (var syntaxNode in syntaxRoot.DescendantNodes())
        {
            switch (syntaxNode)
            {
                case TypeDeclarationSyntax typeDeclaration:
                    AddDeclaredSymbol(
                        extraction,
                        treeContext,
                        typeDeclaration,
                        semanticModel.GetDeclaredSymbol(typeDeclaration),
                        typeDeclaration is InterfaceDeclarationSyntax ? NodeType.Interface : NodeType.Class);
                    break;

                case MethodDeclarationSyntax methodDeclaration:
                    AddDeclaredSymbol(
                        extraction,
                        treeContext,
                        methodDeclaration,
                        semanticModel.GetDeclaredSymbol(methodDeclaration),
                        NodeType.Method);
                    break;

                case PropertyDeclarationSyntax propertyDeclaration:
                    AddDeclaredSymbol(
                        extraction,
                        treeContext,
                        propertyDeclaration,
                        semanticModel.GetDeclaredSymbol(propertyDeclaration),
                        NodeType.Property);
                    break;

                case FieldDeclarationSyntax fieldDeclaration:
                    foreach (var variable in fieldDeclaration.Declaration.Variables)
                    {
                        AddDeclaredSymbol(
                            extraction,
                            treeContext,
                            variable,
                            semanticModel.GetDeclaredSymbol(variable),
                            NodeType.Field);
                    }

                    break;
            }
        }
    }

    private static void AddDeclaredSymbol(
        ExtractionContext extraction,
        SyntaxTreeContext tree,
        SyntaxNode declarationSyntax,
        ISymbol? symbol,
        NodeType nodeType)
    {
        if (symbol is null)
        {
            return;
        }

        var canonicalSymbol = RoslynSymbolUtilities.Canonicalize(symbol);
        var canonicalId = RoslynSymbolUtilities.GetCanonicalId(tree.ProjectId, canonicalSymbol);
        var fullyQualifiedName = RoslynSymbolUtilities.GetFullyQualifiedName(canonicalSymbol);
        var (startLine, endLine) = GetSourceLineRange(declarationSyntax);

        // Partial declarations share an identity within their declaring project.
        // Identically named declarations in different projects remain distinct.
        if (!extraction.CodeNodesByCanonicalId.ContainsKey(canonicalId))
        {
            var summary = RoslynSymbolUtilities.ExtractSummary(declarationSyntax);
            extraction.CodeNodesByCanonicalId[canonicalId] = new CodeNode
            {
                CanonicalId = canonicalId,
                ProjectId = tree.ProjectId,
                FullyQualifiedName = fullyQualifiedName,
                DisplayName = RoslynSymbolUtilities.GetDisplayName(canonicalSymbol),
                NodeType = nodeType,
                RelativeFilePath = tree.RelativeFilePath,
                StartLine = startLine,
                EndLine = endLine,
                Summary = summary,
                SearchText = RoslynSymbolUtilities.BuildSearchText(canonicalSymbol, summary)
            };
        }

        extraction.DeclaredSymbols.Add(
            new DeclaredSymbolContext(
                canonicalId,
                tree.ProjectId,
                canonicalSymbol,
                declarationSyntax,
                tree.SemanticModel));
    }

    private sealed record ExtractionContext(
        IRepositoryWorkspace RepositoryWorkspace,
        ConcurrentQueue<string> Diagnostics,
        IDictionary<string, CodeNode> CodeNodesByCanonicalId,
        ICollection<DeclaredSymbolContext> DeclaredSymbols);

    private sealed record SyntaxTreeContext(
        SemanticModel SemanticModel,
        string ProjectId,
        string RelativeFilePath);

    private static (int StartLine, int EndLine) GetSourceLineRange(SyntaxNode declarationSyntax)
    {
        var lineSpan = declarationSyntax.GetLocation()
            .GetLineSpan();

        return (
            lineSpan.StartLinePosition.Line + 1,
            lineSpan.EndLinePosition.Line + 1);
    }
}
