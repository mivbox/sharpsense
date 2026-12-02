using SharpSense.TypeScript.Parsing.Abstractions;
using SharpSense.TypeScript.Parsing.Models;

namespace SharpSense.Infrastructure.Indexing.TypeScript;

internal sealed partial class ImportDependencyPass
{
    private static IReadOnlyList<string> GetReferencingCallers(
        string[] callerIds,
        string[] topLevelCallerIds,
        Dictionary<string, HashSet<string>> referencedIdentifiersByCaller,
        string localName)
    {
        var matching = new List<string>();
        foreach (var callerId in callerIds)
        {
            if (referencedIdentifiersByCaller.TryGetValue(callerId, out var identifiers) &&
                identifiers.Contains(localName))
            {
                matching.Add(callerId);
            }
        }

        // Preserve unused or type-only imports on top-level exports without broadcasting them onto class members.
        return matching.Count > 0 ? matching : topLevelCallerIds;
    }

    private static Dictionary<string, HashSet<string>> BuildReferencedIdentifiersByCaller(
        TypeScriptParsedFile parsedFile,
        string[] callerIds,
        TypeScriptPassContext context)
    {
        var indexedDeclarations = callerIds
            .Where(context.DeclarationNodes.ContainsKey)
            .Select(id => context.DeclarationNodes[id])
            .ToHashSet();
        var helperIdentifiers = BuildLocalHelperIdentifiers(parsedFile, indexedDeclarations, context.CancellationToken);

        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var callerId in callerIds)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (!context.DeclarationNodes.TryGetValue(callerId, out var declarationNode))
            {
                continue;
            }

            var identifiers = CollectReferencedIdentifiers(declarationNode, context.CancellationToken);
            if (helperIdentifiers.Count > 0)
            {
                ExpandThroughLocalHelpers(identifiers, helperIdentifiers);
            }

