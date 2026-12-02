using AwesomeAssertions;
using FluentResults;
using Moq;
using SharpSense.Application.Shared.Errors;
using SharpSense.Infrastructure.Storage;
using System.IO.Abstractions;

namespace SharpSense.Infrastructure.Tests.Storage;

public sealed class WorkspaceDeletionTests
{
    [Fact]
    public void WhenDeletingWorkspace_ThenOnlyThatWorkspacesManagedFilesAreRemoved()
    {
        using var fixture = new Fixture();
        var target = fixture.Create("old");
        var other = fixture.Create("keep");
        var source = Path.Combine(fixture.SourceRoot, "README.md");
        File.WriteAllText(source, "source");
        File.WriteAllText(target.Workspace.DatabasePath, "old index and memories");
        File.WriteAllText(target.Workspace.DatabasePath + "-wal", "sidecar");
        File.WriteAllText(other.Workspace.DatabasePath, "retained index and memories");
        fixture.Catalog.Use("keep");

        var result = fixture.Delete(target);

        result.IsSuccess.Should().BeTrue();
        Directory.Exists(target.DirectoryPath).Should().BeFalse();
        File.ReadAllText(source).Should().Be("source");
        File.ReadAllText(other.Workspace.DatabasePath).Should().Be("retained index and memories");
        fixture.Catalog.List().Select(selection => selection.Definition.Id).Should().Equal(other.Definition.Id);
        fixture.Catalog.Resolve(null).Definition.Id.Should().Be(other.Definition.Id);
        AssertFailure(fixture.Delete(target), ServiceErrorCode.NotFound);
    }

    [Fact]
    public void WhenWorkspaceIsDefault_ThenDeletionLeavesItsDataAndSelectionInPlace()
    {
        using var fixture = new Fixture();
        var target = fixture.Create("default");
        fixture.Catalog.Use("default");
        File.WriteAllText(target.Workspace.DatabasePath, "index");

        var result = fixture.Delete(target);

        AssertFailure(result, ServiceErrorCode.Conflict).Message.Should().Contain("workspace use");
        fixture.Catalog.Resolve(null).Definition.Id.Should().Be(target.Definition.Id);
        File.ReadAllText(target.Workspace.DatabasePath).Should().Be("index");
    }

    [Fact]
    public void WhenUseLeasesCoexist_ThenDeletionWaitsForBothAndRejectsStaleSelections()
    {
        using var fixture = new Fixture();
        var target = fixture.Create("old");
        var otherCatalog = new WorkspaceCatalog(new FileSystem(), fixture.Catalog.HomeDirectory);
        using (otherCatalog.AcquireUseLease(target))
        {
            using (fixture.Catalog.AcquireUseLease(target))
            {
                AssertFailure(fixture.Delete(target), ServiceErrorCode.Conflict).Message.Should().Contain("in use");
            }

            AssertFailure(fixture.Delete(target), ServiceErrorCode.Conflict);
            File.Exists(target.ConfigurationPath).Should().BeTrue();
        }

        fixture.Delete(target).IsSuccess.Should().BeTrue();
        ((Action)(() => otherCatalog.AcquireUseLease(target))).Should().ThrowExactly<KeyNotFoundException>();
        Directory.Exists(target.DirectoryPath).Should().BeFalse();
    }

    [Fact]
    public void WhenWorkspaceStorageContainsUnexpectedFiles_ThenDeletionPreservesTheDirectory()
    {
        using var fixture = new Fixture();
        var target = fixture.Create("old");
        var unrelated = Path.Combine(target.DirectoryPath, "keep.txt");
        File.WriteAllText(unrelated, "user data");
        File.WriteAllText(target.Workspace.DatabasePath, "index");

        var result = fixture.Delete(target);

        AssertFailure(result, ServiceErrorCode.Conflict).Message.Should().Contain("keep.txt");
        File.ReadAllText(unrelated).Should().Be("user data");
        File.ReadAllText(target.Workspace.DatabasePath).Should().Be("index");
        File.Exists(target.ConfigurationPath).Should().BeTrue();
    }

    [Fact]
    public void WhenManagedFileIsASymbolicLink_ThenDeletionDoesNotRemoveTheWorkspaceOrSource()
    {
        using var fixture = new Fixture();
        var target = fixture.Create("old");
        var source = Path.Combine(fixture.SourceRoot, "README.md");
        File.WriteAllText(source, "source");
        CreateSymbolicLink(target.Workspace.DatabasePath, source);

        var result = fixture.Delete(target);

        AssertFailure(result, ServiceErrorCode.Conflict).Message.Should().Contain("index.db");
        File.ReadAllText(source).Should().Be("source");
        File.Exists(target.ConfigurationPath).Should().BeTrue();
    }

    [Fact]
    public void WhenCatalogLockPointsAtTheCheckout_ThenDeletionDoesNotCreateFilesThere()
    {
        using var fixture = new Fixture();
        var target = fixture.Create("old");
        var lockPath = Path.Combine(fixture.Catalog.HomeDirectory, ".workspaces.lock");
        var source = Path.Combine(fixture.SourceRoot, "unrelated");
        File.Delete(lockPath);
        CreateSymbolicLink(lockPath, source);

        var result = fixture.Delete(target);

        AssertFailure(result, ServiceErrorCode.Conflict).Message.Should().Contain("symbolic links");
        File.Exists(source).Should().BeFalse();
        File.Exists(target.ConfigurationPath).Should().BeTrue();
    }

