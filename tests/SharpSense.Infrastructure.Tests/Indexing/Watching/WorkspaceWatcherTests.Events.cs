using AwesomeAssertions;
using SharpSense.Application.Indexing.Models;
using System.IO.Abstractions.TestingHelpers;

namespace SharpSense.Infrastructure.Tests.Indexing.Watching;

public sealed partial class WorkspaceWatcherTests
{
    [Fact]
    public async Task WhenWatchStarts_ThenConfiguresFileAndDirectoryWatchers()
    {
        var ct = TestContext.Current.CancellationToken;
        var fileSystem = CreateRepositoryFileSystem();
        fileSystem.AddFile("/repo/src/Feature.cs", new MockFileData("public sealed class Feature { }"));
        var (workspaceWatcher, fileWatcher, directoryWatcher) = CreateWorkspaceWatcher(fileSystem);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cancellation.CancelAfter(TimeSpan.FromSeconds(5));
        var observedBatch =
            new TaskCompletionSource<IReadOnlyList<WorkspaceFileChange>>(
                TaskCreationOptions.RunContinuationsAsynchronously);

        var watchTask = workspaceWatcher.Watch(
            "/repo",
            (changes, _) =>
            {
                observedBatch.TrySetResult(changes);
                cancellation.Cancel();

                return Task.CompletedTask;
            },
            cancellation.Token);
        await using var cleanup = new WatchCleanup(watchTask, cancellation);

        fileWatcher.Object.IncludeSubdirectories.Should().BeTrue();
        fileWatcher.Object.InternalBufferSize.Should().Be(64 * 1024);
        fileWatcher.Object.NotifyFilter.Should()
            .Be(NotifyFilters.CreationTime | NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size);
        fileWatcher.Object.Filters.Should().Equal("*");
        directoryWatcher.Object.IncludeSubdirectories.Should().BeTrue();
        directoryWatcher.Object.InternalBufferSize.Should().Be(16 * 1024);
        directoryWatcher.Object.NotifyFilter.Should().Be(NotifyFilters.DirectoryName);
        directoryWatcher.Object.Filters.Should().BeEmpty();

        RaiseWatcherEvent(
            fileWatcher,
            candidate => candidate.Changed += null,
            new FileSystemEventArgs(WatcherChangeTypes.Changed, "/repo/src", "Feature.cs"));

        await observedBatch.Task.WaitAsync(
            TimeSpan.FromSeconds(5),
            ct);
        await watchTask;
    }

    [Theory]
    [InlineData("App.sln")]
    [InlineData("App.slnx")]
    [InlineData("src/App.csproj")]
    [InlineData("Directory.Build.props")]
    [InlineData("Directory.Build.targets")]
    [InlineData("Directory.Packages.props")]
    [InlineData("build/Shared.props")]
    [InlineData("build/Custom.targets")]
    [InlineData("global.json")]
    [InlineData(".editorconfig")]
    [InlineData("src/Component.tsx")]
    [InlineData("src/client.ts")]
    [InlineData("tsconfig.app.json")]
    [InlineData("configs/base.json")]
    [InlineData("packages/client/package.json")]
    public async Task WhenSourceOrBuildConfigurationChanges_ThenEmitsRelevantBatch(string relativePath)
    {
        var ct = TestContext.Current.CancellationToken;
        var fileSystem = CreateRepositoryFileSystem();
        var path = "/repo/" + relativePath;
        fileSystem.AddFile(path, new MockFileData(""));
        var (workspaceWatcher, fileWatcher, _) = CreateWorkspaceWatcher(fileSystem);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cancellation.CancelAfter(TimeSpan.FromSeconds(5));
        var observedBatch =
            new TaskCompletionSource<IReadOnlyList<WorkspaceFileChange>>(
                TaskCreationOptions.RunContinuationsAsynchronously);
        var watchTask = workspaceWatcher.Watch(
            "/repo",
            (changes, _) =>
            {
                observedBatch.TrySetResult(changes);
                cancellation.Cancel();

                return Task.CompletedTask;
            },
            cancellation.Token);
        await using var cleanup = new WatchCleanup(watchTask, cancellation);

        RaiseWatcherEvent(
            fileWatcher,
            candidate => candidate.Changed += null,
            new FileSystemEventArgs(WatcherChangeTypes.Changed, Path.GetDirectoryName(path)!, Path.GetFileName(path)));
        RaiseWatcherEvent(
            fileWatcher,
            candidate => candidate.Changed += null,
            new FileSystemEventArgs(WatcherChangeTypes.Changed, "/repo/node_modules/package", "index.ts"));

        RaiseWatcherEvent(
            fileWatcher,
            candidate => candidate.Changed += null,
            new FileSystemEventArgs(WatcherChangeTypes.Changed, "/repo/node_modules/package", "base.json"));

        var batch = await observedBatch.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        await watchTask;
        batch.Should().ContainSingle().Which.NewPath.Should().Be(path);
    }

