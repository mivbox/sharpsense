using System.IO.Abstractions;

namespace SharpSense.Infrastructure.Storage;

internal static class WorkspaceUseLease
{
    public static IDisposable Acquire(
        IFileSystem fileSystem,
        string workspacesDirectory,
        Guid workspaceId,
        bool exclusive)
    {
        var directory = fileSystem.Path.Combine(workspacesDirectory, ".leases");
        if (FileSystemPaths.TryGetAttributes(fileSystem, directory) is { } attributes &&
            (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
        {
            throw new UnsafeWorkspaceStorageException(
                "Workspace lease storage must be a regular directory, not a file or symbolic link.");
        }

        fileSystem.Directory.CreateDirectory(directory);
        var path = fileSystem.Path.Combine(directory, $"{workspaceId:D}.lock");

        try
        {
            return OpenLockFile(fileSystem, path, exclusive);
        }
        catch (IOException exception) when (IsContended(exception))
        {
            var message = exclusive
                ? $"Workspace '{workspaceId:D}' is in use. Stop any indexing, watching, or MCP sessions and wait for active workspace requests or commands to finish before deleting it."
                : $"Workspace '{workspaceId:D}' is being deleted. Wait for deletion to finish.";
            throw new WorkspaceUseBusyException(message, exception);
        }
    }

    internal static Stream OpenLockFile(
        IFileSystem fileSystem,
        string path,
        bool exclusive)
    {
        if (FileSystemPaths.TryGetAttributes(fileSystem, path) is { } attributes &&
            (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
        {
            throw new UnsafeWorkspaceStorageException(
                "Workspace lock files must be regular files, not directories or symbolic links.");
        }

        // Keep the lock file in place so every process locks the same inode.
        return fileSystem.FileStream.New(
            path,
            FileMode.OpenOrCreate,
            exclusive ? FileAccess.ReadWrite : FileAccess.Read,
            exclusive ? FileShare.None : FileShare.Read);
    }

    internal static bool IsContended(IOException exception)
    {
        // FileStream reports Windows sharing violations as HRESULTs and Unix flock contention as errno.
        if (OperatingSystem.IsWindows())
        {
            return exception.HResult == unchecked((int)0x80070020);
        }

        var wouldBlock = OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD() ? 35 : 11;

        return exception.HResult == wouldBlock;
    }
}
