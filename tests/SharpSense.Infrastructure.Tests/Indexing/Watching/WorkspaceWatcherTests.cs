using AwesomeAssertions;
using Microsoft.Extensions.Options;
using Moq;
using SharpSense.Application.Indexing;
using SharpSense.Application.Indexing.Models;
using SharpSense.Application.Shared.Options;
using SharpSense.Infrastructure.Indexing;
using SharpSense.Infrastructure.Indexing.Watching;
using SharpSense.Infrastructure.Storage;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;

namespace SharpSense.Infrastructure.Tests.Indexing.Watching;

public sealed partial class WorkspaceWatcherTests
{
    [Fact]
    public async Task WhenGitIgnoreExcludesPaths_ThenQueuesOnlyAllowedChangesIncludingNegatedRules()
    {
        var fileSystem = CreateRepositoryFileSystem();
        fileSystem.AddFile("/repo/.gitignore", new MockFileData("dist/\n*.txt\n!keep.txt"));
        fileSystem.AddFile("/repo/dist/output.json", new MockFileData("{}"));
        fileSystem.AddFile("/repo/ignored.txt", new MockFileData("ignored"));
        fileSystem.AddFile("/repo/keep.txt", new MockFileData("input"));
        var (watcher, fileWatcher, directoryWatcher) = CreateWorkspaceWatcher(fileSystem);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(5));
        var observed =
            new TaskCompletionSource<IReadOnlyList<WorkspaceFileChange>>(
                TaskCreationOptions.RunContinuationsAsynchronously);
        var watching = watcher.Watch(
            "/repo",
            (changes, _) =>
            {
                observed.TrySetResult(changes);
                cancellation.Cancel();

                return Task.CompletedTask;
            },
            cancellation.Token);
        await using var cleanup = new WatchCleanup(watching, cancellation);

        RaiseWatcherEvent(
            fileWatcher,
            candidate => candidate.Changed += null,
            new FileSystemEventArgs(WatcherChangeTypes.Changed, "/repo/dist", "output.json"));
        RaiseWatcherEvent(
            fileWatcher,
            candidate => candidate.Created += null,
            new FileSystemEventArgs(WatcherChangeTypes.Created, "/repo", "ignored.txt"));
        RaiseWatcherEvent(
            fileWatcher,
            candidate => candidate.Deleted += null,
            new FileSystemEventArgs(WatcherChangeTypes.Deleted, "/repo", "ignored.txt"));
        RaiseWatcherEvent(
            directoryWatcher,
            candidate => candidate.Deleted += null,
            new FileSystemEventArgs(WatcherChangeTypes.Deleted, "/repo", "dist"));
        RaiseWatcherEvent(
            fileWatcher,
            candidate => candidate.Renamed += null,
            new RenamedEventArgs(WatcherChangeTypes.Renamed, "/repo", "ignored.txt", "keep.txt"));
        RaiseWatcherEvent(
            fileWatcher,
            candidate => candidate.Changed += null,
            new FileSystemEventArgs(WatcherChangeTypes.Changed, "/repo", "keep.txt"));
        var changes = await observed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await watching;

