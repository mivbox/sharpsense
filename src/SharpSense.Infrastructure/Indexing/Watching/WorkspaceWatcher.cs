using Serilog;
using SharpSense.Application.Indexing.Abstractions;
using SharpSense.Application.Indexing.Models;
using System.Collections.Concurrent;
using System.IO.Abstractions;

namespace SharpSense.Infrastructure.Indexing.Watching;

internal sealed partial class WorkspaceWatcher : IWorkspaceWatcher
{
    private static readonly ILogger _logger = Log.ForContext<WorkspaceWatcher>();
    private readonly IFileSystem _fileSystem;
    private readonly IFileSystemWatcherFactory _watcherFactory;
    private readonly TimeSpan _debounceDelay;
    private readonly IWorkspaceChangeFilter? _changeFilter;

    public WorkspaceWatcher(
        IFileSystem fileSystem,
        IFileSystemWatcherFactory watcherFactory,
        IWorkspaceChangeFilter? changeFilter = null)
        : this(fileSystem, watcherFactory, TimeSpan.FromMilliseconds(250), changeFilter)
    {
    }

    internal WorkspaceWatcher(
        IFileSystem fileSystem,
        IFileSystemWatcherFactory watcherFactory,
        TimeSpan debounceDelay,
        IWorkspaceChangeFilter? changeFilter = null)
    {
        _changeFilter = changeFilter;
        _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
        _watcherFactory = watcherFactory ?? throw new ArgumentNullException(nameof(watcherFactory));

        if (debounceDelay < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(debounceDelay));
        }

        _debounceDelay = debounceDelay;
    }

    public async Task Watch(
        string repositoryRoot,
        Func<IReadOnlyList<WorkspaceFileChange>, CancellationToken, Task> onBatchChanged,
        CancellationToken ct,
        Func<CancellationToken, Task>? initialize = null,
        Action? onReady = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryRoot);
        ArgumentNullException.ThrowIfNull(onBatchChanged);

        var normalizedRepositoryRoot = _fileSystem.Path.TrimEndingDirectorySeparator(
            _fileSystem.Path.GetFullPath(repositoryRoot));
        var watchers = CreateWatchers(normalizedRepositoryRoot);
        using var fileWatcher = watchers.FileWatcher;
        using var directoryWatcher = watchers.DirectoryWatcher;
        using var session = new WatchSession(this, normalizedRepositoryRoot, ct);

        session.Attach(fileWatcher, directoryWatcher);

        // Initial scans can take minutes. Keep subscriptions active throughout the
        // scan and reconcile its queued edits before advertising a current index.
        if (initialize is not null)
        {
            await initialize(ct);
        }

        await session.ReconcileInitialChanges(onBatchChanged, ct);
        onReady?.Invoke();
        await session.PumpChanges(onBatchChanged, ct);
    }

    private (IFileSystemWatcher FileWatcher, IFileSystemWatcher DirectoryWatcher) CreateWatchers(string repositoryRoot)
    {
        var fileWatcher = _watcherFactory.New(repositoryRoot);
        fileWatcher.IncludeSubdirectories = true;
        fileWatcher.InternalBufferSize = 64 * 1024;
        fileWatcher.NotifyFilter = NotifyFilters.CreationTime |
            NotifyFilters.FileName |
            NotifyFilters.LastWrite |
            NotifyFilters.Size;
        // Generator inputs can use any extension. Ignore rules are applied before
        // queuing events; source filtering then decides which batches need indexing.
        fileWatcher.Filters.Add("*");

        var directoryWatcher = _watcherFactory.New(repositoryRoot);
        directoryWatcher.IncludeSubdirectories = true;
        directoryWatcher.InternalBufferSize = 16 * 1024;
        directoryWatcher.NotifyFilter = NotifyFilters.DirectoryName;

        return (fileWatcher, directoryWatcher);
    }

    private static InvalidOperationException CreateFatalWatchException(Exception exception)
        => new("Workspace watcher encountered a fatal file system watcher error.", exception);

    private static IReadOnlyList<WorkspaceFileChange> DrainChanges(ConcurrentQueue<WorkspaceFileChange> pendingChanges)
    {
        var changedFiles = new List<WorkspaceFileChange>();

        while (pendingChanges.TryDequeue(out var changedFile))
        {
            changedFiles.Add(changedFile);
        }

        return changedFiles;
    }
}
