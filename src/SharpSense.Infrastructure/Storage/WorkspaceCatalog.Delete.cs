using FluentResults;
using SharpSense.Application.Shared.Errors;

namespace SharpSense.Infrastructure.Storage;

internal sealed partial class WorkspaceCatalog
{
    public Result Delete(Guid workspaceId, CancellationToken ct)
    {
        if (workspaceId == Guid.Empty)
        {
            return Result.Fail("Workspace ID must be a non-empty GUID.");
        }

        ct.ThrowIfCancellationRequested();
        try
        {
            if (!IsManagedDirectory(HomeDirectory) || !IsManagedDirectory(WorkspacesDirectory))
            {
                return MissingWorkspace(workspaceId);
            }

            using var catalogLock = AcquireWriteLock();
            if (GetDefaultWorkspaceId() == workspaceId)
            {
                return Conflict(
                    "This is the saved CLI default. Select another workspace with 'sharpsense workspace use <name-or-id>' before deleting it.");
            }

            return DeleteRegistration(workspaceId, ct);
        }
        catch (WorkspaceUseBusyException exception)
        {
            return Conflict(exception.Message);
        }
        catch (UnsafeWorkspaceStorageException exception)
        {
            return Conflict(exception.Message);
        }
    }

    private Result DeleteRegistration(Guid id, CancellationToken ct)
    {
        var registeredPath = _fileSystem.Path.Combine(WorkspacesDirectory, id.ToString("D"));
        var pendingPath = _fileSystem.Path.Combine(WorkspacesDirectory, $".deleting-{id:D}");
        var isRegistered = IsManagedDirectory(registeredPath);
        var isPending = IsManagedDirectory(pendingPath);
        if (!isRegistered && !isPending)
        {
            return MissingWorkspace(id);
        }

        if (isRegistered && isPending)
        {
            return Conflict($"Workspace '{id:D}' has both a registration and pending cleanup. No files were removed.");
        }

        using var deletionLease = WorkspaceUseLease.Acquire(_fileSystem, WorkspacesDirectory, id, exclusive: true);
        var directory = isRegistered ? registeredPath : pendingPath;
        var files = GetManagedFiles(directory);
        ValidateDeletionRoots(
            id,
            directory,
            files,
            requireRegistration: isRegistered);
        ct.ThrowIfCancellationRequested();

        if (isRegistered)
        {
            _fileSystem.Directory.Move(registeredPath, pendingPath);
        }

        return PurgeWorkspace(id, pendingPath);
    }

    private void ValidateDeletionRoots(
        Guid id,
        string directory,
        IReadOnlyList<string> files,
        bool requireRegistration)
    {
        var configurationPath = _fileSystem.Path.Combine(directory, "workspace.yaml");
        var hasConfiguration = files.Contains(configurationPath, FileSystemPaths.Comparer);
        if (requireRegistration && !hasConfiguration)
        {
            throw new UnsafeWorkspaceStorageException(
                $"Workspace '{id:D}' has no registration. No files were removed.");
        }

        var selection = hasConfiguration ? TryReadSelection(configurationPath, id).Selection : null;
        if (hasConfiguration && selection is null)
        {
            throw new UnsafeWorkspaceStorageException(
                $"Workspace '{id:D}' has an invalid registration. Repair it before deleting the workspace.");
        }

        var storage = RepositoryWorkspace.NormalizeRootPath(directory, _fileSystem);
        var roots = List().Select(static item => item.Definition.WorkspaceRoot);
        if (selection is not null)
        {
            roots = roots.Append(selection.Definition.WorkspaceRoot);
        }

        if (roots.Any(root => IsInsideStorage(root, storage)))
        {
            throw new UnsafeWorkspaceStorageException(
                "Workspace storage contains a registered source root. No files were removed.");
        }
    }

    private bool IsInsideStorage(string path, string storage)
    {
        var comparison = OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : FileSystemPaths.Comparison;

        return string.Equals(path, storage, comparison) ||
            path.StartsWith(storage + _fileSystem.Path.DirectorySeparatorChar, comparison);
    }

    private Result PurgeWorkspace(Guid id, string pendingPath)
    {
        try
        {
            // Keep the definition until the other files are gone, so an interrupted purge remains identifiable.
            foreach (var file in GetManagedFiles(pendingPath)
                         .OrderBy(file => _fileSystem.Path.GetFileName(file) == "workspace.yaml"))
            {
                _fileSystem.File.Delete(file);
            }

            _fileSystem.Directory.Delete(pendingPath);

            return Result.Ok();
        }
        catch (Exception exception) when (exception is IOException or
                                              UnauthorizedAccessException or
                                              UnsafeWorkspaceStorageException)
        {
            _logger.Error(exception, "Could not finish deleting workspace {WorkspaceId}", id);

            return Result.Fail(
                new ServiceError(
                    ServiceErrorCode.InternalError,
                    $"Workspace '{id:D}' is no longer registered, but cleanup did not finish. Check the SharpSense log and retry with 'sharpsense workspace delete {id:D} --yes'."));
        }
    }

    private string[] GetManagedFiles(string directory)
    {
        if (!IsManagedDirectory(directory))
        {
            throw new DirectoryNotFoundException($"Workspace storage directory '{directory}' was not found.");
        }

        var files = _fileSystem.Directory.EnumerateFileSystemEntries(directory).ToArray();
        foreach (var file in files)
        {
            var name = _fileSystem.Path.GetFileName(file);
            var attributes = _fileSystem.File.GetAttributes(file);
            if (!IsManagedFile(name) ||
                (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            {
                throw new UnsafeWorkspaceStorageException(
                    $"Workspace storage contains an unexpected entry '{name}'. Move it out of workspace storage before retrying deletion.");
            }
        }

        return files;
    }

    private static bool IsManagedFile(string name)
    {
        const string prefix = "workspace.yaml.";
        const string suffix = ".tmp";

        return name is "workspace.yaml" or
                ".index.lock" or
                "index.db" or
                "index.db-wal" or
                "index.db-shm" or
                "index.db-journal" ||
            (name.Length == prefix.Length + 32 + suffix.Length &&
                name.StartsWith(prefix, StringComparison.Ordinal) &&
                name.EndsWith(suffix, StringComparison.Ordinal) &&
                Guid.TryParseExact(name.AsSpan(prefix.Length, 32), "N", out _));
    }

    private bool IsManagedDirectory(string path)
    {
        if (FileSystemPaths.TryGetAttributes(_fileSystem, path) is not { } attributes)
        {
            return false;
        }

        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
        {
            throw new UnsafeWorkspaceStorageException(
                "Workspace storage must be a regular directory, not a file or symbolic link. No files were removed.");
        }

        return true;
    }

    private static Result Conflict(string message) => Result.Fail(new ServiceError(ServiceErrorCode.Conflict, message));

    private static Result MissingWorkspace(Guid id) =>
        Result.Fail(new ServiceError(ServiceErrorCode.NotFound, WorkspaceNotFound(id).Message));
}