    [Fact]
    public void WhenAnotherWorkspaceUsesStorageAsItsSourceRoot_ThenDeletionRefusesEvenWithOnlyManagedFilenames()
    {
        using var fixture = new Fixture();
        var target = fixture.Create("old");
        fixture.Catalog.Create("retained", target.DirectoryPath, []);
        File.WriteAllText(target.Workspace.DatabasePath, "index");

        var result = fixture.Delete(target);

        AssertFailure(result, ServiceErrorCode.Conflict).Message.Should().Contain("source root");
        File.ReadAllText(target.Workspace.DatabasePath).Should().Be("index");
    }

    [Fact]
    public void WhenCheckoutIsGone_ThenItsRegistrationCanStillBeDeleted()
    {
        using var fixture = new Fixture();
        var target = fixture.Create("old");
        Directory.Delete(fixture.SourceRoot);

        var result = fixture.Delete(target);

        result.IsSuccess.Should().BeTrue();
        Directory.Exists(target.DirectoryPath).Should().BeFalse();
    }

    [Fact]
    public void WhenCleanupWasInterrupted_ThenAUuidRetryPurgesOnlyTheStagedDirectory()
    {
        using var fixture = new Fixture();
        var target = fixture.Create("old");
        var pending = Path.Combine(fixture.Catalog.HomeDirectory, "workspaces", $".deleting-{target.Definition.Id:D}");
        Directory.Move(target.DirectoryPath, pending);
        File.Delete(Path.Combine(pending, "workspace.yaml"));
        File.WriteAllText(Path.Combine(pending, "index.db-shm"), "sidecar");
        var replacement = fixture.Create("old");

        var result = fixture.Delete(target);

        result.IsSuccess.Should().BeTrue();
        Directory.Exists(pending).Should().BeFalse();
        fixture.Catalog.Resolve("old").Definition.Id.Should().Be(replacement.Definition.Id);
    }

    [Fact]
    public void WhenPurgeFails_ThenReportsIncompleteCleanupAndCanRetryById()
    {
        using var fixture = new Fixture();
        var target = fixture.Create("old");
        var id = target.Definition.Id;
        var pending = Path.Combine(fixture.Catalog.HomeDirectory, "workspaces", $".deleting-{id:D}");
        File.WriteAllText(target.Workspace.DatabasePath, "index and memories");
        var catalog = CreateCatalogWithBlockedFile(fixture.Catalog.HomeDirectory, Path.Combine(pending, "index.db"));

        var result = catalog.Delete(id, TestContext.Current.CancellationToken);

        AssertFailure(result, ServiceErrorCode.InternalError).Message.Should().Contain($"workspace delete {id:D}");
        catalog.List().Should().BeEmpty();
        File.ReadAllText(Path.Combine(pending, "index.db")).Should().Be("index and memories");
        fixture.Delete(target).IsSuccess.Should().BeTrue();
        Directory.Exists(pending).Should().BeFalse();
    }

    private static WorkspaceCatalog CreateCatalogWithBlockedFile(string home, string blockedPath)
    {
        var physical = new FileSystem();
        var files = new Mock<IFile>();
        files.Setup(file => file.GetAttributes(It.IsAny<string>()))
            .Returns((string path) => physical.File.GetAttributes(path));

        files.Setup(file => file.Exists(It.IsAny<string>()))
            .Returns((string path) => physical.File.Exists(path));

        files.Setup(file => file.Delete(blockedPath))
            .Throws(new UnauthorizedAccessException("Cannot delete the staged database."));

        var fileSystem = new Mock<IFileSystem>();
        fileSystem.SetupGet(fs => fs.File).Returns(files.Object);
        fileSystem.SetupGet(fs => fs.Path).Returns(physical.Path);
        fileSystem.SetupGet(fs => fs.Directory).Returns(physical.Directory);
        fileSystem.SetupGet(fs => fs.FileInfo).Returns(physical.FileInfo);
        fileSystem.SetupGet(fs => fs.DirectoryInfo).Returns(physical.DirectoryInfo);
        fileSystem.SetupGet(fs => fs.FileStream).Returns(physical.FileStream);

        return new WorkspaceCatalog(fileSystem.Object, home);
    }

    private static void CreateSymbolicLink(string path, string target)
    {
        try
        {
            File.CreateSymbolicLink(path, target);
        }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows())
        {
            Assert.Skip("Symbolic link creation requires permission on this platform.");
        }
    }

    private static ServiceError AssertFailure(Result result, ServiceErrorCode code)
    {
        result.IsFailed.Should().BeTrue();
        var error = result.Errors.Should().ContainSingle().Which.Should().BeOfType<ServiceError>().Which;
        error.ErrorCode.Should().Be(code);

        return error;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("sharpsense-workspace-delete-");

        public Fixture()
        {
            SourceRoot = Directory.CreateDirectory(Path.Combine(_root.FullName, "source")).FullName;
            Catalog = new WorkspaceCatalog(new FileSystem(), Path.Combine(_root.FullName, "home"));
        }

        public string SourceRoot { get; }
        public WorkspaceCatalog Catalog { get; }

        public WorkspaceSelection Create(string name) => Catalog.Create(name, SourceRoot, []);

        public Result Delete(WorkspaceSelection selection) =>
            Catalog.Delete(selection.Definition.Id, TestContext.Current.CancellationToken);

        public void Dispose() => _root.Delete(recursive: true);
    }
}
