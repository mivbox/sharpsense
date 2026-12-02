using FluentResults;

namespace SharpSense.Application.Workspaces.Abstractions;

public interface IWorkspaceDeletion
{
    /// <summary>Permanently removes an idle, non-default workspace and its SharpSense-owned data.</summary>
    Result Delete(Guid workspaceId, CancellationToken ct);
}
