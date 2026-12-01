using SharpSense.Application.Indexing.Models;
using SharpSense.Domain.KnowledgeGraph.Enums;
using SharpSense.Infrastructure.Storage;
using SharpSense.TypeScript.Parsing.Abstractions;
using SharpSense.TypeScript.Parsing.Models;

namespace SharpSense.Infrastructure.Indexing.TypeScript;

internal sealed partial class ImportDependencyPass(
    TsConfigResolver tsConfigResolver,
    IRepositoryWorkspace repositoryWorkspace) : ITypeScriptExtractionPass
{
    public void Execute(TypeScriptPassContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        var knownNodeIds = context.CodeNodes
            .Select(static node => node.CanonicalId)
            .ToHashSet(StringComparer.Ordinal);
        var memberIds = context.ParentEdges
            .Where(edge => knownNodeIds.Contains(edge.ParentId))
            .Select(static edge => edge.MemberId)
            .ToHashSet(StringComparer.Ordinal);
        var callerIdsByFile = context.CodeNodes
            .GroupBy(static node => node.RelativeFilePath, StringComparer.Ordinal)
            .ToDictionary(
                static group => group.Key,
                static group => group
                    .Select(static node => node.CanonicalId)
                    .ToArray(),
                StringComparer.Ordinal);
        var edgeIdentities = context.Edges
            .Select(static edge => (edge.CallerId, edge.CalleeId, edge.EdgeType))
            .ToHashSet();

        foreach (var parsedFile in context.ParsedFiles)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var filePath = parsedFile.DiscoveredFile.RelativeFilePath;
            var localImports = context.LocalImportsByFile[filePath] = new(StringComparer.Ordinal);
            if (!callerIdsByFile.TryGetValue(filePath, out var callerIds) || callerIds.Length == 0)
            {
                CollectLocalImportsWithoutCallers(parsedFile, context, localImports);
                continue;
            }

            var topLevelCallerIds = callerIds
                .Where(id => !memberIds.Contains(id))
                .ToArray();
            var referencedIdentifiersByCaller = BuildReferencedIdentifiersByCaller(
                parsedFile,
                callerIds,
                context);
            var jsxTagNamesByCaller = BuildJsxTagNamesByCaller(parsedFile, callerIds, context);
            var fileContext = new FileImportContext
            {
                Pass = context,
                CallerIds = callerIds,
                TopLevelCallerIds = topLevelCallerIds,
                ReferencedIdentifiersByCaller = referencedIdentifiersByCaller,
                JsxTagNamesByCaller = jsxTagNamesByCaller,
                KnownNodeIds = knownNodeIds,
                EdgeIdentities = edgeIdentities,
                LocalImports = localImports
            };

            ProcessStaticImports(parsedFile, fileContext);
            AddDynamicImportBindingEdges(parsedFile, fileContext);
        }
    }

    private void ProcessStaticImports(TypeScriptParsedFile parsedFile, FileImportContext fileContext)
    {
        var context = fileContext.Pass;
        foreach (var importNode in (parsedFile.RootNode.Statements ?? []).OfType<ImportDeclaration>())
        {
            var importPath = TypeScriptSyntax.GetModuleSpecifier(importNode);
            if (string.IsNullOrWhiteSpace(importPath))
            {
                continue;
            }

            var resolvedImportPath = tsConfigResolver.ResolveImport(
                importPath,
                parsedFile.DiscoveredFile.AbsolutePath,
                context.CancellationToken);
            var importedBindings = TypeScriptSyntax.ReadImports(importNode)
                .Distinct()
                .ToArray();

            if (string.IsNullOrWhiteSpace(resolvedImportPath))
            {
                if (!IsRelativeImport(importPath))
                {
                    AddExternalImportEdges(fileContext, importPath, importedBindings);
                }

                continue;
            }

            var targetRelativePath = repositoryWorkspace.ToRepositoryRelativePath(resolvedImportPath);
            AddResolvedImportEdges(fileContext, targetRelativePath, importedBindings);
        }
    }

    private void AddDynamicImportBindingEdges(
        TypeScriptParsedFile parsedFile,
        FileImportContext fileContext)
    {
        var variables = (parsedFile.RootNode.Statements ?? [])
            .OfType<VariableStatement>()
            .SelectMany(static statement => statement.DeclarationList.Declarations ?? []);

        foreach (var variable in variables)
        {
            TryAddDynamicImportForVariable(parsedFile, variable, fileContext);
        }
    }

    private void TryAddDynamicImportForVariable(
        TypeScriptParsedFile parsedFile,
        VariableDeclaration variable,
        FileImportContext fileContext)
    {
        var context = fileContext.Pass;
        if (variable.Name is not Identifier { Text: { } localName } || variable.Initializer is null)
        {
            return;
        }

        var importPath = TryGetSingleDynamicImportSpecifier(variable.Initializer, context.CancellationToken);
        if (importPath is null)
        {
            return;
        }

        var resolvedImportPath = tsConfigResolver.ResolveImport(
            importPath,
            parsedFile.DiscoveredFile.AbsolutePath,
            context.CancellationToken);
        if (string.IsNullOrWhiteSpace(resolvedImportPath))
        {
            return;
        }

        var targetRelativePath = repositoryWorkspace.ToRepositoryRelativePath(resolvedImportPath);
        var targetIds = ResolveDynamicImportTargets(context, targetRelativePath);
        if (targetIds.Length == 0)
        {
            return;
        }

        fileContext.LocalImports[localName] = new ResolvedLocalImportBinding(
            localName,
            IsNamespaceImport: false,
            targetRelativePath,
            targetIds);

        var matchingCallers = GetReferencingCallers(
            fileContext.CallerIds,
            fileContext.TopLevelCallerIds,
            fileContext.ReferencedIdentifiersByCaller,
            localName);
        foreach (var calleeId in targetIds)
        {
            AddImportEdgesToCallers(
                context,
                matchingCallers,
                calleeId,
                null,
                fileContext.KnownNodeIds,
                fileContext.EdgeIdentities);
        }
    }

    private static string? TryGetSingleDynamicImportSpecifier(INode initializer, CancellationToken ct)
    {
        var dynamicSpecifiers = initializer
            .DescendantsAndSelf(ct)
            .OfType<CallExpression>()
            .Select(static call => TypeScriptSyntax.TryGetDynamicImportSpecifier(call, out var specifier)
                ? specifier
                : null)
            .Where(static specifier => !string.IsNullOrWhiteSpace(specifier))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return dynamicSpecifiers.Length == 1 ? dynamicSpecifiers[0] : null;
    }

    private string[] ResolveDynamicImportTargets(TypeScriptPassContext context, string targetRelativePath)
    {
        var defaultTargets = ResolveExports(context, targetRelativePath, "default", new(StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        return defaultTargets.Length > 0
            ? defaultTargets
            :
            [
                .. ResolveExports(context, targetRelativePath, null, new(StringComparer.Ordinal))
                    .Distinct(StringComparer.Ordinal)
            ];
    }

    private void CollectLocalImportsWithoutCallers(
        TypeScriptParsedFile parsedFile,
        TypeScriptPassContext context,
        Dictionary<string, ResolvedLocalImportBinding> localImports)
    {
        foreach (var importNode in (parsedFile.RootNode.Statements ?? []).OfType<ImportDeclaration>())
        {
            var importPath = TypeScriptSyntax.GetModuleSpecifier(importNode);
            if (string.IsNullOrWhiteSpace(importPath))
            {
                continue;
            }

            var resolvedImportPath = tsConfigResolver.ResolveImport(
                importPath,
                parsedFile.DiscoveredFile.AbsolutePath,
                context.CancellationToken);
            if (string.IsNullOrWhiteSpace(resolvedImportPath))
            {
                continue;
            }

            var targetRelativePath = repositoryWorkspace.ToRepositoryRelativePath(resolvedImportPath);
            foreach (var binding in TypeScriptSyntax.ReadImports(importNode).Distinct())
            {
                var targets = ResolveBindingTargetIds(context, targetRelativePath, binding);
                localImports[binding.LocalName] = new ResolvedLocalImportBinding(
                    binding.LocalName,
                    binding.IsNamespaceImport,
                    targetRelativePath,
                    targets);
            }
        }
    }

    private void AddResolvedImportEdges(
        FileImportContext fileContext,
        string targetRelativePath,
        TypeScriptImportBinding[] importedBindings)
    {
        var context = fileContext.Pass;

        if (importedBindings.Length == 0)
        {
            var sideEffectTargets = ResolveExports(context, targetRelativePath, null, new(StringComparer.Ordinal))
                .Distinct(StringComparer.Ordinal);
            foreach (var calleeId in sideEffectTargets)
            {
                AddImportEdgesToCallers(
                    context,
                    fileContext.TopLevelCallerIds,
                    calleeId,
                    null,
                    fileContext.KnownNodeIds,
                    fileContext.EdgeIdentities);
            }

            return;
        }

        foreach (var importedBinding in importedBindings)
        {
            var targetIds = ResolveBindingTargetIds(context, targetRelativePath, importedBinding);
            fileContext.LocalImports[importedBinding.LocalName] = new ResolvedLocalImportBinding(
                importedBinding.LocalName,
                importedBinding.IsNamespaceImport,
                targetRelativePath,
                targetIds);

            var matchingCallers = GetReferencingCallers(
                fileContext.CallerIds,
                fileContext.TopLevelCallerIds,
                fileContext.ReferencedIdentifiersByCaller,
                importedBinding.LocalName);
            foreach (var calleeId in targetIds)
            {
                AddImportEdgesToCallers(
                    context,
                    matchingCallers,
                    calleeId,
                    null,
                    fileContext.KnownNodeIds,
                    fileContext.EdgeIdentities);
            }
        }
    }

    private string[] ResolveBindingTargetIds(
        TypeScriptPassContext context,
        string targetRelativePath,
        TypeScriptImportBinding importedBinding)
    {
        string? exportName = null;
        if (!importedBinding.IsNamespaceImport)
        {
            exportName = string.IsNullOrWhiteSpace(importedBinding.ExportName)
                ? "default"
                : importedBinding.ExportName;
        }

        return
        [
            .. ResolveExports(context, targetRelativePath, exportName, new(StringComparer.Ordinal))
                .Distinct(StringComparer.Ordinal)
        ];
    }

    private static void AddExternalImportEdges(
        FileImportContext fileContext,
        string importPath,
        TypeScriptImportBinding[] importedBindings)
    {
        var context = fileContext.Pass;

        if (importedBindings.Length == 0)
        {
            var packageId = PackageNodeIdentity.CreateCanonicalId(importPath);
            AddPackageEdgesToCallers(context, fileContext.TopLevelCallerIds, packageId, fileContext.EdgeIdentities);

            return;
        }

        foreach (var importedBinding in importedBindings)
        {
            var matchingCallers = GetReferencingCallers(
                fileContext.CallerIds,
                fileContext.TopLevelCallerIds,
                fileContext.ReferencedIdentifiersByCaller,
                importedBinding.LocalName);
            if (importedBinding.IsNamespaceImport)
            {
                AddNamespaceExternalEdges(fileContext, importPath, importedBinding.LocalName, matchingCallers);
                continue;
            }

            var targetName = importedBinding.ExportName ?? importedBinding.LocalName;
            AddPackageEdgesToCallers(
                context,
                matchingCallers,
                PackageNodeIdentity.CreateCanonicalId(importPath, targetName),
                fileContext.EdgeIdentities);
        }
    }

    private static void AddNamespaceExternalEdges(
        FileImportContext fileContext,
        string importPath,
        string localName,
        IEnumerable<string> matchingCallers)
    {
        var prefix = $"{localName}.";
        foreach (var callerId in matchingCallers)
        {
            var matchingNamespaceTags = fileContext.JsxTagNamesByCaller
                .GetValueOrDefault(callerId, [])
                .Where(tagName => tagName.StartsWith(prefix, StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (matchingNamespaceTags.Length > 0)
            {
                foreach (var matchingNamespaceTag in matchingNamespaceTags)
                {
                    var componentName = matchingNamespaceTag[prefix.Length..];
                    AddPackageEdgesToCallers(
                        fileContext.Pass,
                        [callerId],
                        PackageNodeIdentity.CreateCanonicalId(importPath, componentName),
                        fileContext.EdgeIdentities);
                }

                continue;
            }

            AddPackageEdgesToCallers(
                fileContext.Pass,
                [callerId],
                PackageNodeIdentity.CreateCanonicalId(importPath),
                fileContext.EdgeIdentities);
        }
    }

    private sealed class FileImportContext
    {
        public required TypeScriptPassContext Pass { get; init; }

        public required string[] CallerIds { get; init; }

        public required string[] TopLevelCallerIds { get; init; }

        public required Dictionary<string, HashSet<string>> ReferencedIdentifiersByCaller { get; init; }

        public required Dictionary<string, HashSet<string>> JsxTagNamesByCaller { get; init; }

        public required HashSet<string> KnownNodeIds { get; init; }

        public required HashSet<(string CallerId, string CalleeId, EdgeType EdgeType)> EdgeIdentities { get; init; }

        public required Dictionary<string, ResolvedLocalImportBinding> LocalImports { get; init; }
    }

    private static void AddImportEdgesToCallers(
        TypeScriptPassContext context,
        IEnumerable<string> callerIds,
        string calleeId,
        string? metadata,
        HashSet<string> knownNodeIds,
        HashSet<(string CallerId, string CalleeId, EdgeType EdgeType)> edgeIdentities)
    {
        if (!knownNodeIds.Contains(calleeId) && !PackageNodeIdentity.IsPlaceholderId(calleeId))
        {
            return;
        }

        foreach (var callerId in callerIds)
        {
            if (string.Equals(callerId, calleeId, StringComparison.Ordinal))
            {
                continue;
            }

            if (edgeIdentities.Add((callerId, calleeId, EdgeType.Import)))
            {
                context.Edges.Add(new IndexedDependency(callerId, calleeId, EdgeType.Import, metadata));
            }
        }
    }

    private static void AddPackageEdgesToCallers(
        TypeScriptPassContext context,
        IEnumerable<string> callerIds,
        string packageId,
        HashSet<(string CallerId, string CalleeId, EdgeType EdgeType)> edgeIdentities)
    {
        foreach (var callerId in
                 callerIds.Where(callerId => edgeIdentities.Add((callerId, packageId, EdgeType.Import))))
        {
            context.Edges.Add(new IndexedDependency(callerId, packageId, EdgeType.Import, null));
        }
    }
}
