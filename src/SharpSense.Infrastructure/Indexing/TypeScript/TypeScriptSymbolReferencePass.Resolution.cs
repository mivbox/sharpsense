using SharpSense.Application.Indexing.Models;
using SharpSense.Domain.KnowledgeGraph.Enums;
using SharpSense.TypeScript.Parsing.Abstractions;
using SharpSense.TypeScript.Parsing.Models;

namespace SharpSense.Infrastructure.Indexing.TypeScript;

internal sealed partial class TypeScriptSymbolReferencePass
{
    private static Dictionary<string, Dictionary<string, string>> BuildClassFieldTypeBindings(
        IndexedCodeNode[] fileCodeNodes,
        TypeScriptPassContext context,
        Dictionary<string, string> localSymbols,
        Dictionary<string, ResolvedLocalImportBinding> localImports,
        Dictionary<string, IndexedCodeNode> codeNodesById)
    {
        var bindings = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var codeNode in fileCodeNodes)
        {
            if (codeNode.NodeType != NodeType.Class ||
                !context.DeclarationNodes.TryGetValue(codeNode.CanonicalId, out var declaration) ||
                declaration is not IClassLikeDeclaration { Members: { } members })
            {
                continue;
            }

            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var property in members.OfType<PropertyDeclaration>())
            {
                var fieldName = TypeScriptSyntax.GetName(property.Name);
                if (string.IsNullOrWhiteSpace(fieldName))
                {
                    continue;
                }

                var resolvedType = ResolveTypeIdFromAnnotationOrInitializer(
                    property.Type,
                    property.Initializer,
                    localSymbols,
                    localImports,
                    codeNodesById,
                    existingBindings: null);
                if (resolvedType is not null)
                {
                    fields[fieldName] = resolvedType;
                }
            }

