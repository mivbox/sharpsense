using SharpSense.Application.Indexing.Models;
using SharpSense.Infrastructure.Indexing.Markdown;
using SharpSense.Infrastructure.Storage;
using System.Collections.Concurrent;
using System.IO.Abstractions;

namespace SharpSense.Infrastructure.Indexing.Watching;

internal sealed partial class WorkspaceWatcher
{
    private sealed class WatchSession : IDisposable
    {
        private readonly WorkspaceWatcher _owner;
        private readonly string _repositoryRoot;
        private readonly SemaphoreSlim _signal = new(0, int.MaxValue);
        private readonly WorkspaceIgnoreRules _ignoreRules;
        private readonly ConcurrentDictionary<string, byte> _knownDirectories;
        private readonly HashSet<string> _knownMarkdownPaths;
        private readonly object _stateGate = new();
        private readonly ConcurrentQueue<WorkspaceFileChange> _pendingChanges = new();
        private bool _ready;
        private int _pendingChangeCount;
        private Exception? _fatalWatchException;

        public WatchSession(
            WorkspaceWatcher owner,
            string repositoryRoot,
            CancellationToken ct)
        {
            _owner = owner;
            _repositoryRoot = repositoryRoot;
            _ignoreRules = new WorkspaceIgnoreRules(owner._fileSystem, repositoryRoot);
            _knownDirectories = owner.CreateKnownDirectories(repositoryRoot, _ignoreRules);
            _knownMarkdownPaths = owner.CreateKnownMarkdownPaths(repositoryRoot, _ignoreRules, ct);
        }

        public void Attach(IFileSystemWatcher fileWatcher, IFileSystemWatcher directoryWatcher)
        {
            fileWatcher.Changed += (_, args) => HandleChanged(args.FullPath);
            fileWatcher.Created += (_, args) => HandleCreated(args.FullPath);
            fileWatcher.Deleted += (_, args) => HandleDeleted(args.FullPath);
            fileWatcher.Renamed += (_, args) => HandleRenamed(args.OldFullPath, args.FullPath);
            fileWatcher.Error += (_, args) => RequestFatalError(args.GetException());
            directoryWatcher.Changed += (_, args) => HandleChanged(args.FullPath);
            directoryWatcher.Created += (_, args) => HandleCreated(args.FullPath);
            directoryWatcher.Deleted += (_, args) => HandleDeleted(args.FullPath, isDirectory: true);
            directoryWatcher.Renamed += (_, args) => HandleRenamed(args.OldFullPath, args.FullPath, isDirectory: true);
            directoryWatcher.Error += (_, args) => RequestFatalError(args.GetException());
            fileWatcher.EnableRaisingEvents = true;
            directoryWatcher.EnableRaisingEvents = true;
        }

        public async Task ReconcileInitialChanges(
            Func<IReadOnlyList<WorkspaceFileChange>, CancellationToken, Task> onBatchChanged,
            CancellationToken ct)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                ThrowIfFatal();

                IReadOnlyList<WorkspaceFileChange> bufferedChanges;
                lock (_stateGate)
                {
                    Interlocked.Exchange(ref _pendingChangeCount, 0);
                    bufferedChanges = DrainChanges(_pendingChanges);
                    if (bufferedChanges.Count == 0)
                    {
                        // A file can disappear between inventory and subscription. Never
                        // retain that stale baseline when classifying its future creation.
                        _knownMarkdownPaths.RemoveWhere(path => !_owner._fileSystem.File.Exists(path));
                        _ready = true;
                    }
                }

                if (bufferedChanges.Count == 0)
                {
                    break;
                }

