using System.IO.Abstractions;

namespace SharpSense.Infrastructure.Storage;

/// <summary>
/// Holds exclusive ownership of a workspace's indexing plan across CLI and UI processes.
/// The lock file remains after disposal so another process cannot lock a different inode.
/// </summary>
internal sealed class WorkspaceIndexLease : IDisposable
{
    private Stream? _handle;
    private readonly IDisposable _useLease;

    private WorkspaceIndexLease(Stream handle, IDisposable useLease)
    {
        _handle = handle;
        _useLease = useLease;
    }

    internal static WorkspaceIndexLease Acquire(
        IFileSystem fileSystem,
        string directoryPath,
        string workspaceName,
        IDisposable useLease)
    {
        try
        {
            return new WorkspaceIndexLease(Open(fileSystem, directoryPath, workspaceName), useLease);
        }
        catch
        {
            useLease.Dispose();
            throw;
        }
    }

    private static Stream Open(
        IFileSystem fileSystem,
        string directoryPath,
        string workspaceName)
    {
        var lockPath = fileSystem.Path.Combine(directoryPath, ".index.lock");
        try
        {
            return WorkspaceUseLease.OpenLockFile(fileSystem, lockPath, exclusive: true);
        }
        catch (IOException exception)
        {
            var busy = new WorkspaceIndexBusyException(
                $"Workspace '{workspaceName}' is already being indexed or watched by another command or UI session. Stop that session before indexing or changing workspace sources.");
            busy.Data["LockPath"] = lockPath;
            busy.Data["LockError"] = exception.Message;
            throw busy;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _handle, null) is not { } handle)
        {
            return;
        }

        using (_useLease)
        {
            handle.Dispose();
        }
    }
}