        changes.Should()
            .BeEquivalentTo(
                new[]
                {
                    new WorkspaceFileChange(WorkspaceFileChangeAction.Deleted, OldPath: "/repo/keep.txt"),
                    new WorkspaceFileChange(WorkspaceFileChangeAction.Modified, NewPath: "/repo/keep.txt")
                });
    }

    [Fact]
    public async Task WhenGitIgnoreChangesDuringWatch_ThenReloadsRulesBeforeNextBatch()
    {
        var fileSystem = CreateRepositoryFileSystem();
        fileSystem.AddFile("/repo/.gitignore", new MockFileData("ignored.txt"));
        fileSystem.AddFile("/repo/input.txt", new MockFileData("input"));
        fileSystem.AddFile("/repo/ignored.txt", new MockFileData("ignored"));
        var (watcher, fileWatcher, _) = CreateWorkspaceWatcher(fileSystem);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(5));
        var reloaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed =
            new TaskCompletionSource<IReadOnlyList<WorkspaceFileChange>>(
                TaskCreationOptions.RunContinuationsAsynchronously);
        var watching = watcher.Watch(
            "/repo",
            (changes, _) =>
            {
                if (changes.Any(change => change.NewPath == "/repo/.gitignore"))
                {
                    reloaded.TrySetResult();
                }
                else
                {
                    observed.TrySetResult(changes);
                    cancellation.Cancel();
                }

                return Task.CompletedTask;
            },
            cancellation.Token);
        await using var cleanup = new WatchCleanup(watching, cancellation);

        await fileSystem.File.WriteAllTextAsync("/repo/.gitignore", "input.txt", cancellation.Token);
        RaiseWatcherEvent(
            fileWatcher,
            candidate => candidate.Changed += null,
            new FileSystemEventArgs(WatcherChangeTypes.Changed, "/repo", ".gitignore"));
        await reloaded.Task.WaitAsync(cancellation.Token);
        RaiseWatcherEvent(
            fileWatcher,
            candidate => candidate.Changed += null,
            new FileSystemEventArgs(WatcherChangeTypes.Changed, "/repo", "input.txt"));
        RaiseWatcherEvent(
            fileWatcher,
            candidate => candidate.Changed += null,
            new FileSystemEventArgs(WatcherChangeTypes.Changed, "/repo", "ignored.txt"));
        var changes = await observed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await watching;

        changes.Should().ContainSingle().Which.NewPath.Should().Be("/repo/ignored.txt");
    }

    [Theory]
    [InlineData("txt")]
    [InlineData("proto")]
    [InlineData("yaml")]
    public async Task WhenDeclaredInputChangesOnDisk_ThenReachesSelectedSourceReconciliation(string extension)
    {
        var directory = Directory.CreateTempSubdirectory("sharpsense-watch-input-");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = cancellation.Token;
        var fileSystem = new FileSystem();
        var workspace = new RepositoryWorkspace(
            directory.FullName,
            Path.Combine(directory.FullName, "index.db"),
            fileSystem);
        var source = new WorkspaceSource(WorkspaceSourceKind.CSharp, "App.csproj");
        var filter = new WorkspaceChangeFilter(
            new IndexingWorkspacePaths(workspace),
            Options.Create(new WorkspaceExecutionOptions { WorkspaceSources = [source] }));
        var input = Path.Combine(directory.FullName, $"schema.{extension}");
        await File.WriteAllTextAsync(input, "before", ct);
        filter.TrackSource(source, new([], [], [], [], [input]));
        var watcher = new WorkspaceWatcher(fileSystem, fileSystem.FileSystemWatcher, TimeSpan.FromMilliseconds(10));
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reconciled = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var watching = watcher.Watch(
            directory.FullName,
            async (changes, token) =>
            {
                if (filter.IsRelevant(changes))
                {
                    reconciled.TrySetResult(await File.ReadAllTextAsync(input, token));
                }
            },
            ct,
            onReady: () => ready.TrySetResult());

        try
        {
            await ready.Task.WaitAsync(ct);
            await File.WriteAllTextAsync(input, "after", ct);

            (await reconciled.Task.WaitAsync(ct)).Should().Be("after");
        }
        finally
        {
            await cancellation.CancelAsync();
            try
            {
                await watching;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                // Expected when tearing down the watch task.
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("md")]
    [InlineData("markdown")]
    [InlineData("mdown")]
    [InlineData("mkd")]
    public async Task WhenExistingMarkdownChangedAndCreatedEvents_ThenRemainModificationsAfterReady(string extension)
    {
        var fileSystem = CreateRepositoryFileSystem();
        var name = $"guide.{extension}";
        fileSystem.AddFile(
            $"/repo/{name}",
            new MockFileData("# Before"));
        var (watcher, fileWatcher, _) = CreateWorkspaceWatcher(fileSystem);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(5));
        IReadOnlyList<WorkspaceFileChange>? observed = null;
        var ready = false;
        var watching = watcher.Watch(
            "/repo",
            (changes, _) =>
            {
                observed = changes;
                cancellation.Cancel();

                return Task.CompletedTask;
            },
            cancellation.Token,
            onReady: () => ready = true);
        await using var cleanup = new WatchCleanup(watching, cancellation);

        ready.Should().BeTrue();
        await fileSystem.File.WriteAllTextAsync(
            $"/repo/{name}",
            "# After",
            cancellation.Token);
        RaiseWatcherEvent(
            fileWatcher,
            value => value.Changed += null,
            new FileSystemEventArgs(WatcherChangeTypes.Changed, "/repo", name));
        RaiseWatcherEvent(
            fileWatcher,
            value => value.Created += null,
            new FileSystemEventArgs(WatcherChangeTypes.Created, "/repo", name));
        await watching;

        observed.Should().NotBeNull();
        observed.Count.Should().Be(2);
        observed.Should().AllSatisfy(change => change.ActionType.Should().Be(WorkspaceFileChangeAction.Modified));
    }

    [Fact]
    public async Task WhenNewMarkdownChangedBeforeCreatedAcrossBatchesStill_ThenStartsWithAdded()
    {
        var fileSystem = CreateRepositoryFileSystem();
        var (watcher, fileWatcher, _) = CreateWorkspaceWatcher(fileSystem);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(5));
        var firstBatch =
            new TaskCompletionSource<WorkspaceFileChange>(TaskCreationOptions.RunContinuationsAsynchronously);
        WorkspaceFileChange? second = null;
        var watching = watcher.Watch(
            "/repo",
            (changes, _) =>
            {
                var change = changes.Should().ContainSingle().Which;
                if (!firstBatch.TrySetResult(change))
                {
                    second = change;
                    cancellation.Cancel();
                }

                return Task.CompletedTask;
            },
            cancellation.Token);
        await using var cleanup = new WatchCleanup(watching, cancellation);

        fileSystem.AddFile("/repo/new.md", new MockFileData("# New generator input"));
        RaiseWatcherEvent(
            fileWatcher,
            value => value.Changed += null,
            new FileSystemEventArgs(WatcherChangeTypes.Changed, "/repo", "new.md"));
        (await firstBatch.Task.WaitAsync(cancellation.Token)).ActionType.Should().Be(WorkspaceFileChangeAction.Added);
        RaiseWatcherEvent(
            fileWatcher,
            value => value.Created += null,
            new FileSystemEventArgs(WatcherChangeTypes.Created, "/repo", "new.md"));
        await watching;

        second.Should().NotBeNull();
        second.ActionType.Should().Be(WorkspaceFileChangeAction.Modified);
    }

    [Fact]
    public async Task WhenNewMarkdownCreatedAfterReady_ThenRemainsAdded()
    {
        var fileSystem = CreateRepositoryFileSystem();
        var (watcher, fileWatcher, directoryWatcher) = CreateWorkspaceWatcher(fileSystem);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(5));
        WorkspaceFileChange? observed = null;
        var watching = watcher.Watch(
            "/repo",
            (changes, _) =>
            {
                observed = changes.Should().ContainSingle().Which;
                cancellation.Cancel();

                return Task.CompletedTask;
            },
            cancellation.Token);
        await using var cleanup = new WatchCleanup(watching, cancellation);

        fileSystem.AddFile("/repo/docs/new.md", new MockFileData("# New"));
        RaiseWatcherEvent(
            directoryWatcher,
            value => value.Created += null,
            new FileSystemEventArgs(WatcherChangeTypes.Created, "/repo", "docs"));
        RaiseWatcherEvent(
            fileWatcher,
            value => value.Created += null,
            new FileSystemEventArgs(WatcherChangeTypes.Created, "/repo/docs", "new.md"));
        await watching;

        observed.Should().NotBeNull();
        observed.ActionType.Should().Be(WorkspaceFileChangeAction.Added);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenMarkdownIsCreatedDuringInitialization_ThenItRemainsAnAddition(
        bool existedBeforeInitialization)
    {
        var fileSystem = CreateRepositoryFileSystem();
        if (existedBeforeInitialization)
        {
            fileSystem.AddFile("/repo/input.md", new MockFileData("# Existing"));
        }

        var (watcher, fileWatcher, _) = CreateWorkspaceWatcher(fileSystem);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(5));
        var ready = false;
        var actions = new List<WorkspaceFileChangeAction>();
        await watcher.Watch(
            "/repo",
            (changes, _) =>
            {
                actions.Add(changes.Should().ContainSingle().Which.ActionType);
                if (!ready)
                {
                    actions[^1].Should().Be(WorkspaceFileChangeAction.Added);
                    if (actions.Count == 1)
                    {
                        fileWatcher.Raise(
                            value => value.Created += null,
                            new FileSystemEventArgs(WatcherChangeTypes.Created, "/repo", "input.md"));
                    }
                }
                else
                {
                    cancellation.Cancel();
                }

                return Task.CompletedTask;
            },
            cancellation.Token,
            initialize: _ =>
            {
                // C# may already have evaluated its empty AdditionalFiles glob while
                // another language worker has yet to read this new Markdown input.
                fileSystem.AddFile("/repo/input.md", new MockFileData("# New input"));
                fileWatcher.Raise(
                    value => value.Created += null,
                    new FileSystemEventArgs(WatcherChangeTypes.Created, "/repo", "input.md"));

                return Task.CompletedTask;
            },
            onReady: () =>
            {
                actions.Count.Should().Be(2);
                ready = true;
                fileWatcher.Raise(
                    value => value.Created += null,
                    new FileSystemEventArgs(WatcherChangeTypes.Created, "/repo", "input.md"));
            });

        actions.Should()
            .Equal(
                WorkspaceFileChangeAction.Added,
                WorkspaceFileChangeAction.Added,
                WorkspaceFileChangeAction.Modified);
    }

    [Fact]
    public async Task WhenMarkdownDeletedBetweenInventoryAndSubscription_ThenIsNotKnownWhenRecreated()
    {
        var fileSystem = CreateRepositoryFileSystem();
        fileSystem.AddFile("/repo/guide.md", new MockFileData("# Before"));
        var (watcher, fileWatcher, _) = CreateWorkspaceWatcher(fileSystem);
        fileWatcher.SetupSet(value => value.EnableRaisingEvents = true)
            .Callback(() => fileSystem.File.Delete("/repo/guide.md"));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(5));
        WorkspaceFileChange? observed = null;
        await watcher.Watch(
            "/repo",
            (changes, _) =>
            {
                observed = changes.Should().ContainSingle().Which;
                cancellation.Cancel();

                return Task.CompletedTask;
            },
            cancellation.Token,
            onReady: () =>
            {
                fileSystem.AddFile("/repo/guide.md", new MockFileData("# Recreated"));
                fileWatcher.Raise(
                    value => value.Created += null,
                    new FileSystemEventArgs(WatcherChangeTypes.Created, "/repo", "guide.md"));
            });

        observed.Should().NotBeNull();
        observed.ActionType.Should().Be(WorkspaceFileChangeAction.Added);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task WhenDeletedOrRenamedMarkdownMembership_ThenIsForgottenBeforeRecreation(
        bool directory,
        bool rename)
    {
        var fileSystem = CreateRepositoryFileSystem();
        fileSystem.AddFile("/repo/docs/guide.md", new MockFileData("# Original"));
        var (watcher, fileWatcher, directoryWatcher) = CreateWorkspaceWatcher(fileSystem);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(5));
        IReadOnlyList<WorkspaceFileChange>? observed = null;
        var watching = watcher.Watch(
            "/repo",
            (changes, _) =>
            {
                observed = changes;
                cancellation.Cancel();

                return Task.CompletedTask;
            },
            cancellation.Token);
        await using var cleanup = new WatchCleanup(watching, cancellation);

        if (directory)
        {
            if (rename)
            {
                fileSystem.Directory.Move("/repo/docs", "/repo/moved");
                RaiseWatcherEvent(
                    directoryWatcher,
                    value => value.Renamed += null,
                    new RenamedEventArgs(WatcherChangeTypes.Renamed, "/repo", "moved", "docs"));
            }
            else
            {
                fileSystem.Directory.Delete("/repo/docs", recursive: true);
                RaiseWatcherEvent(
                    directoryWatcher,
                    value => value.Deleted += null,
                    new FileSystemEventArgs(WatcherChangeTypes.Deleted, "/repo", "docs"));
            }
        }
        else if (rename)
        {
            fileSystem.File.Move("/repo/docs/guide.md", "/repo/docs/moved.md");
            RaiseWatcherEvent(
                fileWatcher,
                value => value.Renamed += null,
                new RenamedEventArgs(WatcherChangeTypes.Renamed, "/repo/docs", "moved.md", "guide.md"));
        }
        else
        {
            fileSystem.File.Delete("/repo/docs/guide.md");
            RaiseWatcherEvent(
                fileWatcher,
                value => value.Deleted += null,
                new FileSystemEventArgs(WatcherChangeTypes.Deleted, "/repo/docs", "guide.md"));
        }

        fileSystem.AddFile("/repo/docs/guide.md", new MockFileData("# Recreated"));
        RaiseWatcherEvent(
            fileWatcher,
            value => value.Created += null,
            new FileSystemEventArgs(WatcherChangeTypes.Created, "/repo/docs", "guide.md"));
        await watching;

        observed.Should().NotBeNull();
        observed[^1].ActionType.Should().Be(WorkspaceFileChangeAction.Added);
    }

    [Fact]
    public async Task WhenChangesDuringInitialScanAndReconciliation_ThenAreAppliedBeforeReady()
    {
        var fileSystem = CreateRepositoryFileSystem();
        const string path = "/repo/Feature.cs";
        fileSystem.AddFile(path, new MockFileData("initial"));
        var (watcher, fileWatcher, directoryWatcher) = CreateWorkspaceWatcher(fileSystem);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(5));
        var scanned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishScan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var indexed = "previous index";
        var updates = 0;
        var ready = false;

        var watching = watcher.Watch(
            "/repo",
            (changes, _) =>
            {
                ready.Should().BeFalse();
                changes.Should().ContainSingle().Which.NewPath.Should().Be(path);
                indexed = fileSystem.File.ReadAllText(path);
                if (++updates == 1)
                {
                    fileSystem.File.WriteAllText(path, "during reconciliation");
                    fileWatcher.Raise(
                        value => value.Changed += null,
                        new FileSystemEventArgs(WatcherChangeTypes.Changed, "/repo", "Feature.cs"));
                }

                return Task.CompletedTask;
            },
            cancellation.Token,
            initialize: async token =>
            {
                fileWatcher.Object.EnableRaisingEvents.Should().BeTrue();
                directoryWatcher.Object.EnableRaisingEvents.Should().BeTrue();
                var scannedContent = await fileSystem.File.ReadAllTextAsync(path, token);
                scanned.SetResult();
                await finishScan.Task.WaitAsync(token);
                indexed = scannedContent;
            },
            onReady: () =>
            {
                indexed.Should().Be("during reconciliation");
                updates.Should().Be(2);
                ready = true;
                cancellation.Cancel();
            });
        await using var cleanup = new WatchCleanup(watching, cancellation);

        await scanned.Task.WaitAsync(cancellation.Token);
        await fileSystem.File.WriteAllTextAsync(path, "during initial scan", cancellation.Token);
        RaiseWatcherEvent(
            fileWatcher,
            value => value.Changed += null,
            new FileSystemEventArgs(WatcherChangeTypes.Changed, "/repo", "Feature.cs"));
        finishScan.SetResult();
        await watching;

        ready.Should().BeTrue();
        fileWatcher.Verify(value => value.Dispose(), Times.Once);
        directoryWatcher.Verify(value => value.Dispose(), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenInitializationFailsOrIsCancelled_ThenDisposesWatchersWithoutApplyingBufferedEdits(bool cancel)
    {
        var fileSystem = CreateRepositoryFileSystem();
        var (watcher, fileWatcher, directoryWatcher) = CreateWorkspaceWatcher(fileSystem);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(5));
        var ready = false;
        var updates = 0;
        var watching = watcher.Watch(
            "/repo",
            (_, _) =>
            {
                updates++;

                return Task.CompletedTask;
            },
            cancellation.Token,
            initialize: token =>
            {
                fileWatcher.Object.EnableRaisingEvents.Should().BeTrue();
                fileWatcher.Raise(
                    value => value.Changed += null,
                    new FileSystemEventArgs(WatcherChangeTypes.Changed, "/repo", "Feature.cs"));
                if (cancel)
                {
                    cancellation.Cancel();
                    token.ThrowIfCancellationRequested();
                }

                throw new InvalidOperationException("Initial extraction failed before persistence.");
            },
            onReady: () => ready = true);
        await using var cleanup = new WatchCleanup(watching, cancellation);

        if (cancel)
        {
            await ((Func<Task>)(() => watching)).Should().ThrowAsync<OperationCanceledException>();
        }
        else
        {
            await ((Func<Task>)(() => watching)).Should().ThrowExactlyAsync<InvalidOperationException>();
        }

        ready.Should().BeFalse();
        updates.Should().Be(0);
        fileWatcher.Verify(value => value.Dispose(), Times.Once);
        directoryWatcher.Verify(value => value.Dispose(), Times.Once);
    }

    [Fact]
    public async Task WhenFileSystemWatcherSignalsFatalError_ThenThrows()
    {
        var fileSystem = CreateRepositoryFileSystem();
        var (workspaceWatcher, fileWatcher, _) = CreateWorkspaceWatcher(fileSystem);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(5));
        var expectedException = new IOException("The watcher buffer overflowed.");

        var watchTask = workspaceWatcher.Watch(
            "/repo",
            static (_, _) => Task.CompletedTask,
            cancellation.Token);
        await using var cleanup = new WatchCleanup(watchTask, cancellation);

        RaiseWatcherEvent(fileWatcher, candidate => candidate.Error += null, new ErrorEventArgs(expectedException));

        Func<Task> act = async () => await watchTask;

        var exception = await act.Should().ThrowAsync<InvalidOperationException>();
        exception.WithMessage("Workspace watcher encountered a fatal file system watcher error.");
        exception.Which.InnerException.Should().BeSameAs(expectedException);
    }

    [Fact]
    public async Task WhenDirectoryWatcherSignalsFatalError_ThenThrows()
    {
        var fileSystem = CreateRepositoryFileSystem();
        var (workspaceWatcher, _, directoryWatcher) = CreateWorkspaceWatcher(fileSystem);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(5));
        var expectedException = new IOException("The directory watcher buffer overflowed.");

        var watchTask = workspaceWatcher.Watch(
            "/repo",
            static (_, _) => Task.CompletedTask,
            cancellation.Token);
        await using var cleanup = new WatchCleanup(watchTask, cancellation);

        RaiseWatcherEvent(
            directoryWatcher,
            candidate => candidate.Error += null,
            new ErrorEventArgs(expectedException));

        Func<Task> act = async () => await watchTask;

        var exception = await act.Should().ThrowAsync<InvalidOperationException>();
        exception.WithMessage("Workspace watcher encountered a fatal file system watcher error.");
        exception.Which.InnerException.Should().BeSameAs(expectedException);
    }

    private sealed class WatchCleanup(Task watching, CancellationTokenSource cancellation) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await cancellation.CancelAsync();
            if (!watching.IsCompleted)
            {
                // Cleanup must finish even when the test is cancelled.
                await watching.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            }
        }
    }

    private static MockFileSystem CreateRepositoryFileSystem()
        => new(
            new Dictionary<string, MockFileData> { ["/repo/.git/HEAD"] = new("ref: refs/heads/main") },
            "/repo");

    private static (WorkspaceWatcher WorkspaceWatcher, Mock<IFileSystemWatcher> FileWatcher, Mock<IFileSystemWatcher>
        DirectoryWatcher) CreateWorkspaceWatcher(MockFileSystem fileSystem)
    {
        var fileWatcher = CreateWatcherMock();
        var directoryWatcher = CreateWatcherMock();

        var watcherFactory = new Mock<IFileSystemWatcherFactory>(MockBehavior.Strict);
        watcherFactory
            .SetupSequence(candidate => candidate.New("/repo"))
            .Returns(fileWatcher.Object)
            .Returns(directoryWatcher.Object);

        return (new WorkspaceWatcher(fileSystem, watcherFactory.Object), fileWatcher, directoryWatcher);
    }

    private static Mock<IFileSystemWatcher> CreateWatcherMock()
    {
        var watcher = new Mock<IFileSystemWatcher>(MockBehavior.Strict);
        watcher.SetupProperty(candidate => candidate.EnableRaisingEvents);
        watcher.SetupProperty(candidate => candidate.IncludeSubdirectories);
        watcher.SetupProperty(candidate => candidate.InternalBufferSize);
        watcher.SetupProperty(candidate => candidate.NotifyFilter);
        watcher
            .SetupGet(candidate => candidate.Filters)
            .Returns([]);
        watcher.Setup(candidate => candidate.Dispose());

        return watcher;
    }

    private static void RaiseWatcherEvent(
        Mock<IFileSystemWatcher> watcher,
        Action<IFileSystemWatcher> eventExpression,
        EventArgs args)
        => watcher.Raise(eventExpression, args);
}
