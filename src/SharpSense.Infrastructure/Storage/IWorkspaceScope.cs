namespace SharpSense.Infrastructure.Storage;

/// <summary>Pins a workspace and prevents its deletion for the lifetime of the bound service scope.</summary>
public interface IWorkspaceScope
{
    WorkspaceSelection Selection { get; }
    bool SkipEmbeddings { get; }
    bool DisableEmbeddingCache { get; }

    void Bind(
        WorkspaceSelection selection,
        bool skipEmbeddings = false,
        bool disableEmbeddingCache = false);
}
