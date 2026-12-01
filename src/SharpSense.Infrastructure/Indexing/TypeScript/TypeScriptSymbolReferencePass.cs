using SharpSense.Application.Indexing.Models;
using SharpSense.Domain.KnowledgeGraph.Enums;
using SharpSense.TypeScript.Parsing.Abstractions;
using SharpSense.TypeScript.Parsing.Models;

namespace SharpSense.Infrastructure.Indexing.TypeScript;

/// <summary>
/// Extracts syntax-level symbol calls, JSX component renders, instantiations, and heritage edges
/// from parsed TypeScript/TSX declarations using local declarations, resolved imports, and
/// lightweight receiver type annotations (including <c>new</c> and <c>useRef&lt;T&gt;</c>).
/// </summary>
internal sealed partial class TypeScriptSymbolReferencePass : ITypeScriptExtractionPass
{
    public void Execute(TypeScriptPassContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var codeNodesById = context.CodeNodes
            .ToDictionary(static node => node.CanonicalId, StringComparer.Ordinal);
        var membersByOwnerId = BuildMembersByOwnerId(context, codeNodesById);
        var ownerByMemberId = BuildOwnerByMemberId(context, codeNodesById);
        var codeNodesByFile = context.CodeNodes.ToLookup(static node => node.RelativeFilePath, StringComparer.Ordinal);
        var seenEdges = context.Edges
            .Select(static edge => (edge.CallerId, edge.CalleeId, edge.EdgeType))
            .ToHashSet();

        foreach (var parsedFile in context.ParsedFiles)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var filePath = parsedFile.DiscoveredFile.RelativeFilePath;
            var fileCodeNodes = codeNodesByFile[filePath]
                .Where(codeNode => context.DeclarationNodes.ContainsKey(codeNode.CanonicalId))
                .OrderBy(codeNode => context.DeclarationNodes[codeNode.CanonicalId].End -
                    context.DeclarationNodes[codeNode.CanonicalId].Pos)
                .ThenBy(static codeNode => codeNode.StartLine)
                .ToArray();
            if (fileCodeNodes.Length == 0)
            {
                continue;
            }

            var localSymbols = BuildLocalSymbols(filePath, fileCodeNodes, ownerByMemberId, context);
            var localImports = context.LocalImportsByFile.GetValueOrDefault(filePath) ??
                new Dictionary<string, ResolvedLocalImportBinding>(StringComparer.Ordinal);
            var fieldTypesByClassId = BuildClassFieldTypeBindings(
                fileCodeNodes,
                context,
                localSymbols,
                localImports,
                codeNodesById);
            var variableTypesByCallerId = BuildVariableTypeBindings(
                fileCodeNodes,
                context,
                localSymbols,
                localImports,
                codeNodesById);
            var fileContext = new FileReferenceContext
            {
                Pass = context,
                FileCodeNodes = fileCodeNodes,
                LocalSymbols = localSymbols,
                LocalImports = localImports,
                MembersByOwnerId = membersByOwnerId,
                OwnerByMemberId = ownerByMemberId,
                FieldTypesByClassId = fieldTypesByClassId,
                VariableTypesByCallerId = variableTypesByCallerId,
                CodeNodesById = codeNodesById,
                SeenEdges = seenEdges
            };

            EmitHeritageEdges(fileContext);

            foreach (var node in parsedFile.RootNode.DescendantsAndSelf(context.CancellationToken))
            {
                switch (node)
                {
                    case CallExpression call:
                        EmitCallEdge(call, fileContext);
                        break;

                    case NewExpression newExpression:
                        EmitInstantiationEdge(newExpression, fileContext);
                        break;

                    case PropertyAccessExpression propertyAccess
                        when IsThisExpression(UnwrapExpression(propertyAccess.Expression)):
                        EmitThisMethodReferenceEdge(propertyAccess, fileContext);
                        break;

                    case JsxOpeningElement jsxOpening:
                        EmitJsxEdge(jsxOpening, jsxOpening.TagName, fileContext);
                        break;

                    case JsxSelfClosingElement jsxSelfClosing:
                        EmitJsxEdge(jsxSelfClosing, jsxSelfClosing.TagName, fileContext);
                        break;
                }
            }
        }
    }

    private static void EmitHeritageEdges(FileReferenceContext file)
    {
        foreach (var canonicalId in file.FileCodeNodes.Select(static codeNode => codeNode.CanonicalId))
        {
            if (!file.Pass.DeclarationNodes.TryGetValue(canonicalId, out var declaration))
            {
                continue;
            }

            var clauses = declaration switch
            {
                IClassLikeDeclaration { HeritageClauses: { Count: > 0 } classClauses } => classClauses,
                InterfaceDeclaration { HeritageClauses: { Count: > 0 } interfaceClauses } => interfaceClauses,
                _ => null
            };
            if (clauses is not null)
            {
                EmitHeritageClauseEdges(canonicalId, clauses, file);
            }
        }
    }

    private static void EmitHeritageClauseEdges(
        string canonicalId,
        IEnumerable<HeritageClause> clauses,
        FileReferenceContext file)
    {
        foreach (var expressionWithTypeArgs in clauses.SelectMany(static clause => clause.Types))
        {
            foreach (var targetId in ResolveExpressionTargets(
                         expressionWithTypeArgs.Expression,
                         file.Pass,
                         file.LocalSymbols,
                         file.LocalImports,
                         file.CodeNodesById))
            {
                AddEdge(file.Pass, canonicalId, targetId, EdgeType.Implements, file.SeenEdges);
            }
        }
    }

    private static void EmitInstantiationEdge(
        NewExpression newExpression,
        FileReferenceContext file)
    {
        var caller = FindEnclosingCaller(newExpression, file.FileCodeNodes, file.Pass);
        if (caller is null)
        {
            return;
        }

        foreach (var targetId in ResolveExpressionTargets(
                     newExpression.Expression,
                     file.Pass,
                     file.LocalSymbols,
                     file.LocalImports,
                     file.CodeNodesById))
        {
            AddEdge(file.Pass, caller.CanonicalId, targetId, EdgeType.Instantiates, file.SeenEdges);
            if (TryResolveMember(file.MembersByOwnerId, targetId, "constructor", out var constructorId))
            {
                AddEdge(file.Pass, caller.CanonicalId, constructorId, EdgeType.MethodCall, file.SeenEdges);
            }
        }
    }

    private static void EmitThisMethodReferenceEdge(
        PropertyAccessExpression propertyAccess,
        FileReferenceContext file)
    {
        if (propertyAccess.Name?.Text is not { Length: > 0 } memberName)
        {
            return;
        }

        var caller = FindEnclosingCaller(propertyAccess, file.FileCodeNodes, file.Pass);
        if (caller is null)
        {
            return;
        }

        var owningClassId = ResolveOwningClassId(caller.CanonicalId, file.OwnerByMemberId, file.CodeNodesById);
        if (owningClassId is null ||
            !TryResolveMember(file.MembersByOwnerId, owningClassId, memberName, out var memberId))
        {
            return;
        }

        if (file.CodeNodesById.TryGetValue(memberId, out var memberNode) &&
            (memberNode.NodeType == NodeType.Method ||
                file.Pass.DeclarationNodes.TryGetValue(memberId, out var memberDecl) &&
                memberDecl is PropertyDeclaration { Initializer: ArrowFunction or FunctionExpression }))
        {
            AddEdge(file.Pass, caller.CanonicalId, memberId, EdgeType.MethodCall, file.SeenEdges);
        }
    }

    private static void EmitJsxEdge(
        INode jsxNode,
        IJsxTagNameExpression? tagName,
        FileReferenceContext file)
    {
        if (tagName is null)
        {
            return;
        }

        if (tagName is Identifier { Text: { Length: > 0 } tagText } && !char.IsUpper(tagText[0]))
        {
            return;
        }

        var caller = FindEnclosingCaller(jsxNode, file.FileCodeNodes, file.Pass);
        if (caller is null)
        {
            return;
        }

        foreach (var targetId in ResolveExpressionTargets(
                     tagName,
                     file.Pass,
                     file.LocalSymbols,
                     file.LocalImports,
                     file.CodeNodesById))
        {
            AddEdge(file.Pass, caller.CanonicalId, targetId, EdgeType.MethodCall, file.SeenEdges);
        }
    }

    private static void EmitCallEdge(
        CallExpression call,
        FileReferenceContext file)
    {
        var caller = FindEnclosingCaller(call, file.FileCodeNodes, file.Pass);
        if (caller is null)
        {
            return;
        }

        var calleeExpression = UnwrapExpression(call.Expression);
        if (calleeExpression is Identifier { Text: { } directName })
        {
            foreach (var targetId in ResolveIdentifierTargets(
                         directName,
                         file.LocalSymbols,
                         file.LocalImports,
                         file.CodeNodesById))
            {
                AddEdge(file.Pass, caller.CanonicalId, targetId, EdgeType.MethodCall, file.SeenEdges);
            }

            return;
        }

        if (calleeExpression is not PropertyAccessExpression { Name.Text: { } memberName } propertyAccess)
        {
            return;
        }

        var receiver = UnwrapExpression(propertyAccess.Expression);
        if (TryEmitThisOrRefCall(receiver, caller.CanonicalId, memberName, file))
        {
            return;
        }

        if (receiver is Identifier { Text: { } receiverName })
        {
            EmitIdentifierReceiverCall(receiverName, caller.CanonicalId, memberName, file);
        }
    }

    private static bool TryEmitThisOrRefCall(
        INode? receiver,
        string callerCanonicalId,
        string memberName,
        FileReferenceContext file)
    {
        // Case 1: this.member(...)
        if (IsThisExpression(receiver))
        {
            var owningClassId = ResolveOwningClassId(callerCanonicalId, file.OwnerByMemberId, file.CodeNodesById);
            if (owningClassId is not null &&
                TryResolveMember(file.MembersByOwnerId, owningClassId, memberName, out var memberId))
            {
                AddEdge(file.Pass, callerCanonicalId, memberId, EdgeType.MethodCall, file.SeenEdges);
            }

            return true;
        }

        // Case 2: this.field.member(...)
        if (receiver is PropertyAccessExpression { Name.Text: { } fieldName } fieldAccess &&
            IsThisExpression(UnwrapExpression(fieldAccess.Expression)))
        {
            var owningClassId = ResolveOwningClassId(callerCanonicalId, file.OwnerByMemberId, file.CodeNodesById);
            if (owningClassId is not null &&
                file.FieldTypesByClassId.TryGetValue(owningClassId, out var fieldTypes) &&
                fieldTypes.TryGetValue(fieldName, out var fieldTypeId) &&
                TryResolveMember(file.MembersByOwnerId, fieldTypeId, memberName, out var fieldMemberId))
            {
                AddEdge(file.Pass, callerCanonicalId, fieldMemberId, EdgeType.MethodCall, file.SeenEdges);
            }

            return true;
        }

        // Case 3: refVar.current.member(...) / refVar.current?.member(...)
        if (receiver is PropertyAccessExpression { Name.Text: "current" } currentAccess &&
            UnwrapExpression(currentAccess.Expression) is Identifier { Text: { } refName } &&
            file.VariableTypesByCallerId.TryGetValue(callerCanonicalId, out var callerVarsForRef) &&
            callerVarsForRef.TryGetValue(refName, out var refTypeId) &&
            TryResolveMember(file.MembersByOwnerId, refTypeId, memberName, out var refMemberId))
        {
            AddEdge(file.Pass, callerCanonicalId, refMemberId, EdgeType.MethodCall, file.SeenEdges);

            return true;
        }

        return false;
    }

    private static void EmitIdentifierReceiverCall(
        string receiverName,
        string callerCanonicalId,
        string memberName,
        FileReferenceContext file)
    {
        // Case 4: namespaceImport.exportedFn(...)
        if (file.LocalImports.TryGetValue(receiverName, out var importBinding) &&
            importBinding.IsNamespaceImport &&
            file.Pass.ExportsByFile.TryGetValue(importBinding.TargetRelativePath, out var exports) &&
            exports.TryGetValue(memberName, out var exportedId) &&
            file.CodeNodesById.ContainsKey(exportedId))
        {
            AddEdge(file.Pass, callerCanonicalId, exportedId, EdgeType.MethodCall, file.SeenEdges);

            return;
        }

        // Case 5: typedVar.member(...) (from `const x = new Foo()`, `x: Foo`, or `const x = ref.current`)
        if (file.VariableTypesByCallerId.TryGetValue(callerCanonicalId, out var callerVars) &&
            callerVars.TryGetValue(receiverName, out var receiverTypeId) &&
            TryResolveMember(file.MembersByOwnerId, receiverTypeId, memberName, out var typedMemberId))
        {
            AddEdge(file.Pass, callerCanonicalId, typedMemberId, EdgeType.MethodCall, file.SeenEdges);

            return;
        }

        // Case 6: ClassName.staticMethod(...)
        foreach (var candidateOwnerId in ResolveIdentifierTargets(
                     receiverName,
                     file.LocalSymbols,
                     file.LocalImports,
                     file.CodeNodesById))
        {
            if (TryResolveMember(file.MembersByOwnerId, candidateOwnerId, memberName, out var staticMemberId))
            {
                AddEdge(file.Pass, callerCanonicalId, staticMemberId, EdgeType.MethodCall, file.SeenEdges);
            }
        }
    }

    private sealed class FileReferenceContext
    {
        public required TypeScriptPassContext Pass { get; init; }

        public required IndexedCodeNode[] FileCodeNodes { get; init; }

        public required Dictionary<string, string> LocalSymbols { get; init; }

        public required Dictionary<string, ResolvedLocalImportBinding> LocalImports { get; init; }

        public required Dictionary<string, Dictionary<string, string>> MembersByOwnerId { get; init; }

        public required Dictionary<string, string> OwnerByMemberId { get; init; }

        public required Dictionary<string, Dictionary<string, string>> FieldTypesByClassId { get; init; }

        public required Dictionary<string, Dictionary<string, string>> VariableTypesByCallerId { get; init; }

        public required Dictionary<string, IndexedCodeNode> CodeNodesById { get; init; }

        public required HashSet<(string CallerId, string CalleeId, EdgeType EdgeType)> SeenEdges { get; init; }
    }
}
