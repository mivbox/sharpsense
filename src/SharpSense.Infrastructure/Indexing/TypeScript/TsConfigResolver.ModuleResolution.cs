using SharpSense.Application.Indexing.Models;
using SharpSense.Infrastructure.Storage;
using System.Text.Json;

namespace SharpSense.Infrastructure.Indexing.TypeScript;

internal sealed partial class TsConfigResolver
{
    private string? ResolveModulePath(string candidatePath)
    {
        foreach (var moduleCandidate in GetModuleCandidates(candidatePath))
        {
            var absoluteCandidatePath = GetAbsolutePath(moduleCandidate);
            // Missing imported files are dependencies too: creating a formerly unresolved
            // module must refresh its consumers even outside the selected frontend folder.
            _resolutionInputPaths.Add(absoluteCandidatePath);
            if (!fileSystem.File.Exists(absoluteCandidatePath) ||
                !repositoryWorkspace.IsSameOrSubPath(absoluteCandidatePath))
            {
                continue;
            }

            var relativePath = repositoryWorkspace.ToRepositoryRelativePath(absoluteCandidatePath);
            if (!TypeScriptIndexingPathRules.IsIndexedPath(relativePath))
            {
                continue;
            }

            return absoluteCandidatePath;
        }

        return null;
    }

    private string? TryResolveWorkspacePackageImport(string importPath, CancellationToken ct)
    {
        if (!TrySplitPackageImportPath(importPath, out var packageName, out var packageSubpath))
        {
            return null;
        }

        if (!GetWorkspacePackageRootsByName(ct)
                .TryGetValue(packageName, out var packageRootPath))
        {
            return null;
        }

        foreach (var candidatePath in GetWorkspacePackageCandidates(packageRootPath, packageSubpath))
        {
            ct.ThrowIfCancellationRequested();
            var resolvedPath = ResolveModulePath(candidatePath);
            if (resolvedPath is not null)
            {
                return resolvedPath;
            }
        }

        return null;
    }

    private IReadOnlyDictionary<string, string> GetWorkspacePackageRootsByName(CancellationToken ct)
    {
        if (_workspacePackageRootsByName is not null)
        {
            return _workspacePackageRootsByName;
        }

        var packageRootsByName = new Dictionary<string, string>(StringComparer.Ordinal);
        var pendingDirectoryPaths = new Stack<string>();
        pendingDirectoryPaths.Push(GetAbsolutePath(repositoryWorkspace.RootPath));
        var visited = new HashSet<string>(FileSystemPaths.Comparer);

        while (pendingDirectoryPaths.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var directoryPath = pendingDirectoryPaths.Pop();
            if (!visited.Add(directoryPath))
            {
                continue;
            }

            var packageManifestPath = fileSystem.Path.Combine(directoryPath, "package.json");
            if (fileSystem.File.Exists(packageManifestPath))
            {
                var packageName = ReadPackageName(packageManifestPath);
                if (!string.IsNullOrWhiteSpace(packageName))
                {
                    packageRootsByName.TryAdd(packageName, directoryPath);
                }
            }

            foreach (var childDirectoryPath in fileSystem.Directory.EnumerateDirectories(directoryPath))
            {
                ct.ThrowIfCancellationRequested();
                if (ShouldSkipWorkspacePackageDirectory(childDirectoryPath))
                {
                    continue;
                }

                pendingDirectoryPaths.Push(GetAbsolutePath(childDirectoryPath));
            }
        }

        ct.ThrowIfCancellationRequested();
        _workspacePackageRootsByName = packageRootsByName;

        return _workspacePackageRootsByName;
    }