            result[callerId] = identifiers;
        }

        return result;
    }

    private static Dictionary<string, HashSet<string>> BuildLocalHelperIdentifiers(
        TypeScriptParsedFile parsedFile,
        HashSet<INode> indexedDeclarations,
        CancellationToken ct)
    {
        var helperIdentifiers = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var statement in parsedFile.RootNode.Statements ?? [])
        {
            ct.ThrowIfCancellationRequested();
            if (statement is ImportDeclaration or ExportDeclaration)
            {
                continue;
            }

            if (statement is VariableStatement variableStatement)
            {
                CollectVariableHelperIdentifiers(variableStatement, indexedDeclarations, helperIdentifiers, ct);
                continue;
            }

            if (indexedDeclarations.Contains(statement))
            {
                continue;
            }

            var helperName = TypeScriptSyntax.GetName((statement as IHasNameProperty)?.Name);
            if (!string.IsNullOrWhiteSpace(helperName))
            {
                helperIdentifiers[helperName] = CollectReferencedIdentifiers(statement, ct);
            }
        }

        return helperIdentifiers;
    }

    private static void CollectVariableHelperIdentifiers(
        VariableStatement variableStatement,
        HashSet<INode> indexedDeclarations,
        Dictionary<string, HashSet<string>> helperIdentifiers,
        CancellationToken ct)
    {
        foreach (var variable in variableStatement.DeclarationList.Declarations ?? [])
        {
            if (indexedDeclarations.Contains(variable) || variable.Name is not Identifier { Text: { } name })
            {
                continue;
            }

            helperIdentifiers[name] = CollectReferencedIdentifiers(variable, ct);
        }
    }

    private static void ExpandThroughLocalHelpers(
        HashSet<string> identifiers,
        Dictionary<string, HashSet<string>> helperIdentifiers)
    {
        var pending = new Queue<string>(identifiers.Where(helperIdentifiers.ContainsKey));
        var visitedHelpers = new HashSet<string>(pending, StringComparer.Ordinal);
        while (pending.Count > 0)
        {
            var helperName = pending.Dequeue();
            foreach (var referenced in helperIdentifiers[helperName])
            {
                identifiers.Add(referenced);
                if (helperIdentifiers.ContainsKey(referenced) && visitedHelpers.Add(referenced))
                {
                    pending.Enqueue(referenced);
                }
            }
        }
    }

    private static HashSet<string> CollectReferencedIdentifiers(INode root, CancellationToken ct)
    {
        var identifiers = new HashSet<string>(StringComparer.Ordinal);
        var ignoredIdentifiers = new HashSet<INode>();

        foreach (var node in root.DescendantsAndSelf(ct))
        {
            switch (node)
            {
                case PropertyAccessExpression { Name: { } propertyName }:
                    ignoredIdentifiers.Add(propertyName);
                    break;

                case PropertyAssignment { Name: Identifier propertyKey }:
                    ignoredIdentifiers.Add(propertyKey);
                    break;

                case ImportDeclaration:
                    continue;

                case Identifier { Text: { } text } identifier when !string.IsNullOrWhiteSpace(text):
                    if (!ignoredIdentifiers.Contains(identifier))
                    {
                        identifiers.Add(text);
                    }

                    break;
            }
        }

        return identifiers;
    }

    private static Dictionary<string, HashSet<string>> BuildJsxTagNamesByCaller(
        TypeScriptParsedFile parsedFile,
        string[] callerIds,
        TypeScriptPassContext context)
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var callerId in callerIds)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            if (!context.DeclarationNodes.TryGetValue(callerId, out var declarationNode))
            {
                continue;
            }

            var tags = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in declarationNode.DescendantsAndSelf(context.CancellationToken))
            {
                if (node is not IJsxOpeningLikeElement || node is not IJsxHasTagName { TagName: { } tag })
                {
                    continue;
                }

                var tagName = parsedFile.SyntaxTree.GetText(tag).Trim();
                if (!string.IsNullOrWhiteSpace(tagName))
                {
                    tags.Add(tagName);
                }
            }

            if (tags.Count > 0)
            {
                result[callerId] = tags;
            }
        }

        return result;
    }

    private IEnumerable<string> ResolveExports(
        TypeScriptPassContext context,
        string path,
        string? name,
        HashSet<string> visiting)
    {
        if (name is null)
        {
            foreach (var id in ResolveAllExports(context, path, visiting))
            {
                yield return id;
            }

            yield break;
        }

        var key = $"{path}\0{name}";
        if (!visiting.Add(key))
        {
            yield break;
        }

        try
        {
            if (context.ExportsByFile.TryGetValue(path, out var exports) &&
                exports.TryGetValue(name, out var localExportId))
            {
                yield return localExportId;
                yield break; // Explicit local export wins over star exports.
            }

            if (!context.FilesByPath.TryGetValue(path, out var source))
            {
                yield break;
            }

            foreach (var id in ResolveReExports(context, path, name, source, visiting))
            {
                yield return id;
            }
        }
        finally
        {
            visiting.Remove(key);
        }
    }

    private IEnumerable<string> ResolveAllExports(
        TypeScriptPassContext context,
        string path,
        HashSet<string> visiting)
    {
        foreach (var exportedName in GetExportNames(context, path, new(StringComparer.Ordinal))
                     .Distinct(StringComparer.Ordinal))
        {
            foreach (var id in ResolveExports(context, path, exportedName, visiting))
            {
                yield return id;
            }
        }
    }

    private IEnumerable<string> ResolveReExports(
        TypeScriptPassContext context,
        string path,
        string name,
        TypeScriptParsedFile source,
        HashSet<string> visiting)
    {
        var reExports = context.ReExports
            .Where(binding => binding.FilePath == path)
            .ToArray();
        var hasExplicitExport = reExports.Any(binding => binding.ExportedName == name);
        foreach (var binding in reExports.Where(binding => AppliesToExport(binding, name, hasExplicitExport)))
        {
            var resolved = tsConfigResolver.ResolveImport(
                binding.Source,
                source.DiscoveredFile.AbsolutePath,
                context.CancellationToken);
            if (resolved is null)
            {
                if (!IsRelativeImport(binding.Source) && binding.ImportedName is not null)
                {
                    yield return PackageNodeIdentity.CreateCanonicalId(binding.Source, binding.ImportedName);
                }

                continue;
            }

            var relative = repositoryWorkspace.ToRepositoryRelativePath(resolved);
            var importedName = binding.ImportedName ?? (binding.ExportedName is null ? name : null);
            foreach (var id in ResolveExports(context, relative, importedName, visiting))
            {
                yield return id;
            }
        }
    }

    private static bool AppliesToExport(
        TypeScriptReExport binding,
        string name,
        bool hasExplicitExport)
    {
        if (hasExplicitExport && binding.ExportedName != name)
        {
            return false;
        }

        if (binding.ExportedName is not null && binding.ExportedName != name)
        {
            return false;
        }

        return !(name == "default" && binding.ExportedName is null);
    }

    private IEnumerable<string> GetExportNames(
        TypeScriptPassContext context,
        string path,
        HashSet<string> visiting)
    {
        if (!visiting.Add(path))
        {
            yield break;
        }

        try
        {
            if (context.ExportsByFile.TryGetValue(path, out var exports))
            {
                foreach (var name in exports.Keys)
                {
                    yield return name;
                }
            }

            if (!context.FilesByPath.TryGetValue(path, out var source))
            {
                yield break;
            }

            foreach (var binding in context.ReExports.Where(binding => binding.FilePath == path))
            {
                if (binding.ExportedName is not null)
                {
                    yield return binding.ExportedName;
                    continue;
                }

                var resolved = tsConfigResolver.ResolveImport(
                    binding.Source,
                    source.DiscoveredFile.AbsolutePath,
                    context.CancellationToken);
                if (resolved is null)
                {
                    continue;
                }

                foreach (var name in GetExportNames(
                                 context,
                                 repositoryWorkspace.ToRepositoryRelativePath(resolved),
                                 visiting)
                             .Where(static name => name != "default"))
                {
                    yield return name;
                }
            }
        }
        finally
        {
            visiting.Remove(path);
        }
    }

    private static bool IsRelativeImport(string importPath)
        => importPath.StartsWith("./", StringComparison.Ordinal) ||
            importPath.StartsWith("../", StringComparison.Ordinal);
}
