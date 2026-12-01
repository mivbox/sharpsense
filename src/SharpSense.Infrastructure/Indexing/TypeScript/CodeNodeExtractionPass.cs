using SharpSense.Application.Indexing.Models;
using SharpSense.Domain.KnowledgeGraph.Enums;
using SharpSense.TypeScript.Parsing.Abstractions;
using SharpSense.TypeScript.Parsing.Models;
using System.Security.Cryptography;
using System.Text;

namespace SharpSense.Infrastructure.Indexing.TypeScript;

/// <summary>Indexes exported declarations and members; export aliases reference their original declaration.</summary>
internal sealed partial class CodeNodeExtractionPass : ITypeScriptExtractionPass
{
    public void Execute(TypeScriptPassContext context)
    {
        foreach (var file in context.ParsedFiles)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            ProcessFile(context, file);
        }
    }

    private static void ProcessFile(TypeScriptPassContext context, TypeScriptParsedFile file)
    {
        var path = file.DiscoveredFile.RelativeFilePath;
        var exports = context.ExportsByFile[path] = new(StringComparer.Ordinal);
        var declarations = CollectDeclarations(file, context.CancellationToken);
        var importedBindings = ReadImportedBindings(file.RootNode);
        var statements = file.RootNode.Statements ?? [];

        foreach (var statement in statements)
        {
            ProcessStatement(context, file, statement, declarations, importedBindings, exports);
        }
    }

    private static Dictionary<string, Declaration> CollectDeclarations(
        TypeScriptParsedFile file,
        CancellationToken ct)
    {
        var declarations = new Dictionary<string, Declaration>(StringComparer.Ordinal);
        foreach (var declaration in ReadDeclarations(file.RootNode.Statements ?? [], file, ct))
        {
            // TypeScript has separate type and value namespaces. The graph keeps one symbol
            // identity, so a value declaration owns its body and outgoing calls.
            if (!declarations.TryGetValue(declaration.Name, out var existing) ||
                PreferDeclaration(declaration.Node, existing.Node))
            {
                declarations[declaration.Name] = declaration;
            }
        }

        return declarations;
    }

    private static void ProcessStatement(
        TypeScriptPassContext context,
        TypeScriptParsedFile file,
        INode statement,
        Dictionary<string, Declaration> declarations,
        Dictionary<string, (string Source, string? ImportedName)> importedBindings,
        Dictionary<string, string> exports)
    {
        var path = file.DiscoveredFile.RelativeFilePath;
        if (statement is ExportDeclaration export)
        {
            if (TypeScriptSyntax.GetModuleSpecifier(export) is { } source)
            {
                AddReExports(context, path, export, source);
            }
            else if (export.ExportClause is NamedExports clause)
            {
                foreach (var specifier in clause.Elements)
                {
                    var local = TypeScriptSyntax.GetName(specifier.PropertyName ?? specifier.Name);
                    var alias = TypeScriptSyntax.GetName(specifier.Name);
                    AddNamedExport(context, file, local, alias, declarations, importedBindings, exports);
                }
            }

            return;
        }

        if (statement is ExportAssignment { IsExportEquals: false, Expression: { } value })
        {
            if (value is Identifier identifier)
            {
                AddNamedExport(context, file, identifier.Text, "default", declarations, importedBindings, exports);
            }
            else if (IsFunction(value))
            {
                exports["default"] = AddNode(
                    context,
                    file,
                    new NodeDeclaration(
                        value,
                        "default",
                        FunctionKind(file, "default", value, context.CancellationToken),
                        statement,
                        IsTopLevel: true));
            }

            return;
        }

        if (!statement.HasModifier(SyntaxKind.ExportKeyword))
        {
            return;
        }

        foreach (var declaration in ReadDeclarations([statement], file, context.CancellationToken))
        {
            var selected = declarations.GetValueOrDefault(declaration.Name, declaration);
            var id = AddNode(
                context,
                file,
                new NodeDeclaration(
                    selected.Node,
                    selected.Name,
                    selected.Kind,
                    statement,
                    IsTopLevel: true));
            exports[statement.HasModifier(SyntaxKind.DefaultKeyword) ? "default" : selected.Name] = id;
            AddMembers(context, file, selected, id);
        }
    }

    private static void AddNamedExport(
        TypeScriptPassContext context,
        TypeScriptParsedFile file,
        string? local,
        string? alias,
        Dictionary<string, Declaration> declarations,
        Dictionary<string, (string Source, string? ImportedName)> importedBindings,
        Dictionary<string, string> exports)
    {
        if (local is null || alias is null)
        {
            return;
        }

        if (declarations.TryGetValue(local, out var declaration))
        {
            exports[alias] = AddNode(
                context,
                file,
                new NodeDeclaration(
                    declaration.Node,
                    declaration.Name,
                    declaration.Kind,
                    declaration.Node,
                    IsTopLevel: true));
            AddMembers(context, file, declaration, exports[alias]);
        }
        else if (importedBindings.TryGetValue(local, out var imported))
        {
            context.ReExports.Add(
                new(file.DiscoveredFile.RelativeFilePath, imported.Source, imported.ImportedName, alias));
        }
    }

    private static Dictionary<string, (string Source, string? ImportedName)> ReadImportedBindings(SourceFile root)
    {
        var bindings = new Dictionary<string, (string Source, string? ImportedName)>(StringComparer.Ordinal);
        foreach (var import in (root.Statements ?? []).OfType<ImportDeclaration>())
        {
            if (TypeScriptSyntax.GetModuleSpecifier(import) is not { } source)
            {
                continue;
            }

            foreach (var binding in TypeScriptSyntax.ReadImports(import))
            {
                bindings[binding.LocalName] =
                    (source, binding.IsNamespaceImport ? null : binding.ExportName ?? "default");
            }
        }

        return bindings;
    }

    private static IEnumerable<Declaration> ReadDeclarations(
        IEnumerable<INode> nodes,
        TypeScriptParsedFile file,
        CancellationToken ct)
    {
        foreach (var node in nodes)
        {
            ct.ThrowIfCancellationRequested();
            if (node is VariableStatement statement)
            {
                foreach (var variableDeclaration in ReadVariableDeclarations(statement, file, ct))
                {
                    yield return variableDeclaration;
                }

                continue;
            }

            if (TryCreateDeclaration(node, file, ct) is { } declaration)
            {
                yield return declaration;
            }
        }
    }

    private static IEnumerable<Declaration> ReadVariableDeclarations(
        VariableStatement statement,
        TypeScriptParsedFile file,
        CancellationToken ct)
    {
        foreach (var variable in statement.DeclarationList.Declarations ?? [])
        {
            if (variable.Name is not Identifier { Text: { } name })
            {
                continue;
            }

            var kind = variable.Initializer is { } value && IsFunction(value)
                ? FunctionKind(file, name, value, ct)
                : NodeType.Field;
            yield return new(name, variable, kind);
        }
    }

    private static Declaration? TryCreateDeclaration(
        INode node,
        TypeScriptParsedFile file,
        CancellationToken ct)
    {
        var declarationName = TypeScriptSyntax.GetName((node as IHasNameProperty)?.Name) ?? "default";
        var kind = node switch
        {
            FunctionDeclaration => FunctionKind(file, declarationName, node, ct),
            ClassDeclaration or ClassExpression or EnumDeclaration => NodeType.Class,
            InterfaceDeclaration or TypeAliasDeclaration => NodeType.Interface,
            _ => (NodeType?)null
        };

        return kind is null ? null : new Declaration(declarationName, node, kind.Value);
    }

    private static void AddMembers(
        TypeScriptPassContext context,
        TypeScriptParsedFile file,
        Declaration declaration,
        string parentId)
    {
        foreach (var member in GetDeclarationMembers(declaration.Node))
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (TryDescribeMember(member) is not { } descriptor)
            {
                continue;
            }

            var id = AddNode(
                context,
                file,
                new NodeDeclaration(
                    member,
                    $"{declaration.Name}.{descriptor.Name}",
                    descriptor.Kind,
                    member,
                    descriptor.MemberKind));
            if (context.ParentEdges.Add((parentId, id)))
            {
                context.Edges.Add(new(parentId, id, EdgeType.ParentOf));
            }
        }
    }

    private static IEnumerable<INode> GetDeclarationMembers(INode declarationNode)
        => declarationNode switch
        {
            IClassLikeDeclaration { Members: { } values } => values,
            InterfaceDeclaration { Members: { } values } => values,
            EnumDeclaration { Members: { } values } => values,
            _ => []
        };

    private static (string Name, NodeType Kind, string? MemberKind)? TryDescribeMember(INode member)
    {
        var name = member is ConstructorDeclaration
            ? "constructor"
            : TypeScriptSyntax.GetName((member as IHasNameProperty)?.Name);
        var kind = ClassifyMemberKind(member);
        if (name is null || kind is null)
        {
            return null;
        }

        return (name, kind.Value, ResolveMemberModifier(member));
    }

    private static NodeType? ClassifyMemberKind(INode member)
        => member switch
        {
            MethodDeclaration or MethodSignature or ConstructorDeclaration => NodeType.Method,
            PropertyDeclaration or PropertySignature or GetAccessorDeclaration or SetAccessorDeclaration => NodeType
                .Property,
            EnumMember { Initializer: not null } => NodeType.Field,
            _ => null
        };

    private static string? ResolveMemberModifier(INode member)
    {
        var accessor = member.Kind switch
        {
            SyntaxKind.GetAccessor => "get",
            SyntaxKind.SetAccessor => "set",
            _ => null
        };

        return (member.HasModifier(SyntaxKind.StaticKeyword), accessor) switch
        {
            (true, not null) => $"static:{accessor}",
            (true, null) => "static",
            (false, not null) => accessor,
            _ => null
        };
    }

    private static string AddNode(
        TypeScriptPassContext context,
        TypeScriptParsedFile file,
        NodeDeclaration declaration)
    {
        var node = declaration.Node;
        var name = declaration.Name;
        var kind = declaration.Kind;
        var documentationNode = declaration.DocumentationNode;
        var memberKind = declaration.MemberKind;
        var isTopLevel = declaration.IsTopLevel;
        var path = file.DiscoveredFile.RelativeFilePath;
        var projectId = context.ProjectIdByFilePath.GetValueOrDefault(path);
        var id = TypeScriptNodeIdentity.CreateCanonicalId(path, name) +
            (memberKind is null ? string.Empty : $":{memberKind}");
        var hasExisting = context.CodeNodeIndexes.TryGetValue(id, out var existingIndex);
        if (hasExisting)
        {
            var existing = context.DeclarationNodes[id];
            if (!TypeScriptSyntax.HasBody(node) || TypeScriptSyntax.HasBody(existing))
            {
                if (isTopLevel && projectId is not null && context.ParentEdges.Add((projectId, id)))
                {
                    context.Edges.Add(new(projectId, id, EdgeType.ParentOf));
                }

                return id;
            }
        }

        var symbolName = memberKind is null ? name : $"{name} [{memberKind}]";
        var display = TypeScriptNodeIdentity.CreateDisplayName(symbolName, kind);
        var summary = ReadDocumentation(file, documentationNode);
        var signatureContext = ExtractSignatureContext(node, file.SyntaxTree);
        var start = TypeScriptSyntax.GetDeclarationStart(file.SyntaxTree, node);
        var declarationText = file.SourceText[start..(node.End ?? file.SourceText.Length)];
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(declarationText)))
            .ToLowerInvariant();
        context.DeclarationNodes[id] = node;
        var codeNode = new IndexedCodeNode(
            id,
            projectId,
            TypeScriptNodeIdentity.CreateFullyQualifiedName(path, symbolName),
            display,
            kind,
            path,
            file.SyntaxTree.GetPosition(start).Line,
            file.SyntaxTree.GetPosition(node.End ?? file.SourceText.Length).Line,
            summary,
            TypeScriptNodeIdentity.CreateSearchText(display, summary, path, signatureContext),
            hash);
        if (hasExisting)
        {
            // Method overloads share one symbol; the implementation owns location, hash and calls.
            context.CodeNodes[existingIndex] = codeNode;
        }
        else
        {
            context.CodeNodeIndexes.Add(id, context.CodeNodes.Count);
            context.CodeNodes.Add(codeNode);
        }

        if (isTopLevel && projectId is not null && context.ParentEdges.Add((projectId, id)))
        {
            context.Edges.Add(new(projectId, id, EdgeType.ParentOf));
        }

        return id;
    }

    private static NodeType FunctionKind(
        TypeScriptParsedFile file,
        string name,
        INode node,
        CancellationToken ct)
        => file.DiscoveredFile.RelativeFilePath.EndsWith(".tsx", StringComparison.OrdinalIgnoreCase) &&
            (name == "default" || name.Length > 0 && char.IsUpper(name[0])) &&
            node.DescendantsAndSelf(ct).Any(child => child is JsxElement or JsxSelfClosingElement or JsxFragment)
                ? NodeType.Component
                : NodeType.Method;

    private static bool IsFunction(INode node) => node is ArrowFunction or FunctionExpression or FunctionDeclaration;

    private static bool PreferDeclaration(INode candidate, INode existing)
    {
        var candidateIsTypeOnly = candidate is InterfaceDeclaration or TypeAliasDeclaration;
        var existingIsTypeOnly = existing is InterfaceDeclaration or TypeAliasDeclaration;
        if (candidateIsTypeOnly != existingIsTypeOnly)
        {
            return !candidateIsTypeOnly;
        }

        // Prefer an implementation over an overload signature with the same symbol name.
        return TypeScriptSyntax.HasBody(candidate) || !TypeScriptSyntax.HasBody(existing);
    }

    private sealed record Declaration(
        string Name,
        INode Node,
        NodeType Kind);

    private readonly record struct NodeDeclaration(
        INode Node,
        string Name,
        NodeType Kind,
        INode DocumentationNode,
        string? MemberKind = null,
        bool IsTopLevel = false);
}