    private IEnumerable<string> GetWorkspacePackageCandidates(
        string packageRootPath,
        string? packageSubpath)
    {
        var normalizedSubpath = string.IsNullOrWhiteSpace(packageSubpath)
            ? string.Empty
            : packageSubpath;
        var seenPaths = new HashSet<string>(FileSystemPaths.Comparer);

        foreach (var candidatePath in EnumerateWorkspacePackageCandidateRoots(packageRootPath)
                     .Select(candidateRootPath =>
                         string.IsNullOrWhiteSpace(normalizedSubpath)
                             ? candidateRootPath
                             : fileSystem.Path.Combine(candidateRootPath, normalizedSubpath)))
        {
            var absoluteCandidatePath = GetAbsolutePath(candidatePath);
            if (seenPaths.Add(absoluteCandidatePath))
            {
                yield return absoluteCandidatePath;
            }
        }
    }

    private IEnumerable<string> EnumerateWorkspacePackageCandidateRoots(string packageRootPath)
    {
        yield return packageRootPath;

        var packageTsConfigPath = fileSystem.Path.Combine(packageRootPath, "tsconfig.json");
        if (fileSystem.File.Exists(packageTsConfigPath))
        {
            var packageBaseUrlPath = TryGetWorkspacePackageBaseUrlPath(packageTsConfigPath);
            if (!string.IsNullOrWhiteSpace(packageBaseUrlPath))
            {
                yield return packageBaseUrlPath;
            }
        }

        yield return fileSystem.Path.Combine(packageRootPath, "src");
    }