    [Fact]
    public async Task WhenRelevantFilesChangeBeforeDebounceWindow_ThenEmitsSingleBatch()
    {
        var ct = TestContext.Current.CancellationToken;
        var fileSystem = CreateRepositoryFileSystem();
        fileSystem.AddFile("/repo/src/Feature.cs", new MockFileData("public sealed class Feature { }"));
        fileSystem.AddFile("/repo/docs/Guide.md", new MockFileData("# Guide"));
        var (workspaceWatcher, fileWatcher, _) = CreateWorkspaceWatcher(fileSystem);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cancellation.CancelAfter(TimeSpan.FromSeconds(5));
        var observedBatch =
            new TaskCompletionSource<IReadOnlyList<WorkspaceFileChange>>(
                TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackCount = 0;

        var watchTask = workspaceWatcher.Watch(
            "/repo",
            (changes, _) =>
            {
                callbackCount++;
                observedBatch.TrySetResult(changes);
                cancellation.Cancel();

                return Task.CompletedTask;
            },
            cancellation.Token);
        await using var cleanup = new WatchCleanup(watchTask, cancellation);

        RaiseWatcherEvent(
            fileWatcher,
            candidate => candidate.Created += null,
            new FileSystemEventArgs(WatcherChangeTypes.Created, "/repo/src", "Feature.cs"));
        RaiseWatcherEvent(
            fileWatcher,
            candidate => candidate.Changed += null,
            new FileSystemEventArgs(WatcherChangeTypes.Changed, "/repo/docs", "Guide.md"));

        var observedChanges = await observedBatch.Task.WaitAsync(
            TimeSpan.FromSeconds(5),
            ct);
        await watchTask;

        callbackCount.Should().Be(1);
        observedChanges.Should().HaveCount(2);
        observedChanges[0].ActionType.Should().Be(WorkspaceFileChangeAction.Added);
        observedChanges[0].NewPath.Should().Be("/repo/src/Feature.cs");
        observedChanges[1].ActionType.Should().Be(WorkspaceFileChangeAction.Modified);
        observedChanges[1].NewPath.Should().Be("/repo/docs/Guide.md");
    }

    [Fact]
    public async Task WhenGitPathsChange_ThenSkipsFastPathEvents()
    {
        var ct = TestContext.Current.CancellationToken;
        var fileSystem = CreateRepositoryFileSystem();
        fileSystem.AddFile("/repo/.git/config", new MockFileData("[core]"));
        fileSystem.AddFile("/repo/src/Feature.cs", new MockFileData("public sealed class Feature { }"));
        var (workspaceWatcher, fileWatcher, _) = CreateWorkspaceWatcher(fileSystem);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cancellation.CancelAfter(TimeSpan.FromSeconds(5));
        var observedBatch =
            new TaskCompletionSource<IReadOnlyList<WorkspaceFileChange>>(
                TaskCreationOptions.RunContinuationsAsynchronously);

        var watchTask = workspaceWatcher.Watch(
            "/repo",
            (changes, _) =>
            {
                observedBatch.TrySetResult(changes);
                cancellation.Cancel();

                return Task.CompletedTask;
            },
            cancellation.Token);
        await using var cleanup = new WatchCleanup(watchTask, cancellation);

        RaiseWatcherEvent(
            fileWatcher,
            candidate => candidate.Changed += null,
            new FileSystemEventArgs(WatcherChangeTypes.Changed, "/repo/.git", "config"));
        RaiseWatcherEvent(
            fileWatcher,
            candidate => candidate.Changed += null,
            new FileSystemEventArgs(WatcherChangeTypes.Changed, "/repo/src", "Feature.cs"));

        var changes = await observedBatch.Task.WaitAsync(
            TimeSpan.FromSeconds(5),
            ct);
        await watchTask;

        changes.Should().ContainSingle();
        changes[0].ActionType.Should().Be(WorkspaceFileChangeAction.Modified);
        changes[0].NewPath.Should().Be("/repo/src/Feature.cs");
    }

    [Fact]
    public async Task WhenRelevantFileIsRenamed_ThenReportsRenamePaths()
    {
        var ct = TestContext.Current.CancellationToken;
        var fileSystem = CreateRepositoryFileSystem();
        fileSystem.AddFile("/repo/src/OldFeature.cs", new MockFileData("public sealed class Feature { }"));
        fileSystem.AddFile("/repo/src/NewFeature.cs", new MockFileData("public sealed class Feature { }"));
        var (workspaceWatcher, fileWatcher, _) = CreateWorkspaceWatcher(fileSystem);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cancellation.CancelAfter(TimeSpan.FromSeconds(5));
        var observedBatch =
            new TaskCompletionSource<IReadOnlyList<WorkspaceFileChange>>(
                TaskCreationOptions.RunContinuationsAsynchronously);

        var watchTask = workspaceWatcher.Watch(
            "/repo",
            (changes, _) =>
            {
                observedBatch.TrySetResult(changes);
                cancellation.Cancel();

                return Task.CompletedTask;
            },
            cancellation.Token);
        await using var cleanup = new WatchCleanup(watchTask, cancellation);

        RaiseWatcherEvent(
            fileWatcher,
            candidate => candidate.Renamed += null,
            new RenamedEventArgs(WatcherChangeTypes.Renamed, "/repo/src", "NewFeature.cs", "OldFeature.cs"));

        var changes = await observedBatch.Task.WaitAsync(
            TimeSpan.FromSeconds(5),
            ct);
        await watchTask;

        changes.Should().ContainSingle();
        changes[0].ActionType.Should().Be(WorkspaceFileChangeAction.Renamed);
        changes[0].OldPath.Should().Be("/repo/src/OldFeature.cs");
        changes[0].NewPath.Should().Be("/repo/src/NewFeature.cs");
    }

    [Fact]
    public async Task WhenRelevantFileIsRenamedIntoIgnoredDirectory_ThenReportsDelete()
    {
        var ct = TestContext.Current.CancellationToken;
        var fileSystem = CreateRepositoryFileSystem();
        fileSystem.AddFile("/repo/src/Feature.cs", new MockFileData("public sealed class Feature { }"));
        fileSystem.AddFile("/repo/bin/Feature.cs", new MockFileData("public sealed class Feature { }"));
        var (workspaceWatcher, fileWatcher, _) = CreateWorkspaceWatcher(fileSystem);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cancellation.CancelAfter(TimeSpan.FromSeconds(5));
        var observedBatch =
            new TaskCompletionSource<IReadOnlyList<WorkspaceFileChange>>(
                TaskCreationOptions.RunContinuationsAsynchronously);

        var watchTask = workspaceWatcher.Watch(
            "/repo",
            (changes, _) =>
            {
                observedBatch.TrySetResult(changes);
                cancellation.Cancel();

                return Task.CompletedTask;
            },
            cancellation.Token);
        await using var cleanup = new WatchCleanup(watchTask, cancellation);

        RaiseWatcherEvent(
            fileWatcher,
            candidate => candidate.Renamed += null,
            new RenamedEventArgs(WatcherChangeTypes.Renamed, "/repo", "bin/Feature.cs", "src/Feature.cs"));

        var changes = await observedBatch.Task.WaitAsync(
            TimeSpan.FromSeconds(5),
            ct);
        await watchTask;

        changes.Should().ContainSingle();
        changes[0].ActionType.Should().Be(WorkspaceFileChangeAction.Deleted);
        changes[0].OldPath.Should().Be("/repo/src/Feature.cs");
        changes[0].NewPath.Should().BeNull();
    }

    [Fact]
    public async Task WhenIgnoredFileIsRenamedIntoRelevantDirectory_ThenReportsAdd()
    {
        var ct = TestContext.Current.CancellationToken;
        var fileSystem = CreateRepositoryFileSystem();
        fileSystem.AddFile("/repo/bin/Feature.cs", new MockFileData("public sealed class Feature { }"));
        fileSystem.AddFile("/repo/src/Feature.cs", new MockFileData("public sealed class Feature { }"));
        var (workspaceWatcher, fileWatcher, _) = CreateWorkspaceWatcher(fileSystem);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cancellation.CancelAfter(TimeSpan.FromSeconds(5));
        var observedBatch =
            new TaskCompletionSource<IReadOnlyList<WorkspaceFileChange>>(
                TaskCreationOptions.RunContinuationsAsynchronously);

        var watchTask = workspaceWatcher.Watch(
            "/repo",
            (changes, _) =>
            {
                observedBatch.TrySetResult(changes);
                cancellation.Cancel();

                return Task.CompletedTask;
            },
            cancellation.Token);
        await using var cleanup = new WatchCleanup(watchTask, cancellation);

        RaiseWatcherEvent(
            fileWatcher,
            candidate => candidate.Renamed += null,
            new RenamedEventArgs(WatcherChangeTypes.Renamed, "/repo", "src/Feature.cs", "bin/Feature.cs"));

        var changes = await observedBatch.Task.WaitAsync(
            TimeSpan.FromSeconds(5),
            ct);
        await watchTask;

        changes.Should().ContainSingle();
        changes[0].ActionType.Should().Be(WorkspaceFileChangeAction.Added);
        changes[0].OldPath.Should().BeNull();
        changes[0].NewPath.Should().Be("/repo/src/Feature.cs");
    }

    [Fact]
    public async Task WhenRelevantDirectoryIsRenamed_ThenReportsDirectoryRenamePaths()
    {
        var ct = TestContext.Current.CancellationToken;
        var fileSystem = CreateRepositoryFileSystem();
        fileSystem.AddFile("/repo/src/OldFeature/Feature.cs", new MockFileData("public sealed class Feature { }"));
        fileSystem.AddFile("/repo/src/NewFeature/Feature.cs", new MockFileData("public sealed class Feature { }"));
        var (workspaceWatcher, _, directoryWatcher) = CreateWorkspaceWatcher(fileSystem);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cancellation.CancelAfter(TimeSpan.FromSeconds(5));
        var observedBatch =
            new TaskCompletionSource<IReadOnlyList<WorkspaceFileChange>>(
                TaskCreationOptions.RunContinuationsAsynchronously);

        var watchTask = workspaceWatcher.Watch(
            "/repo",
            (changes, _) =>
            {
                observedBatch.TrySetResult(changes);
                cancellation.Cancel();

                return Task.CompletedTask;
            },
            cancellation.Token);
        await using var cleanup = new WatchCleanup(watchTask, cancellation);

        RaiseWatcherEvent(
            directoryWatcher,
            candidate => candidate.Renamed += null,
            new RenamedEventArgs(WatcherChangeTypes.Renamed, "/repo/src", "NewFeature", "OldFeature"));

        var changes = await observedBatch.Task.WaitAsync(
            TimeSpan.FromSeconds(5),
            ct);
        await watchTask;

        changes.Should().ContainSingle();
        changes[0].ActionType.Should().Be(WorkspaceFileChangeAction.DirectoryRenamed);
        changes[0].OldPath.Should().Be("/repo/src/OldFeature");
        changes[0].NewPath.Should().Be("/repo/src/NewFeature");
    }

    [Fact]
    public async Task WhenRelevantDirectoryIsDeleted_ThenEmitsDirectoryDeleted()
    {
        var ct = TestContext.Current.CancellationToken;
        var fileSystem = CreateRepositoryFileSystem();
        fileSystem.AddFile("/repo/src/FeatureFolder/Feature.cs", new MockFileData("public sealed class Feature { }"));
        var (workspaceWatcher, _, directoryWatcher) = CreateWorkspaceWatcher(fileSystem);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cancellation.CancelAfter(TimeSpan.FromSeconds(5));
        var observedBatch =
            new TaskCompletionSource<IReadOnlyList<WorkspaceFileChange>>(
                TaskCreationOptions.RunContinuationsAsynchronously);

        var watchTask = workspaceWatcher.Watch(
            "/repo",
            (changes, _) =>
            {
                observedBatch.TrySetResult(changes);
                cancellation.Cancel();

                return Task.CompletedTask;
            },
            cancellation.Token);
        await using var cleanup = new WatchCleanup(watchTask, cancellation);

        RaiseWatcherEvent(
            directoryWatcher,
            candidate => candidate.Deleted += null,
            new FileSystemEventArgs(WatcherChangeTypes.Deleted, "/repo/src", "FeatureFolder"));

        var changes = await observedBatch.Task.WaitAsync(
            TimeSpan.FromSeconds(5),
            ct);
        await watchTask;

        changes.Should().ContainSingle();
        changes[0].ActionType.Should().Be(WorkspaceFileChangeAction.DirectoryDeleted);
        changes[0].OldPath.Should().Be("/repo/src/FeatureFolder");
    }

    [Fact]
    public async Task WhenIgnoredDirectoryIsDeletedWithMixedCase_ThenSkipsIgnoredPaths()
    {
        var ct = TestContext.Current.CancellationToken;
        var fileSystem = CreateRepositoryFileSystem();
        fileSystem.AddFile(
            "/repo/src/NODE_MODULES/Generated.cs",
            new MockFileData("public sealed class Generated { }"));
        fileSystem.AddFile("/repo/src/Feature.cs", new MockFileData("public sealed class Feature { }"));
        var (workspaceWatcher, fileWatcher, directoryWatcher) = CreateWorkspaceWatcher(fileSystem);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cancellation.CancelAfter(TimeSpan.FromSeconds(5));
        var observedBatch =
            new TaskCompletionSource<IReadOnlyList<WorkspaceFileChange>>(
                TaskCreationOptions.RunContinuationsAsynchronously);

        var watchTask = workspaceWatcher.Watch(
            "/repo",
            (changes, _) =>
            {
                observedBatch.TrySetResult(changes);
                cancellation.Cancel();

                return Task.CompletedTask;
            },
            cancellation.Token);
        await using var cleanup = new WatchCleanup(watchTask, cancellation);

        RaiseWatcherEvent(
            directoryWatcher,
            candidate => candidate.Deleted += null,
            new FileSystemEventArgs(WatcherChangeTypes.Deleted, "/repo/src", "NODE_MODULES"));
        watchTask.IsCompleted.Should().BeFalse();
        RaiseWatcherEvent(
            fileWatcher,
            candidate => candidate.Changed += null,
            new FileSystemEventArgs(WatcherChangeTypes.Changed, "/repo/src", "Feature.cs"));

        var changes = await observedBatch.Task.WaitAsync(
            TimeSpan.FromSeconds(5),
            ct);
        await watchTask;

        changes.Should().ContainSingle();
        changes[0].ActionType.Should().Be(WorkspaceFileChangeAction.Modified);
        changes[0].NewPath.Should().Be("/repo/src/Feature.cs");
    }
}
