namespace SharpSense.Infrastructure.Storage;

/// <summary>
/// Pins a request or background indexing job to one workspace for its entire service scope.
/// </summary>
internal sealed class WorkspaceScope(IWorkspaceCatalog catalog) : IWorkspaceScope, IDisposable
{
    private WorkspaceSelection? _selection;
    private IDisposable? _lease;

    public WorkspaceSelection Selection => _selection ??
        throw new InvalidOperationException("A workspace must be selected before resolving workspace services.");

    public bool SkipEmbeddings { get; private set; }

    public bool DisableEmbeddingCache { get; private set; }

    public void Bind(
        WorkspaceSelection selection,
        bool skipEmbeddings = false,
        bool disableEmbeddingCache = false)
    {
        ArgumentNullException.ThrowIfNull(selection);
        if (_selection is not null)
        {
            throw new InvalidOperationException("A workspace scope cannot change its selection after binding.");
        }

        _lease = catalog.AcquireUseLease(selection);
        _selection = selection;
        SkipEmbeddings = skipEmbeddings;
        DisableEmbeddingCache = disableEmbeddingCache;
    }

    public void Dispose() => Interlocked.Exchange(ref _lease, null)?.Dispose();
}
