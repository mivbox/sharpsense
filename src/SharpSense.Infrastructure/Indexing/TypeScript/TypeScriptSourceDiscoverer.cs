using SharpSense.Application.Indexing.Abstractions;
using SharpSense.Application.Indexing.Models;
using SharpSense.Infrastructure.Storage;
using SharpSense.TypeScript.Parsing;
using SharpSense.TypeScript.Parsing.Models;
using System.IO.Abstractions;

namespace SharpSense.Infrastructure.Indexing.TypeScript;

internal sealed class TypeScriptSourceDiscoverer(
    IRepositoryWorkspace repositoryWorkspace,
    IWorkspaceFileDiscoverer fileDiscoverer,
    IFileSystem fileSystem,
    TsConfigResolver tsConfigResolver)
{
    private Dictionary<string, DiscoveredFile>? _repositoryFilesByAbsolutePath;

    public IReadOnlyCollection<string> ResolutionInputPaths => tsConfigResolver.ResolutionInputPaths;

    internal IRepositoryWorkspace RepositoryWorkspace => repositoryWorkspace;

    internal void ClearCache()
    {
        _repositoryFilesByAbsolutePath = null;
        tsConfigResolver.ClearCache();
    }

    public async Task<IReadOnlyList<TypeScriptParsedFile>> Discover(
        string targetPath,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        // Scoped services can still be reused across multiple commands in an integration host.
        ClearCache();
        try
        {
            var seedFiles = await GetTargetFiles(targetPath, ct);

            return await ExpandReachableFiles(seedFiles, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ClearCache();
            throw;
        }
    }

    private static IReadOnlyList<DiscoveredFile> FilterIndexedFiles(IReadOnlyList<DiscoveredFile> discoveredFiles)
    {
        ArgumentNullException.ThrowIfNull(discoveredFiles);

        return
        [
            .. discoveredFiles
                .Where(static file => !string.IsNullOrWhiteSpace(file.AbsolutePath) &&
                    !string.IsNullOrWhiteSpace(file.RelativeFilePath))
                .Where(file => TypeScriptIndexingPathRules.IsIndexedPath(file.RelativeFilePath))
                .GroupBy(static file => file.RelativeFilePath, FileSystemPaths.Comparer)
                .Select(static group => group.First())
                .OrderBy(static file => file.RelativeFilePath, FileSystemPaths.Comparer)
        ];
    }

    private async Task<IReadOnlyList<DiscoveredFile>> GetTargetFiles(
        string targetPath,
        CancellationToken ct)
    {
        var discoveredFiles = new List<DiscoveredFile>();
        foreach (var scope in new[] { targetPath }
                     .Concat(tsConfigResolver.GetReferencedConfigPaths(targetPath)))
        {
            var targetDirectoryPath = repositoryWorkspace.GetRequiredTargetDirectoryPath(scope);
            // Configured files/includes can point above the configuration directory. Start from
            // repository-owned, nonignored candidates, then apply that configuration's root rules.
            var files = tsConfigResolver.HasTargetConfiguration(scope)
                ? (await GetRepositoryFilesByAbsolutePath(ct)).Values.ToArray()
                : await fileDiscoverer.GetAllowedFiles(
                    targetDirectoryPath,
                    TypeScriptIndexingPathRules.IncludeGlobs,
                    ct);
            discoveredFiles.AddRange(tsConfigResolver.FilterRootFiles(scope, files));
        }

        return FilterIndexedFiles(discoveredFiles);
    }

    private async Task<IReadOnlyList<TypeScriptParsedFile>> ExpandReachableFiles(
        IReadOnlyList<DiscoveredFile> seedFiles,
        CancellationToken ct)
    {
        if (seedFiles.Count == 0)
        {
            return [];
        }

        var discoveredFilesByAbsolutePath = seedFiles
            .ToDictionary(static file => file.AbsolutePath, FileSystemPaths.Comparer);
        var pendingFiles = new Queue<DiscoveredFile>(seedFiles);
        var parsedFiles = new List<TypeScriptParsedFile>(seedFiles.Count);

        while (pendingFiles.Count > 0)
        {
            ct.ThrowIfCancellationRequested();

            var discoveredFile = pendingFiles.Dequeue();
            var parsedFile = await TryParseSourceFile(discoveredFile, ct);
            if (parsedFile is null)
            {
                continue;
            }

            parsedFiles.Add(parsedFile);
            await EnqueueImportedFiles(parsedFile, discoveredFilesByAbsolutePath, pendingFiles, ct);
        }

        return
        [
            .. parsedFiles
                .OrderBy(static file => file.DiscoveredFile.RelativeFilePath, FileSystemPaths.Comparer)
        ];
    }

    private async Task<TypeScriptParsedFile?> TryParseSourceFile(DiscoveredFile discoveredFile, CancellationToken ct)
    {
        string sourceText;
        try
        {
            sourceText = await fileSystem.File.ReadAllTextAsync(discoveredFile.AbsolutePath, ct);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new TypeScriptSourceException(discoveredFile.RelativeFilePath, exception.Message, exception);
        }

        if (TypeScriptGeneratedFileDetector.IsGenerated(discoveredFile.RelativeFilePath, sourceText))
        {
            return null;
        }

        try
        {
            return new TypeScriptParsedFile(
                discoveredFile,
                TypeScriptParser.Parse(discoveredFile.RelativeFilePath, sourceText, ct));
        }
        catch (TypeScriptParseLimitException exception)
        {
            throw new TypeScriptSourceException(discoveredFile.RelativeFilePath, exception.Message, exception);
        }
    }

    private async Task EnqueueImportedFiles(
        TypeScriptParsedFile parsedFile,
        Dictionary<string, DiscoveredFile> discoveredFilesByAbsolutePath,
        Queue<DiscoveredFile> pendingFiles,
        CancellationToken ct)
    {
        foreach (var importPath in CollectModuleSpecifiers(parsedFile.RootNode, ct))
        {
            var resolvedImportPath = tsConfigResolver.ResolveImport(
                importPath,
                parsedFile.DiscoveredFile.AbsolutePath,
                ct);
            if (string.IsNullOrWhiteSpace(resolvedImportPath) ||
                discoveredFilesByAbsolutePath.ContainsKey(resolvedImportPath) ||
                !repositoryWorkspace.IsSameOrSubPath(resolvedImportPath))
            {
                continue;
            }

            var repositoryFilesByAbsolutePath = await GetRepositoryFilesByAbsolutePath(ct);
            if (!repositoryFilesByAbsolutePath.TryGetValue(resolvedImportPath, out var importedFile))
            {
                continue;
            }

            discoveredFilesByAbsolutePath[importedFile.AbsolutePath] = importedFile;
            pendingFiles.Enqueue(importedFile);
        }
    }

    private async Task<IReadOnlyDictionary<string, DiscoveredFile>> GetRepositoryFilesByAbsolutePath(
        CancellationToken ct)
    {
        if (_repositoryFilesByAbsolutePath is not null)
        {
            return _repositoryFilesByAbsolutePath;
        }

        var repositoryFiles = FilterIndexedFiles(
            await fileDiscoverer.GetAllowedFiles(
                repositoryWorkspace.RootPath,
                TypeScriptIndexingPathRules.IncludeGlobs,
                ct));
        _repositoryFilesByAbsolutePath = repositoryFiles
            .ToDictionary(static file => file.AbsolutePath, FileSystemPaths.Comparer);

        return _repositoryFilesByAbsolutePath;
    }

    private static IEnumerable<string> CollectModuleSpecifiers(SourceFile root, CancellationToken ct)
    {
        foreach (var statement in root.Statements ?? [])
        {
            if (TypeScriptSyntax.GetModuleSpecifier(statement) is { Length: > 0 } staticSpecifier)
            {
                yield return staticSpecifier;
            }
        }

        foreach (var call in root.DescendantsAndSelf(ct).OfType<CallExpression>())
        {
            if (TypeScriptSyntax.TryGetDynamicImportSpecifier(call, out var dynamicSpecifier))
            {
                yield return dynamicSpecifier;
            }
        }
    }
}