            if (fields.Count > 0)
            {
                bindings[codeNode.CanonicalId] = fields;
            }
        }

        return bindings;
    }

    private static Dictionary<string, Dictionary<string, string>> BuildVariableTypeBindings(
        IndexedCodeNode[] fileCodeNodes,
        TypeScriptPassContext context,
        Dictionary<string, string> localSymbols,
        Dictionary<string, ResolvedLocalImportBinding> localImports,
        Dictionary<string, IndexedCodeNode> codeNodesById)
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var canonicalId in fileCodeNodes.Select(static codeNode => codeNode.CanonicalId))
        {
            if (!context.DeclarationNodes.TryGetValue(canonicalId, out var declaration))
            {
                continue;
            }

            var vars = CollectDeclarationVariableTypes(
                declaration,
                localSymbols,
                localImports,
                codeNodesById,
                context.CancellationToken);
            if (vars.Count > 0)
            {
                result[canonicalId] = vars;
            }
        }

        return result;
    }

    private static Dictionary<string, string> CollectDeclarationVariableTypes(
        INode declaration,
        Dictionary<string, string> localSymbols,
        Dictionary<string, ResolvedLocalImportBinding> localImports,
        Dictionary<string, IndexedCodeNode> codeNodesById,
        CancellationToken ct)
    {
        var vars = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var descendant in declaration.DescendantsAndSelf(ct))
        {
            switch (descendant)
            {
                case ParameterDeclaration { Name: Identifier { Text: { } paramName }, Type: { } paramType }:
                    if (ResolveTypeIdFromTypeNode(paramType, localSymbols, localImports, codeNodesById) is
                        {
                        } paramResolved)
                    {
                        vars.TryAdd(paramName, paramResolved);
                    }

                    break;

                case VariableDeclaration { Name: Identifier { Text: { } varName } } variable:
                    if (ResolveTypeIdFromAnnotationOrInitializer(
                            variable.Type,
                            variable.Initializer,
                            localSymbols,
                            localImports,
                            codeNodesById,
                            vars) is { } varResolved)
                    {
                        vars[varName] = varResolved;
                    }

                    break;
            }
        }

        return vars;
    }

    private static string? ResolveTypeIdFromAnnotationOrInitializer(
        ITypeNode? typeAnnotation,
        IExpression? initializer,
        Dictionary<string, string> localSymbols,
        Dictionary<string, ResolvedLocalImportBinding> localImports,
        Dictionary<string, IndexedCodeNode> codeNodesById,
        Dictionary<string, string>? existingBindings)
    {
        if (ResolveTypeIdFromTypeNode(typeAnnotation, localSymbols, localImports, codeNodesById) is { } annotated)
        {
            return annotated;
        }

        var unwrapped = UnwrapExpression(initializer);
        return unwrapped switch
        {
            NewExpression { Expression: Identifier { Text: { } className } }
                => ResolveSingleTypeTarget(className, localSymbols, localImports, codeNodesById),
            CallExpression { TypeArguments: { Count: 1 } typeArgs } call when IsUseRefCall(call)
                => ResolveTypeIdFromTypeNode(typeArgs[0], localSymbols, localImports, codeNodesById),
            PropertyAccessExpression { Name.Text: "current" } currentAccess
                when existingBindings is not null &&
                UnwrapExpression(currentAccess.Expression) is Identifier { Text: { } refName } &&
                existingBindings.TryGetValue(refName, out var refTypeId)
                => refTypeId,
            _ => null
        };
    }

    private static bool IsUseRefCall(CallExpression call)
        => UnwrapExpression(call.Expression) switch
        {
            Identifier { Text: "useRef" } => true,
            PropertyAccessExpression { Name.Text: "useRef" } => true,
            _ => false
        };

    private static string? ResolveTypeIdFromTypeNode(
        ITypeNode? typeNode,
        Dictionary<string, string> localSymbols,
        Dictionary<string, ResolvedLocalImportBinding> localImports,
        Dictionary<string, IndexedCodeNode> codeNodesById)
    {
        switch (typeNode)
        {
            case TypeReferenceNode { TypeName: Identifier { Text: { } typeName } }:
                return ResolveSingleTypeTarget(typeName, localSymbols, localImports, codeNodesById);

            case ParenthesizedTypeNode { Type: { } inner }:
                return ResolveTypeIdFromTypeNode(inner, localSymbols, localImports, codeNodesById);

            case UnionTypeNode { Types: { Count: > 0 } members }:
                foreach (var member in members)
                {
                    if (ResolveTypeIdFromTypeNode(member, localSymbols, localImports, codeNodesById) is { } match)
                    {
                        return match;
                    }
                }

                return null;

            default:
                return null;
        }
    }

    private static string? ResolveSingleTypeTarget(
        string name,
        Dictionary<string, string> localSymbols,
        Dictionary<string, ResolvedLocalImportBinding> localImports,
        Dictionary<string, IndexedCodeNode> codeNodesById)
    {
        foreach (var candidateId in ResolveIdentifierTargets(name, localSymbols, localImports, codeNodesById))
        {
            if (codeNodesById.TryGetValue(candidateId, out var node) &&
                node.NodeType is NodeType.Class or NodeType.Interface)
            {
                return candidateId;
            }
        }

        return null;
    }

    private static IEnumerable<string> ResolveExpressionTargets(
        INode expression,
        TypeScriptPassContext context,
        Dictionary<string, string> localSymbols,
        Dictionary<string, ResolvedLocalImportBinding> localImports,
        Dictionary<string, IndexedCodeNode> codeNodesById)
    {
        var unwrapped = UnwrapExpression(expression);
        if (unwrapped is Identifier { Text: { } name })
        {
            return ResolveIdentifierTargets(name, localSymbols, localImports, codeNodesById);
        }

        if (unwrapped is PropertyAccessExpression { Name.Text: { } exportName } access &&
            UnwrapExpression(access.Expression) is Identifier { Text: { } ns } &&
            localImports.TryGetValue(ns, out var binding) &&
            binding.IsNamespaceImport &&
            context.ExportsByFile.TryGetValue(binding.TargetRelativePath, out var exports) &&
            exports.TryGetValue(exportName, out var exportedId) &&
            codeNodesById.ContainsKey(exportedId))
        {
            return [exportedId];
        }

        return [];
    }

    private static IEnumerable<string> ResolveIdentifierTargets(
        string name,
        Dictionary<string, string> localSymbols,
        Dictionary<string, ResolvedLocalImportBinding> localImports,
        Dictionary<string, IndexedCodeNode> codeNodesById)
    {
        if (localSymbols.TryGetValue(name, out var localId) && codeNodesById.ContainsKey(localId))
        {
            return [localId];
        }

        if (localImports.TryGetValue(name, out var binding) && !binding.IsNamespaceImport)
        {
            return binding.TargetNodeIds.Where(codeNodesById.ContainsKey);
        }

        return [];
    }

    private static Dictionary<string, string> BuildLocalSymbols(
        string filePath,
        IndexedCodeNode[] fileCodeNodes,
        Dictionary<string, string> ownerByMemberId,
        TypeScriptPassContext context)
    {
        var symbols = new Dictionary<string, string>(StringComparer.Ordinal);
        if (context.ExportsByFile.TryGetValue(filePath, out var exports))
        {
            foreach (var (exportName, canonicalId) in exports)
            {
                if (exportName != "default")
                {
                    symbols.TryAdd(exportName, canonicalId);
                }
            }
        }

        foreach (var node in fileCodeNodes)
        {
            if (ownerByMemberId.ContainsKey(node.CanonicalId))
            {
                continue;
            }

            var displayName = node.DisplayName.EndsWith("()", StringComparison.Ordinal)
                ? node.DisplayName[..^2]
                : node.DisplayName;
            if (!string.IsNullOrWhiteSpace(displayName) && displayName != "default")
            {
                symbols.TryAdd(displayName, node.CanonicalId);
            }
        }

        return symbols;
    }

    private static Dictionary<string, Dictionary<string, string>> BuildMembersByOwnerId(
        TypeScriptPassContext context,
        Dictionary<string, IndexedCodeNode> codeNodesById)
    {
        var map = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        foreach (var (parentId, memberId) in context.ParentEdges)
        {
            if (!codeNodesById.ContainsKey(parentId) || !codeNodesById.TryGetValue(memberId, out var memberNode))
            {
                continue;
            }

            var shortName = ExtractMemberShortName(memberNode.DisplayName);
            if (string.IsNullOrWhiteSpace(shortName))
            {
                continue;
            }

            if (!map.TryGetValue(parentId, out var members))
            {
                members = new Dictionary<string, string>(StringComparer.Ordinal);
                map[parentId] = members;
            }

            if (!members.TryGetValue(shortName, out var existingId) ||
                codeNodesById[existingId].NodeType != NodeType.Method && memberNode.NodeType == NodeType.Method)
            {
                members[shortName] = memberId;
            }
        }

        return map;
    }

    private static Dictionary<string, string> BuildOwnerByMemberId(
        TypeScriptPassContext context,
        Dictionary<string, IndexedCodeNode> codeNodesById)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (parentId, memberId) in context.ParentEdges)
        {
            if (codeNodesById.ContainsKey(parentId) && codeNodesById.ContainsKey(memberId))
            {
                map.TryAdd(memberId, parentId);
            }
        }

        return map;
    }

    private static string ExtractMemberShortName(string displayName)
    {
        var trimmed = displayName;
        var bracketIndex = trimmed.IndexOf(" [", StringComparison.Ordinal);
        if (bracketIndex >= 0)
        {
            trimmed = trimmed[..bracketIndex];
        }

        if (trimmed.EndsWith("()", StringComparison.Ordinal))
        {
            trimmed = trimmed[..^2];
        }

        var dotIndex = trimmed.LastIndexOf('.');

        return dotIndex >= 0 ? trimmed[(dotIndex + 1)..] : trimmed;
    }

    private static string? ResolveOwningClassId(
        string callerId,
        Dictionary<string, string> ownerByMemberId,
        Dictionary<string, IndexedCodeNode> codeNodesById)
    {
        if (ownerByMemberId.TryGetValue(callerId, out var ownerId))
        {
            return ownerId;
        }

        return codeNodesById.TryGetValue(callerId, out var node) && node.NodeType == NodeType.Class
            ? callerId
            : null;
    }

    private static bool TryResolveMember(
        Dictionary<string, Dictionary<string, string>> membersByOwnerId,
        string ownerId,
        string memberName,
        out string memberId)
    {
        if (membersByOwnerId.TryGetValue(ownerId, out var members) && members.TryGetValue(memberName, out var resolved))
        {
            memberId = resolved;

            return true;
        }

        memberId = string.Empty;

        return false;
    }

    private static IndexedCodeNode? FindEnclosingCaller(
        INode target,
        IndexedCodeNode[] fileCodeNodes,
        TypeScriptPassContext context)
        => fileCodeNodes.FirstOrDefault(codeNode =>
            context.DeclarationNodes[codeNode.CanonicalId].Pos <= target.Pos &&
            context.DeclarationNodes[codeNode.CanonicalId].End >= target.End);

    private static bool IsThisExpression(INode? node)
        => node is ThisExpression or { Kind: SyntaxKind.ThisKeyword };

    private static INode? UnwrapExpression(INode? node)
    {
        while (node is ParenthesizedExpression or NonNullExpression or AsExpression)
        {
            node = node switch
            {
                ParenthesizedExpression parenthesized => parenthesized.Expression,
                NonNullExpression nonNull => nonNull.Expression,
                AsExpression asExpression => asExpression.Expression,
                _ => node
            };
        }

        return node;
    }

    private static void AddEdge(
        TypeScriptPassContext context,
        string callerId,
        string calleeId,
        EdgeType edgeType,
        HashSet<(string CallerId, string CalleeId, EdgeType EdgeType)> seenEdges)
    {
        if (string.Equals(callerId, calleeId, StringComparison.Ordinal))
        {
            return;
        }

        if (seenEdges.Add((callerId, calleeId, edgeType)))
        {
            context.Edges.Add(new IndexedDependency(callerId, calleeId, edgeType));
        }
    }
}
