using SharpSense.Application.Indexing;
using SharpSense.Application.Workspaces.Abstractions;

namespace SharpSense.Infrastructure.Storage;

/// <summary>Manages named workspace definitions and exclusive indexing leases in the SharpSense home directory.</summary>
public interface IWorkspaceCatalog : IWorkspaceDeletion
{
    Guid? GetDefaultWorkspaceId();

    WorkspaceSelection Use(string nameOrId);

    /// <summary>Prevents deletion while the selected registration is in use.</summary>
    IDisposable AcquireUseLease(WorkspaceSelection selection);

    IDisposable AcquireIndexLease(WorkspaceSelection selection);

    IReadOnlyList<WorkspaceSelection> List();

    /// <summary>Resolves an explicit selector or the saved CLI default. Never infers a workspace from a directory.</summary>
    WorkspaceSelection Resolve(string? nameOrId);

    /// <summary>Finds one workspace containing the directory. Never reads the saved CLI default.</summary>
    WorkspaceSelection ResolveFromDirectory(string workingDirectory);

    WorkspaceSelection ResolveById(Guid id);

    WorkspaceSelection Create(
        string name,
        string workspaceRoot,
        IEnumerable<WorkspaceSource> sources);

    WorkspaceSelection AddSources(string nameOrId, IEnumerable<WorkspaceSource> sources);

    WorkspaceSelection Rename(string nameOrId, string name);

    WorkspaceSelection Update(
        string nameOrId,
        string name,
        IEnumerable<WorkspaceSource> sources);

    WorkspaceSourceRemoval RemoveSources(string nameOrId, IEnumerable<WorkspaceSource> sources);

    WorkspaceSelection Merge(string name, IEnumerable<string> workspaceNames);
}
