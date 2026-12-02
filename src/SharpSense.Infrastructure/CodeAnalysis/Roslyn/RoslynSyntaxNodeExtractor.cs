using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using SharpSense.Domain.KnowledgeGraph.Enums;
using SharpSense.Domain.KnowledgeGraph.Nodes;
using SharpSense.Infrastructure.Storage;
using System.Collections.Concurrent;

namespace SharpSense.Infrastructure.CodeAnalysis.Roslyn;

internal sealed record NodeExtractionState(
    IRepositoryWorkspace RepositoryWorkspace,
    ConcurrentQueue<string> Diagnostics,
    IDictionary<string, CodeNode> CodeNodesByCanonicalId,
    ICollection<DeclaredSymbolContext> DeclaredSymbols);

internal static class RoslynSyntaxNodeExtractor
{
    public static SyntaxNode GetHashSyntax(SyntaxNode syntax)
    {
        // A field shares its type, modifiers and attributes with its siblings, but
        // another variable's initializer must not invalidate this field's memories.
        if (syntax is VariableDeclaratorSyntax
            {
                Parent: VariableDeclarationSyntax { Parent: BaseFieldDeclarationSyntax field } declaration
            } variable)
        {
            return field.WithDeclaration(declaration.WithVariables(SyntaxFactory.SingletonSeparatedList(variable)));
        }

        return syntax;
    }

    public static async Task ExtractSyntaxTree(
        NodeExtractionState extraction,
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
        NodeExtractionState extraction,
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
        NodeExtractionState extraction,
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

    private static (int StartLine, int EndLine) GetSourceLineRange(SyntaxNode declarationSyntax)
    {
        var lineSpan = declarationSyntax.GetLocation()
            .GetLineSpan();

        return (
            lineSpan.StartLinePosition.Line + 1,
            lineSpan.EndLinePosition.Line + 1);
    }

    private sealed record SyntaxTreeContext(
        SemanticModel SemanticModel,
        string ProjectId,
        string RelativeFilePath);
}
