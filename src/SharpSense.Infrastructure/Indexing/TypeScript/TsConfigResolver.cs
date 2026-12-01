using SharpSense.Application.Indexing.Models;
using SharpSense.Infrastructure.Storage;
using System.IO.Abstractions;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SharpSense.Infrastructure.Indexing.TypeScript;

internal sealed partial class TsConfigResolver(
    IRepositoryWorkspace repositoryWorkspace,
    IFileSystem fileSystem)
{
    private readonly JsonSerializerOptions _serializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private readonly Dictionary<string, ResolvedTsConfig> _configCache = new(FileSystemPaths.Comparer);
    private readonly Dictionary<string, ResolvedTsConfig> _sourceConfigs = new(FileSystemPaths.Comparer);
    private readonly HashSet<string> _resolutionInputPaths = new(FileSystemPaths.Comparer);
    private Dictionary<string, string>? _workspacePackageRootsByName;

    public IReadOnlyCollection<string> ResolutionInputPaths => _resolutionInputPaths;

    public void ClearCache()
    {
        _configCache.Clear();
        _sourceConfigs.Clear();
        _resolutionInputPaths.Clear();
        _workspacePackageRootsByName = null;
    }

    public IReadOnlyList<string> GetReferencedConfigPaths(string targetPath)
    {
        var configPath = GetTargetConfigPath(targetPath);
        if (configPath is null)
        {
            return [];
        }

        var visited = new HashSet<string>(FileSystemPaths.Comparer) { configPath };
        var pending = new Queue<string>();
        pending.Enqueue(configPath);
        var result = new List<string>();
        while (pending.TryDequeue(out var path))
        {
            foreach (var reference in LoadConfig(path).References)
            {
                var referencedConfig = fileSystem.Directory.Exists(reference)
                    ? fileSystem.Path.Combine(reference, "tsconfig.json")
                    : reference;
                if (repositoryWorkspace.IsSameOrSubPath(referencedConfig) && visited.Add(referencedConfig))
                {
                    result.Add(referencedConfig);
                    pending.Enqueue(referencedConfig);
                }
            }
        }

        return result;
    }

    public IReadOnlyList<DiscoveredFile> FilterRootFiles(string targetPath, IReadOnlyList<DiscoveredFile> files)
    {
        var configPath = GetTargetConfigPath(targetPath);
        if (configPath is null)
        {
            return files;
        }

        var config = LoadConfig(configPath);
        var explicitFiles = (config.Files ?? []).ToHashSet(FileSystemPaths.Comparer);
        var includes = config.Includes ??
            (config.Files is null
                ?
                [
                    fileSystem.Path.Combine(
                        config.ConfigDirectoryPath,
                        "**/*")
                ]
                : []);
        var selectedFiles = files
            .Where(file => explicitFiles.Contains(file.AbsolutePath) ||
                includes.Any(pattern => MatchesPattern(file.AbsolutePath, pattern)) &&
                !config.Excludes.Any(pattern => MatchesPattern(file.AbsolutePath, pattern)))
            .ToArray();
        foreach (var file in selectedFiles)
        {
            // Discovery visits explicit target before references. First owning configuration
            // wins when inputs overlap; referenced project roots bind before following imports.
            _sourceConfigs.TryAdd(GetAbsolutePath(file.AbsolutePath), config);
        }

        return selectedFiles;
    }

    public bool HasTargetConfiguration(string targetPath)
        => GetTargetConfigPath(targetPath) is not null;

    private string? GetTargetConfigPath(string targetPath)
    {
        var absolute = GetAbsolutePath(
            fileSystem.Path.IsPathRooted(targetPath)
                ? targetPath
                : fileSystem.Path.Combine(repositoryWorkspace.RootPath, targetPath));
        var config = absolute;
        if (!absolute.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            if (!fileSystem.Directory.Exists(absolute))
            {
                return null;
            }

            config = fileSystem.Path.Combine(absolute, "tsconfig.json");
            if (!fileSystem.File.Exists(config))
            {
                return null;
            }
        }

        // Repository discovery resolves symlinked roots. Config patterns must use that same
        // physical path (for example /var and /private/var on macOS) before matching candidates.
        return fileSystem.Path.Combine(
            repositoryWorkspace.RootPath,
            repositoryWorkspace.ToRepositoryRelativePath(config));
    }

    private static bool MatchesPattern(string path, string pattern)
    {
        pattern = pattern.Replace('\\', '/');
        var lastSegment = pattern[(pattern.LastIndexOf('/') + 1)..];
        if (!lastSegment.Contains('*') && !lastSegment.Contains('?') && !lastSegment.Contains('.'))
        {
            pattern = pattern.TrimEnd('/') + "/**/*";
        }

        var expression = "^" +
            Regex.Escape(pattern)
                .Replace(@"\*\*/", "(?:.*/)?", StringComparison.Ordinal)
                .Replace(@"\*", "[^/]*", StringComparison.Ordinal)
                .Replace(@"\?", "[^/]", StringComparison.Ordinal) +
            "$";

        return Regex.IsMatch(
            path.Replace('\\', '/'),
            expression,
            OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase : RegexOptions.None,
            TimeSpan.FromSeconds(1));
    }

    public string? ResolveImport(
        string importPath,
        string sourceFilePath,
        CancellationToken ct = default)
    {
        try
        {
            ct.ThrowIfCancellationRequested();

            return ResolveImportCore(importPath, sourceFilePath, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            ClearCache();
            throw;
        }
    }

    private string? ResolveImportCore(
        string importPath,
        string sourceFilePath,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(importPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceFilePath);

        var absoluteSourceFilePath = GetAbsolutePath(sourceFilePath);
        var sourceDirectoryPath = fileSystem.Path.GetDirectoryName(absoluteSourceFilePath) ??
            throw new InvalidOperationException(
                $"Unable to determine the source directory for '{absoluteSourceFilePath}'.");
        var resolvedConfig = _sourceConfigs.GetValueOrDefault(absoluteSourceFilePath) ??
            FindNearestConfig(absoluteSourceFilePath);

        if (IsRelativeImport(importPath))
        {
            return BindImportedSource(
                ResolveModulePath(
                    fileSystem.Path.Combine(
                        sourceDirectoryPath,
                        importPath)),
                resolvedConfig);
        }

        if (resolvedConfig is not null && TryResolveConfiguredImport(importPath, resolvedConfig) is { } configuredPath)
        {
            return BindImportedSource(configuredPath, resolvedConfig);
        }

        if (TryResolveWorkspacePackageImport(importPath, ct) is { } workspacePackagePath)
        {
            return BindImportedSource(workspacePackagePath, resolvedConfig);
        }

        return null;
    }

    private string? TryResolveConfiguredImport(string importPath, ResolvedTsConfig resolvedConfig)
    {
        foreach (var pathMapping in GetOrderedPathMappings(resolvedConfig.PathMappings))
        {
            if (!TryMatchPattern(pathMapping.Pattern, importPath, out var wildcardValue))
            {
                continue;
            }

            foreach (var targetPattern in pathMapping.TargetPatterns)
            {
                var candidate = fileSystem.Path.Combine(
                    resolvedConfig.BaseUrlPath ?? pathMapping.ConfigDirectoryPath,
                    ApplyWildcard(targetPattern, wildcardValue));
                if (ResolveModulePath(candidate) is { } resolvedPath)
                {
                    return resolvedPath;
                }
            }

            // Only the best matching paths key is eligible; its target list supplies fallbacks.
            break;
        }

        return resolvedConfig.BaseUrlPath is not null
            ? ResolveModulePath(fileSystem.Path.Combine(resolvedConfig.BaseUrlPath, importPath))
            : null;
    }

    private string? BindImportedSource(string? path, ResolvedTsConfig? config)
    {
        if (path is not null && config is not null)
        {
            _sourceConfigs.TryAdd(path, config);
        }

        return path;
    }

    private ResolvedTsConfig? FindNearestConfig(string sourceFilePath)
    {
        var currentDirectoryPath = fileSystem.Path.GetDirectoryName(sourceFilePath);

        while (!string.IsNullOrWhiteSpace(currentDirectoryPath) &&
               repositoryWorkspace.IsSameOrSubPath(currentDirectoryPath))
        {
            var tsConfigPath = fileSystem.Path.Combine(currentDirectoryPath, "tsconfig.json");
            if (fileSystem.File.Exists(tsConfigPath))
            {
                return LoadConfig(tsConfigPath);
            }

            if (IsRepositoryRoot(currentDirectoryPath))
            {
                break;
            }

            currentDirectoryPath = fileSystem.DirectoryInfo.New(currentDirectoryPath).Parent?.FullName;
        }

        return null;
    }

    private ResolvedTsConfig LoadConfig(string configPath)
    {
        var absoluteConfigPath = GetAbsolutePath(configPath);
        if (_configCache.TryGetValue(absoluteConfigPath, out var cachedConfig))
        {
            return cachedConfig;
        }

        return _configCache[absoluteConfigPath] = LoadConfigCore(
            absoluteConfigPath,
            new HashSet<string>(FileSystemPaths.Comparer));
    }

    private ResolvedTsConfig LoadConfigCore(
        string configPath,
        HashSet<string> visitedConfigPaths)
    {
        var absoluteConfigPath = GetAbsolutePath(configPath);
        if (_configCache.TryGetValue(absoluteConfigPath, out var cachedConfig))
        {
            return cachedConfig;
        }

        if (!visitedConfigPaths.Add(absoluteConfigPath))
        {
            throw new InvalidDataException($"Detected a circular tsconfig extends chain at '{absoluteConfigPath}'.");
        }

        var configDirectoryPath = fileSystem.Path.GetDirectoryName(absoluteConfigPath) ??
            throw new InvalidOperationException(
                $"Unable to determine the tsconfig directory for '{absoluteConfigPath}'.");
        var configDocument = ReadConfig(absoluteConfigPath);
        var baseConfig = LoadInheritedConfig(
            configDocument.Extends,
            absoluteConfigPath,
            configDirectoryPath,
            visitedConfigPaths);

        visitedConfigPaths.Remove(absoluteConfigPath);

        var resolvedConfig = BuildResolvedConfig(
            absoluteConfigPath,
            configDirectoryPath,
            configDocument,
            baseConfig);
        _configCache[absoluteConfigPath] = resolvedConfig;

        return resolvedConfig;
    }

    private ResolvedTsConfig BuildResolvedConfig(
        string absoluteConfigPath,
        string configDirectoryPath,
        TsConfigDocument configDocument,
        ResolvedTsConfig? baseConfig)
    {
        var compilerOptions = configDocument.CompilerOptions;
        var hasPathMappings = compilerOptions?.Paths is not null || baseConfig?.HasPathMappings == true;
        var hasExcludes = configDocument.Exclude is not null || baseConfig?.HasExcludes == true;

        return new ResolvedTsConfig(
            absoluteConfigPath,
            configDirectoryPath,
            ResolveBaseUrl(compilerOptions?.BaseUrl, baseConfig, configDirectoryPath),
            BuildPathMappings(compilerOptions?.Paths, baseConfig, configDirectoryPath),
            hasPathMappings,
            ResolvePatterns(configDocument.Files, configDirectoryPath) ?? baseConfig?.Files,
            ResolvePatterns(configDocument.Include, configDirectoryPath) ?? baseConfig?.Includes,
            ResolveExcludes(configDocument.Exclude, compilerOptions?.OutDir, baseConfig, configDirectoryPath),
            hasExcludes,
            ResolveReferences(configDocument.References, configDirectoryPath));
    }

    private string? ResolveBaseUrl(
        string? baseUrl,
        ResolvedTsConfig? baseConfig,
        string configDirectoryPath)
        => !string.IsNullOrWhiteSpace(baseUrl)
            ? GetAbsolutePath(fileSystem.Path.Combine(configDirectoryPath, baseUrl))
            : baseConfig?.BaseUrlPath;

    private string[] ResolveExcludes(
        string[]? exclude,
        string? outDir,
        ResolvedTsConfig? baseConfig,
        string configDirectoryPath)
    {
        var excludes = ResolvePatterns(exclude, configDirectoryPath) ?? baseConfig?.Excludes ?? [];
        if (string.IsNullOrWhiteSpace(outDir))
        {
            return excludes;
        }

        return [.. excludes, GetAbsolutePath(fileSystem.Path.Combine(configDirectoryPath, outDir))];
    }

    private string[] ResolveReferences(TsConfigReference[]? references, string configDirectoryPath)
        => references
            ?.Select(reference => GetAbsolutePath(fileSystem.Path.Combine(configDirectoryPath, reference.Path)))
            .ToArray() ?? [];

    private ResolvedTsConfig? LoadInheritedConfig(
        JsonElement extendsElement,
        string absoluteConfigPath,
        string configDirectoryPath,
        HashSet<string> visitedConfigPaths)
    {
        var extendsPaths = ReadExtendsPaths(extendsElement, absoluteConfigPath);

        ResolvedTsConfig? baseConfig = null;
        foreach (var extendsPath in extendsPaths)
        {
            var inherited = LoadConfigCore(ResolveExtendsPath(configDirectoryPath, extendsPath), visitedConfigPaths);
            baseConfig = baseConfig is null ? inherited : MergeInheritedConfigs(baseConfig, inherited);
        }

        return baseConfig;
    }

    private static string[] ReadExtendsPaths(JsonElement extendsElement, string absoluteConfigPath)
        => extendsElement.ValueKind switch
        {
            JsonValueKind.String => [extendsElement.GetString()!],
            JsonValueKind.Array => extendsElement.EnumerateArray()
                .Select(value => value.ValueKind == JsonValueKind.String
                    ? value.GetString()!
                    : throw new InvalidDataException(
                        $"The tsconfig 'extends' entries in '{absoluteConfigPath}' must be strings."))
                .ToArray(),
            JsonValueKind.Undefined or JsonValueKind.Null => [],
            _ => throw new InvalidDataException(
                $"The tsconfig 'extends' value in '{absoluteConfigPath}' must be a string or an array of strings.")
        };

    private static ResolvedTsConfig MergeInheritedConfigs(ResolvedTsConfig baseConfig, ResolvedTsConfig inherited)
        => inherited with
        {
            BaseUrlPath = inherited.BaseUrlPath ?? baseConfig.BaseUrlPath,
            PathMappings = inherited.HasPathMappings ? inherited.PathMappings : baseConfig.PathMappings,
            HasPathMappings = inherited.HasPathMappings || baseConfig.HasPathMappings,
            Files = inherited.Files ?? baseConfig.Files,
            Includes = inherited.Includes ?? baseConfig.Includes,
            Excludes = inherited.HasExcludes ? inherited.Excludes : baseConfig.Excludes,
            HasExcludes = inherited.HasExcludes || baseConfig.HasExcludes
        };

    private static PathMapping[] BuildPathMappings(
        Dictionary<string, string[]>? configuredPaths,
        ResolvedTsConfig? baseConfig,
        string configDirectoryPath)
    {
        // compilerOptions.paths replaces the inherited object, including an explicitly empty object.
        if (configuredPaths is null)
        {
            return baseConfig is null ? [] : [.. baseConfig.PathMappings];
        }

        var resolvedPathMappings = new Dictionary<string, PathMapping>(FileSystemPaths.Comparer);
        foreach (var pathEntry in configuredPaths)
        {
            if (string.IsNullOrWhiteSpace(pathEntry.Key))
            {
                continue;
            }

            var targetPatterns = pathEntry.Value
                .Where(static targetPath => !string.IsNullOrWhiteSpace(targetPath))
                .ToArray();
            if (targetPatterns.Length == 0)
            {
                continue;
            }

            resolvedPathMappings[pathEntry.Key] = new PathMapping(
                pathEntry.Key,
                targetPatterns,
                configDirectoryPath);
        }

        return [.. resolvedPathMappings.Values];
    }

    private string[]? ResolvePatterns(string[]? patterns, string directory)
        => patterns?.Select(pattern => GetAbsolutePath(fileSystem.Path.Combine(directory, pattern)))
            .ToArray();

    private TsConfigDocument ReadConfig(string configPath)
    {
        if (!fileSystem.File.Exists(configPath))
        {
            throw new FileNotFoundException(
                $"The tsconfig file '{configPath}' was not found.",
                configPath);
        }

        var rawContent = fileSystem.File.ReadAllText(configPath);

        return JsonSerializer.Deserialize<TsConfigDocument>(rawContent, _serializerOptions) ?? new TsConfigDocument();
    }

    private string ResolveExtendsPath(
        string configDirectoryPath,
        string extendsPath)
    {
        var candidatePath = ResolveExtendsCandidatePath(configDirectoryPath, extendsPath);

        if (fileSystem.Directory.Exists(candidatePath))
        {
            candidatePath = fileSystem.Path.Combine(candidatePath, "tsconfig.json");
        }
        else if (!candidatePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
                 !fileSystem.File.Exists(candidatePath))
        {
            candidatePath += ".json";
        }

        if (!fileSystem.File.Exists(candidatePath))
        {
            throw new FileNotFoundException(
                $"The extended tsconfig file '{candidatePath}' was not found.",
                candidatePath);
        }

        return GetAbsolutePath(candidatePath);
    }

    private string ResolveExtendsCandidatePath(
        string configDirectoryPath,
        string extendsPath)
    {
        if (fileSystem.Path.IsPathRooted(extendsPath))
        {
            return extendsPath;
        }

        if (IsPackageExtendsPath(extendsPath) &&
            TryResolvePackageExtendsPath(configDirectoryPath, extendsPath) is { } packageExtendsPath)
        {
            return packageExtendsPath;
        }

        return fileSystem.Path.Combine(configDirectoryPath, extendsPath);
    }

    private string? TryResolvePackageExtendsPath(
        string configDirectoryPath,
        string extendsPath)
    {
        var currentDirectoryPath = configDirectoryPath;

        while (!string.IsNullOrWhiteSpace(currentDirectoryPath) &&
               repositoryWorkspace.IsSameOrSubPath(currentDirectoryPath))
        {
            var candidatePath = fileSystem.Path.Combine(currentDirectoryPath, "node_modules", extendsPath);
            if (fileSystem.Directory.Exists(candidatePath))
            {
                return fileSystem.Path.Combine(candidatePath, "tsconfig.json");
            }

            if (fileSystem.File.Exists(candidatePath))
            {
                return candidatePath;
            }

            if (!candidatePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                var jsonCandidatePath = candidatePath + ".json";
                if (fileSystem.File.Exists(jsonCandidatePath))
                {
                    return jsonCandidatePath;
                }
            }

            if (IsRepositoryRoot(currentDirectoryPath))
            {
                break;
            }

            currentDirectoryPath = fileSystem.DirectoryInfo.New(currentDirectoryPath).Parent?.FullName;
        }

        return null;
    }

    private sealed record ResolvedTsConfig(
        string ConfigPath,
        string ConfigDirectoryPath,
        string? BaseUrlPath,
        IReadOnlyList<PathMapping> PathMappings,
        bool HasPathMappings,
        string[]? Files,
        string[]? Includes,
        string[] Excludes,
        bool HasExcludes,
        string[] References);

    private sealed record PathMapping(
        string Pattern,
        IReadOnlyList<string> TargetPatterns,
        string ConfigDirectoryPath);

    private sealed record TsConfigDocument(
        JsonElement Extends = default,
        string[]? Files = null,
        string[]? Include = null,
        string[]? Exclude = null,
        TsConfigReference[]? References = null,
        TsConfigCompilerOptions? CompilerOptions = null);

    private sealed record TsConfigCompilerOptions(
        string? BaseUrl = null,
        Dictionary<string, string[]>? Paths = null,
        string? OutDir = null);

    private sealed record TsConfigReference(string Path = "");

    private sealed record PackageManifestDocument(string? Name = null);
}
