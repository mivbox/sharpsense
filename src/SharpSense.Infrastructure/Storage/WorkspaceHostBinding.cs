namespace SharpSense.Infrastructure.Storage;

internal sealed class WorkspaceHostBinding(WorkspaceSelection selection, IDisposable lease) : IDisposable
{
    public WorkspaceSelection Selection { get; } = selection;

    public void Dispose() => lease.Dispose();
}