                RefreshIgnoreRules(bufferedChanges);
                await onBatchChanged(bufferedChanges, ct);
            }
        }

        public async Task PumpChanges(
            Func<IReadOnlyList<WorkspaceFileChange>, CancellationToken, Task> onBatchChanged,
            CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                await _signal.WaitAsync(ct);
                ThrowIfFatal();

                await Task.Delay(_owner._debounceDelay, ct);
                ThrowIfFatal();

                Interlocked.Exchange(ref _pendingChangeCount, 0);
                var changedFiles = DrainChanges(_pendingChanges);
                if (changedFiles.Count == 0)
                {
                    continue;
                }

                ThrowIfFatal();
                RefreshIgnoreRules(changedFiles);
                await onBatchChanged(changedFiles, ct);
            }
        }

        public void Dispose() => _signal.Dispose();

        private void ThrowIfFatal()
        {
            if (Volatile.Read(ref _fatalWatchException) is { } exception)
            {
                throw CreateFatalWatchException(exception);
            }
        }

        private void RefreshIgnoreRules(IReadOnlyList<WorkspaceFileChange> changes)
        {
            if (changes.SelectMany(change => change.GetAffectedPaths())
                .Any(path =>
                    _owner.TryGetRepositoryRelativePath(_repositoryRoot, path, out var relativePath) &&
                    string.Equals(relativePath, ".gitignore", FileSystemPaths.Comparison)))
            {
                _ignoreRules.Reload();
            }
        }

        private bool IsFastPathIgnored(
            string path,
            WorkspaceFileChangeAction action = WorkspaceFileChangeAction.Modified)
            => !_owner.IsRelevantPath(_repositoryRoot, path, _ignoreRules, action);

        private void HandleChanged(string fullPath)
        {
            if (IsFastPathIgnored(fullPath) || _owner._fileSystem.Directory.Exists(fullPath))
            {
                return;
            }

            lock (_stateGate)
            {
                EnqueueChange(
                    new WorkspaceFileChange(
                        ClassifyMarkdownChange(fullPath, WorkspaceFileChangeAction.Modified),
                        NewPath: fullPath));
            }
        }

        private void HandleCreated(string fullPath)
        {
            if (IsFastPathIgnored(fullPath, WorkspaceFileChangeAction.Added))
            {
                return;
            }

            if (_owner._fileSystem.Directory.Exists(fullPath))
            {
                _owner.AddKnownDirectoryTree(_knownDirectories, _repositoryRoot, fullPath, _ignoreRules);

                return;
            }

            lock (_stateGate)
            {
                EnqueueChange(
                    new WorkspaceFileChange(
                        ClassifyMarkdownChange(fullPath, WorkspaceFileChangeAction.Added),
                        NewPath: fullPath));
            }
        }

        private WorkspaceFileChangeAction ClassifyMarkdownChange(string fullPath, WorkspaceFileChangeAction action)
        {
            if (!MarkdownFileTypes.IsMarkdown(fullPath) ||
                !_owner.IsRelevantPath(_repositoryRoot, fullPath, _ignoreRules))
            {
                return action;
            }

            var path = _owner.NormalizeDirectoryPath(fullPath);
            if (!_owner._fileSystem.File.Exists(path))
            {
                _knownMarkdownPaths.Remove(path);

                return WorkspaceFileChangeAction.Added;
            }

            var known = !_knownMarkdownPaths.Add(path);
            // Some platforms deliver Changed before Created, possibly in another batch.
            // The first observation of new membership must always trigger a full refresh.
            if (!known)
            {
                return WorkspaceFileChangeAction.Added;
            }

            // macOS can report Created as well as Changed for an existing document write.
            // Initial workers still need raw Added events because they can observe
            // different file membership; normalization starts after reconciliation.
            return _ready ? WorkspaceFileChangeAction.Modified : action;
        }

        private void HandleDeleted(string fullPath, bool isDirectory = false)
        {
            if (IsFastPathIgnored(
                    fullPath,
                    isDirectory ? WorkspaceFileChangeAction.DirectoryDeleted : WorkspaceFileChangeAction.Deleted))
            {
                return;
            }

            lock (_stateGate)
            {
                ForgetMarkdownPaths(fullPath);
                if (_owner.RemoveKnownDirectoryTree(_knownDirectories, fullPath) || isDirectory)
                {
                    EnqueueChange(
                        new WorkspaceFileChange(
                            WorkspaceFileChangeAction.DirectoryDeleted,
                            OldPath: fullPath));
                }
                else
                {
                    EnqueueChange(
                        new WorkspaceFileChange(
                            WorkspaceFileChangeAction.Deleted,
                            OldPath: fullPath));
                }
            }
        }

        private void HandleRenamed(
            string oldFullPath,
            string newFullPath,
            bool isDirectory = false)
        {
            var oldFastPathIgnored = IsFastPathIgnored(
                oldFullPath,
                isDirectory ? WorkspaceFileChangeAction.DirectoryRenamed : WorkspaceFileChangeAction.Renamed);
            var newFastPathIgnored = IsFastPathIgnored(
                newFullPath,
                isDirectory ? WorkspaceFileChangeAction.DirectoryRenamed : WorkspaceFileChangeAction.Renamed);

            if (oldFastPathIgnored && newFastPathIgnored)
            {
                return;
            }

            lock (_stateGate)
            {
                ForgetMarkdownPaths(oldFullPath);
                ForgetMarkdownPaths(newFullPath);
                if (_owner.RemoveKnownDirectoryTree(_knownDirectories, oldFullPath) ||
                    isDirectory ||
                    _owner._fileSystem.Directory.Exists(newFullPath))
                {
                    _owner.AddKnownDirectoryTree(_knownDirectories, _repositoryRoot, newFullPath, _ignoreRules);
                    EnqueueChange(
                        new WorkspaceFileChange(
                            WorkspaceFileChangeAction.DirectoryRenamed,
                            oldFullPath,
                            newFullPath));

                    return;
                }

                EnqueueChanges(
                    _owner.CreateRenameChanges(
                        _repositoryRoot,
                        oldFullPath,
                        newFullPath,
                        _ignoreRules));
            }
        }

        private void ForgetMarkdownPaths(string path)
        {
            var normalized = _owner.NormalizeDirectoryPath(path);
            _knownMarkdownPaths.RemoveWhere(known => IsSameOrSubPath(known, normalized));
        }

        private void EnqueueChange(WorkspaceFileChange changedFile)
        {
            if (!_owner.IsRelevantChange(_repositoryRoot, changedFile, _ignoreRules))
            {
                return;
            }

            lock (_stateGate)
            {
                _pendingChanges.Enqueue(changedFile);
                if (Interlocked.Increment(ref _pendingChangeCount) == 1)
                {
                    ReleaseSignal();
                }
            }
        }

        private void EnqueueChanges(IEnumerable<WorkspaceFileChange> changedFiles)
        {
            foreach (var changedFile in changedFiles)
            {
                EnqueueChange(changedFile);
            }
        }

        private void RequestFatalError(Exception? exception)
        {
            var watchException = exception ??
                new InvalidOperationException("The file system watcher reported an unknown fatal error.");

            if (Interlocked.CompareExchange(ref _fatalWatchException, watchException, null) is not null)
            {
                return;
            }

            _logger.Warning(watchException, "Workspace watcher encountered a fatal file system watcher error.");
            ReleaseSignal();
        }

        private void ReleaseSignal()
        {
            try
            {
                _signal.Release();
            }
            catch (ObjectDisposedException)
            {
                // Watcher disposal races with late OS callbacks; ignore signals after shutdown.
            }
        }
    }
}
