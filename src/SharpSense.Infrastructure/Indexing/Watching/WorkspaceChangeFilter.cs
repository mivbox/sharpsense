using Microsoft.Extensions.FileSystemGlobbing;
using Microsoft.Extensions.Options;
using SharpSense.Application.Indexing;
using SharpSense.Application.Indexing.Abstractions;
using SharpSense.Application.Indexing.Models;
using SharpSense.Application.Shared.Options;
using SharpSense.Infrastructure.Storage;

namespace SharpSense.Infrastructure.Indexing.Watching;

/// <summary>
/// Narrows repository watcher batches to selected sources and discovered semantic dependencies.
/// Retaining old dependencies until process restart also handles deletes and failed reloads safely.
/// </summary>
internal sealed class WorkspaceChangeFilter(
    IIndexingWorkspacePaths workspacePaths,
    IOptions<WorkspaceExecutionOptions> options) : IWorkspaceChangeFilter
{
    private readonly Lock _gate = new();
    private readonly StringComparer _pathComparer = FileSystemPaths.Comparer;
    private readonly Dictionary<WorkspaceSourceKind, HashSet<string>> _trackedFiles = [];
    private readonly Dictionary<WorkspaceSourceKind, HashSet<string>> _trackedDirectories = [];
    private readonly Dictionary<WorkspaceSourceKind, HashSet<string>> _declaredInputs = [];

    public bool IsRelevant(IReadOnlyList<WorkspaceFileChange> changes)
    {
        lock (_gate)
        {
            return IsRelevant(changes, options.Value.WorkspaceSources);
        }
    }

    public bool IsRelevantCodeChange(WorkspaceFileChange change)
    {
        lock (_gate)
        {
            var sources = options.Value.WorkspaceSources
                .Where(source => source.Kind != WorkspaceSourceKind.Markdown)
                .ToArray();

            // The watcher subscribes before extraction discovers linked inputs.
            // Retain ignored startup events, then filter the batch after that scan.
            if (sources.Any(source => source.Kind == WorkspaceSourceKind.CSharp) &&
                (!_trackedFiles.TryGetValue(WorkspaceSourceKind.CSharp, out var files) || files.Count == 0))
            {
                return true;
            }

            return sources.Length > 0 && IsRelevant([change], sources);
        }
    }

    private bool IsRelevant(IReadOnlyList<WorkspaceFileChange> changes, IReadOnlyList<WorkspaceSource> sources)
    {
        if (sources.Count == 0)
        {
            return true;
        }

        var markdownMatcher = new Matcher(FileSystemPaths.Comparison);
        markdownMatcher.AddIncludePatterns(
            sources
                .Where(static source => source.Kind == WorkspaceSourceKind.Markdown)
                .Select(static source => source.Path));

        return changes.Any(change => IsChangeRelevant(change, sources, markdownMatcher));
    }

    private bool IsChangeRelevant(
        WorkspaceFileChange change,
        IReadOnlyList<WorkspaceSource> sources,
        Matcher markdownMatcher)
    {
        var directoryChange = change.ActionType is WorkspaceFileChangeAction.DirectoryDeleted or
            WorkspaceFileChangeAction.DirectoryRenamed;

        foreach (var path in change.GetAffectedPaths())
        {
            if (!workspacePaths.TryToRepositoryRelativePath(path, out var relativePath) ||
                WorkspaceIndexingPathRules.IsIgnoredPath(relativePath))
            {
                continue;
            }

            if (IsPathRelevantToSources(relativePath, directoryChange, change.ActionType, sources, markdownMatcher))
            {
                return true;
            }
        }

        return false;
    }

    private bool IsPathRelevantToSources(
        string relativePath,
        bool directoryChange,
        WorkspaceFileChangeAction action,
        IReadOnlyList<WorkspaceSource> sources,
        Matcher markdownMatcher)
    {
        if (string.Equals(relativePath, ".gitignore", FileSystemPaths.Comparison))
        {
            return true;
        }

        // Directory events can remove/move selected documentation without individual
        // file events. Full reconciliation is intentionally conservative in that case.
        if (directoryChange && sources.Any(static source => source.Kind == WorkspaceSourceKind.Markdown))
        {
            return true;
        }

        if (!directoryChange && markdownMatcher.Match(relativePath).HasMatches)
        {
            return true;
        }

        return sources
            .Where(static source => source.Kind != WorkspaceSourceKind.Markdown)
            .Any(source => IsRelevantSourcePath(source, relativePath, directoryChange, action));
    }

    public void TrackSource(WorkspaceSource source, ExtractedNodes extractedNodes)
    {
        lock (_gate)
        {
            TrackSourcePaths(source, extractedNodes);
        }
    }

    private void TrackSourcePaths(WorkspaceSource source, ExtractedNodes extractedNodes)
    {
        var files = GetPaths(_trackedFiles, source.Kind);
        var directories = GetPaths(_trackedDirectories, source.Kind);
        var declaredInputs = GetPaths(_declaredInputs, source.Kind, StringComparer.OrdinalIgnoreCase);
        foreach (var path in extractedNodes.CodeNodes.Select(static node => node.RelativeFilePath))
        {
            if (workspacePaths.TryToRepositoryRelativePath(path, out var relativePath))
            {
                files.Add(relativePath);
            }
        }

        foreach (var path in extractedNodes.InputPaths ?? [])
        {
            if (workspacePaths.TryToRepositoryRelativePath(path, out var relativePath))
            {
                files.Add(relativePath);
                declaredInputs.Add(relativePath);
            }
        }

        foreach (var project in extractedNodes.Projects)
        {
            if (workspacePaths.TryToRepositoryRelativePath(project.RelativeFilePath, out var relativePath))
            {
                files.Add(relativePath);
                directories.Add(Normalize(Path.GetDirectoryName(relativePath) ?? string.Empty));
            }
        }
    }

    private bool IsRelevantSourcePath(
        WorkspaceSource source,
        string path,
        bool directoryChange,
        WorkspaceFileChangeAction action)
    {
        // Declared semantic inputs can have arbitrary extensions, including Markdown
        // generator inputs outside documentation selections. Check them before language filters.
        var files = GetPaths(_trackedFiles, source.Kind);
        var declaredInputs = GetPaths(_declaredInputs, source.Kind, StringComparer.OrdinalIgnoreCase);
        if (MatchesDeclaredInputs(declaredInputs, path, directoryChange))
        {
            return true;
        }

        if (source.Kind == WorkspaceSourceKind.TypeScript && TypeScriptIndexingPathRules.IsIgnoredPath(path))
        {
            return false;
        }

        if (MatchesTrackedFiles(files, path, directoryChange))
        {
            return true;
        }

        // New files of any extension can match an empty AdditionalFiles glob.
        // Membership is unknown until MSBuild evaluates the selected source again.
        if (source.Kind == WorkspaceSourceKind.CSharp &&
            action is WorkspaceFileChangeAction.Added or WorkspaceFileChangeAction.Renamed)
        {
            return true;
        }

        if (!directoryChange && IsLanguageConfigurationPath(source.Kind, path))
        {
            return true;
        }

        if (!directoryChange && !IsRelevantLanguageFilePath(source.Kind, path))
        {
            return false;
        }

        var directories = GetPaths(_trackedDirectories, source.Kind);
        if (directories.Any(trackedDirectory =>
                IsWithin(path, trackedDirectory) || directoryChange && IsWithin(trackedDirectory, path)))
        {
            return true;
        }

        return MatchesSelectedSourceDirectory(source, files.Count, path, directoryChange);
    }

    private static bool MatchesDeclaredInputs(
        HashSet<string> declaredInputs,
        string path,
        bool directoryChange)
    {
        // Only invalidation of already-declared inputs is conservative about casing.
        // Repository containment and selected source identity retain their original rules.
        if (declaredInputs.Contains(path))
        {
            return true;
        }

        if (!directoryChange)
        {
            return false;
        }

        var prefix = Normalize(path).TrimEnd('/') + "/";

        return declaredInputs.Any(input => input.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private bool MatchesTrackedFiles(
        HashSet<string> files,
        string path,
        bool directoryChange)
        => files.Contains(path) || directoryChange && files.Any(file => IsWithin(file, path));

    private static bool IsLanguageConfigurationPath(WorkspaceSourceKind kind, string path)
        // Build imports and TypeScript extends/references can live outside the selected
        // folders. Reevaluate those configuration files before attempting narrower filtering.
        => kind == WorkspaceSourceKind.CSharp && CSharpIndexingPathRules.IsConfigurationPath(path) ||
            kind == WorkspaceSourceKind.TypeScript &&
            Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase);

    private static bool IsRelevantLanguageFilePath(WorkspaceSourceKind kind, string path)
        => kind switch
        {
            WorkspaceSourceKind.CSharp => CSharpIndexingPathRules.IsRelevantChangePath(path),
            WorkspaceSourceKind.TypeScript => TypeScriptIndexingPathRules.IsRelevantChangePath(path),
            _ => false
        };

    private bool MatchesSelectedSourceDirectory(
        WorkspaceSource source,
        int trackedFileCount,
        string path,
        bool directoryChange)
    {
        var sourcePath = workspacePaths.ToRepositoryRelativePath(workspacePaths.GetRequiredTargetPath(source.Path));
        var sourceDirectory = source.Kind == WorkspaceSourceKind.CSharp ||
            Path.GetExtension(sourcePath).Equals(".json", StringComparison.OrdinalIgnoreCase)
                ? Normalize(Path.GetDirectoryName(sourcePath) ?? string.Empty)
                : sourcePath;
        // Solution selections may contain projects outside the solution's own directory.
        // Before their first successful extraction, conservatively retain C# source changes.
        if (trackedFileCount == 0 &&
            source.Kind == WorkspaceSourceKind.CSharp &&
            !Path.GetExtension(sourcePath).Equals(".csproj", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IsWithin(path, sourceDirectory) || directoryChange && IsWithin(sourceDirectory, path);
    }

    private HashSet<string> GetPaths(
        Dictionary<WorkspaceSourceKind, HashSet<string>> paths,
        WorkspaceSourceKind kind,
        StringComparer? comparer = null)
    {
        if (!paths.TryGetValue(kind, out var value))
        {
            value = new HashSet<string>(comparer ?? _pathComparer);
            paths[kind] = value;
        }

        return value;
    }

    private bool IsWithin(string path, string directory)
    {
        path = Normalize(path);
        directory = Normalize(directory)
            .TrimEnd('/');

        return directory is "" or "." ||
            _pathComparer.Equals(path, directory) ||
            path.StartsWith(
                directory + "/",
                FileSystemPaths.Comparison);
    }

    private static string Normalize(string path) => path.Replace('\\', '/');
}