    private string? TryGetWorkspacePackageBaseUrlPath(string packageTsConfigPath)
    {
        try
        {
            return LoadConfig(packageTsConfigPath).BaseUrlPath;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private string? ReadPackageName(string packageManifestPath)
    {
        try
        {
            var rawContent = fileSystem.File.ReadAllText(packageManifestPath);

            return JsonSerializer.Deserialize<PackageManifestDocument>(rawContent, _serializerOptions)?.Name;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private IEnumerable<string> GetModuleCandidates(string candidatePath)
    {
        var absoluteCandidatePath = GetAbsolutePath(candidatePath);
        var extension = fileSystem.Path.GetExtension(absoluteCandidatePath);
        var seenPaths = new HashSet<string>(FileSystemPaths.Comparer);

        // TypeScript source commonly uses emitted .js specifiers under NodeNext/bundler resolution.
        if (extension.Equals(
                ".js",
                StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(
                ".jsx",
                StringComparison.OrdinalIgnoreCase))
        {
            yield return fileSystem.Path.ChangeExtension(absoluteCandidatePath, ".ts");
            yield return fileSystem.Path.ChangeExtension(absoluteCandidatePath, ".tsx");
            yield return fileSystem.Path.ChangeExtension(absoluteCandidatePath, ".d.ts");
        }

        if (seenPaths.Add(absoluteCandidatePath))
        {
            yield return absoluteCandidatePath;
        }

        if (string.IsNullOrWhiteSpace(extension) ||
            !extension.Equals(".ts", StringComparison.OrdinalIgnoreCase) &&
            !extension.Equals(".tsx", StringComparison.OrdinalIgnoreCase))
        {
            var tsCandidate = absoluteCandidatePath + ".ts";
            if (seenPaths.Add(tsCandidate))
            {
                yield return tsCandidate;
            }

            var tsxCandidate = absoluteCandidatePath + ".tsx";
            if (seenPaths.Add(tsxCandidate))
            {
                yield return tsxCandidate;
            }

            var declarationCandidate = absoluteCandidatePath + ".d.ts";
            if (seenPaths.Add(declarationCandidate))
            {
                yield return declarationCandidate;
            }
        }

        var indexTsCandidate = fileSystem.Path.Combine(absoluteCandidatePath, "index.ts");
        if (seenPaths.Add(indexTsCandidate))
        {
            yield return indexTsCandidate;
        }

        var indexTsxCandidate = fileSystem.Path.Combine(absoluteCandidatePath, "index.tsx");
        if (seenPaths.Add(indexTsxCandidate))
        {
            yield return indexTsxCandidate;
        }

        var indexDeclarationCandidate = fileSystem.Path.Combine(absoluteCandidatePath, "index.d.ts");
        if (seenPaths.Add(indexDeclarationCandidate))
        {
            yield return indexDeclarationCandidate;
        }
    }

    private string GetAbsolutePath(string path)
        => fileSystem.Path.GetFullPath(path);

    private bool IsRepositoryRoot(string directoryPath)
        => string.Equals(
            GetAbsolutePath(directoryPath),
            GetAbsolutePath(repositoryWorkspace.RootPath),
            FileSystemPaths.Comparison);

    private static bool IsRelativeImport(string importPath)
        => importPath.StartsWith("./", StringComparison.Ordinal) ||
            importPath.StartsWith("../", StringComparison.Ordinal);

    private bool ShouldSkipWorkspacePackageDirectory(string directoryPath)
    {
        var directoryName = fileSystem.Path.GetFileName(directoryPath);

        return string.Equals(directoryName, ".git", FileSystemPaths.Comparison) ||
            string.Equals(directoryName, "node_modules", FileSystemPaths.Comparison) ||
            string.Equals(directoryName, "dist", FileSystemPaths.Comparison) ||
            string.Equals(directoryName, "build", FileSystemPaths.Comparison) ||
            (fileSystem.DirectoryInfo.New(directoryPath).Attributes & FileAttributes.ReparsePoint) != 0;
    }

    private static bool TrySplitPackageImportPath(
        string importPath,
        out string packageName,
        out string? packageSubpath)
    {
        packageName = string.Empty;
        packageSubpath = null;
        if (string.IsNullOrWhiteSpace(importPath))
        {
            return false;
        }

        var pathSegments = importPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (pathSegments.Length == 0)
        {
            return false;
        }

        if (importPath[0] == '@')
        {
            if (pathSegments.Length < 2)
            {
                return false;
            }

            packageName = $"{pathSegments[0]}/{pathSegments[1]}";
            packageSubpath = pathSegments.Length > 2
                ? string.Join('/', pathSegments.Skip(2))
                : null;

            return true;
        }

        packageName = pathSegments[0];
        packageSubpath = pathSegments.Length > 1
            ? string.Join('/', pathSegments.Skip(1))
            : null;

        return true;
    }

    private static bool IsPackageExtendsPath(string extendsPath)
        => !extendsPath.StartsWith(".", StringComparison.Ordinal);

    private static IEnumerable<PathMapping> GetOrderedPathMappings(IReadOnlyList<PathMapping> pathMappings)
        => pathMappings
            .OrderByDescending(static mapping => mapping.Pattern.IndexOf('*') < 0)
            .ThenByDescending(static mapping => mapping.Pattern.IndexOf('*'));

    private static bool TryMatchPattern(
        string pattern,
        string importPath,
        out string wildcardValue)
    {
        var firstWildcardIndex = pattern.IndexOf('*');
        if (firstWildcardIndex < 0)
        {
            wildcardValue = string.Empty;

            return string.Equals(pattern, importPath, StringComparison.Ordinal);
        }

        if (pattern.LastIndexOf('*') != firstWildcardIndex)
        {
            wildcardValue = string.Empty;

            return false;
        }

        var prefix = pattern[..firstWildcardIndex];
        var suffix = pattern[(firstWildcardIndex + 1)..];
        if (!importPath.StartsWith(prefix, StringComparison.Ordinal) ||
            !importPath.EndsWith(suffix, StringComparison.Ordinal) ||
            importPath.Length < prefix.Length + suffix.Length)
        {
            wildcardValue = string.Empty;

            return false;
        }

        wildcardValue = importPath[prefix.Length..(importPath.Length - suffix.Length)];

        return true;
    }

    private static string ApplyWildcard(
        string targetPattern,
        string wildcardValue)
        => targetPattern.IndexOf('*') >= 0
            ? targetPattern.Replace("*", wildcardValue, StringComparison.Ordinal)
            : targetPattern;
}
