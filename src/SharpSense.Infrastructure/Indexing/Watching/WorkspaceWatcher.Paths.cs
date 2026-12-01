using SharpSense.Application.Indexing.Models;
using SharpSense.Infrastructure.Indexing.Markdown;
using SharpSense.Infrastructure.Storage;
using System.Collections.Concurrent;

namespace SharpSense.Infrastructure.Indexing.Watching;

internal sealed partial class WorkspaceWatcher
{
    private bool IsRelevantChange(
        string repositoryRoot,
        WorkspaceFileChange changedFile,
        WorkspaceIgnoreRules ignoreRules)
        => changedFile.ActionType switch
        {
            WorkspaceFileChangeAction.DirectoryDeleted or WorkspaceFileChangeAction.DirectoryRenamed
                => changedFile.GetAffectedPaths()
                    .Any(path => IsRelevantDirectoryPath(repositoryRoot, path, ignoreRules)),
            _ => changedFile.GetAffectedPaths()
                .Any(path => IsRelevantPath(repositoryRoot, path, ignoreRules, changedFile.ActionType))
        };

    private bool IsRelevantPath(
        string repositoryRoot,
        string path,
        WorkspaceIgnoreRules ignoreRules,
        WorkspaceFileChangeAction action = WorkspaceFileChangeAction.Modified,
        bool includeCompilerInputs = true)
    {
        if (!TryGetRepositoryRelativePath(repositoryRoot, path, out var relativePath))
        {
            return false;
        }

        if (IsIgnoredPath(relativePath) ||
            !string.Equals(relativePath, ".gitignore", FileSystemPaths.Comparison) &&
            ignoreRules.IsIgnored(relativePath) &&
            (!includeCompilerInputs ||
                _changeFilter?.IsRelevantCodeChange(new WorkspaceFileChange(action, NewPath: path)) != true))
        {
            return false;
        }

        return true;
    }

    private static bool IsIgnoredPath(string relativePath)
        => WorkspaceIndexingPathRules.IsIgnoredPath(relativePath);

    private bool IsRelevantDirectoryPath(
        string repositoryRoot,
        string path,
        WorkspaceIgnoreRules ignoreRules,
        bool includeCompilerInputs = true)
    {
        if (!TryGetRepositoryRelativePath(repositoryRoot, path, out var relativePath) ||
            IsIgnoredPath(relativePath) ||
            ignoreRules.IsIgnored(relativePath, directory: true) &&
            (!includeCompilerInputs ||
                _changeFilter?.IsRelevantCodeChange(
                    new WorkspaceFileChange(WorkspaceFileChangeAction.DirectoryDeleted, OldPath: path)) !=
                true))
        {
            return false;
        }

        return true;
    }

    private IEnumerable<WorkspaceFileChange> CreateRenameChanges(
        string repositoryRoot,
        string oldPath,
        string newPath,
        WorkspaceIgnoreRules ignoreRules)
    {
        var oldRelevant = IsRelevantPath(repositoryRoot, oldPath, ignoreRules, WorkspaceFileChangeAction.Renamed);
        var newRelevant = IsRelevantPath(repositoryRoot, newPath, ignoreRules, WorkspaceFileChangeAction.Renamed);

        if (oldRelevant && newRelevant)
        {
            yield return new WorkspaceFileChange(
                WorkspaceFileChangeAction.Renamed,
                oldPath,
                newPath);
            yield break;
        }

        if (oldRelevant)
        {
            yield return new WorkspaceFileChange(
                WorkspaceFileChangeAction.Deleted,
                OldPath: oldPath);
        }

        if (newRelevant)
        {
            yield return new WorkspaceFileChange(
                WorkspaceFileChangeAction.Added,
                NewPath: newPath);
        }
    }

    private ConcurrentDictionary<string, byte> CreateKnownDirectories(
        string repositoryRoot,
        WorkspaceIgnoreRules ignoreRules)
    {
        var knownDirectories = new ConcurrentDictionary<string, byte>(FileSystemPaths.Comparer);
        AddKnownDirectoryTree(knownDirectories, repositoryRoot, repositoryRoot, ignoreRules);

        return knownDirectories;
    }

    private HashSet<string> CreateKnownMarkdownPaths(
        string repositoryRoot,
        WorkspaceIgnoreRules ignoreRules,
        CancellationToken ct)
    {
        var paths = new HashSet<string>(FileSystemPaths.Comparer);
        var pending = new Stack<string>();
        pending.Push(repositoryRoot);
        while (pending.TryPop(out var directory))
        {
            ct.ThrowIfCancellationRequested();
            foreach (var file in _fileSystem.Directory.EnumerateFiles(directory))
            {
                ct.ThrowIfCancellationRequested();
                if (MarkdownFileTypes.IsMarkdown(file) &&
                    IsRelevantPath(repositoryRoot, file, ignoreRules, includeCompilerInputs: false) &&
                    (_fileSystem.FileInfo.New(file).Attributes & FileAttributes.ReparsePoint) == 0)
                {
                    paths.Add(NormalizeDirectoryPath(file));
                }
            }

            foreach (var child in _fileSystem.Directory.EnumerateDirectories(directory))
            {
                ct.ThrowIfCancellationRequested();
                if (IsRelevantDirectoryPath(repositoryRoot, child, ignoreRules, includeCompilerInputs: false) &&
                    (_fileSystem.DirectoryInfo.New(child).Attributes & FileAttributes.ReparsePoint) == 0)
                {
                    pending.Push(child);
                }
            }
        }

        return paths;
    }

    private void AddKnownDirectoryTree(
        ConcurrentDictionary<string, byte> knownDirectories,
        string repositoryRoot,
        string directoryPath,
        WorkspaceIgnoreRules ignoreRules)
    {
        var pending = new Stack<string>();
        pending.Push(directoryPath);
        while (pending.TryPop(out var directory))
        {
            if (!_fileSystem.Directory.Exists(directory) ||
                !IsRelevantDirectoryPath(repositoryRoot, directory, ignoreRules, includeCompilerInputs: false) ||
                (_fileSystem.DirectoryInfo.New(directory).Attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            knownDirectories.TryAdd(NormalizeDirectoryPath(directory), 0);
            foreach (var child in _fileSystem.Directory.EnumerateDirectories(directory))
            {
                pending.Push(child);
            }
        }
    }

    private bool RemoveKnownDirectoryTree(
        ConcurrentDictionary<string, byte> knownDirectories,
        string directoryPath)
    {
        var normalizedDirectoryPath = NormalizeDirectoryPath(directoryPath);
        var matchingDirectories = knownDirectories.Keys
            .Where(path => IsSameOrSubPath(path, normalizedDirectoryPath))
            .ToArray();

        foreach (var matchingDirectory in matchingDirectories)
        {
            knownDirectories.TryRemove(matchingDirectory, out _);
        }

        return matchingDirectories.Length > 0;
    }

    private static bool IsSameOrSubPath(
        string path,
        string rootPath)
    {
        var comparison = FileSystemPaths.Comparison;
        var rootPathWithSeparator = rootPath.EndsWith(Path.DirectorySeparatorChar) ||
            rootPath.EndsWith(Path.AltDirectorySeparatorChar)
                ? rootPath
                : rootPath + Path.DirectorySeparatorChar;

        return string.Equals(path, rootPath, comparison) || path.StartsWith(rootPathWithSeparator, comparison);
    }

    private string NormalizeDirectoryPath(string path)
        => _fileSystem.Path.TrimEndingDirectorySeparator(_fileSystem.Path.GetFullPath(path));

    private bool TryGetRepositoryRelativePath(
        string repositoryRoot,
        string path,
        out string relativePath)
    {
        var absolutePath = _fileSystem.Path.IsPathRooted(path)
            ? _fileSystem.Path.GetFullPath(path)
            : _fileSystem.Path.GetFullPath(_fileSystem.Path.Combine(repositoryRoot, path));
        relativePath = _fileSystem.Path.GetRelativePath(repositoryRoot, absolutePath);

        if (_fileSystem.Path.IsPathRooted(relativePath))
        {
            return false;
        }

        var comparison = FileSystemPaths.Comparison;

        if (string.Equals(relativePath, ".", comparison))
        {
            relativePath = string.Empty;

            return true;
        }

        if (relativePath.StartsWith(".." + Path.DirectorySeparatorChar, comparison) ||
            relativePath.StartsWith(".." + Path.AltDirectorySeparatorChar, comparison) ||
            string.Equals(relativePath, "..", comparison))
        {
            return false;
        }

        return true;
    }
}
