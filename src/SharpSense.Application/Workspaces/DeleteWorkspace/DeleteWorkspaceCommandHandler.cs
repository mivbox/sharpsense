using FluentResults;
using SharpSense.Application.Shared.Abstractions;
using SharpSense.Application.Workspaces.Abstractions;
using SharpSense.Application.Workspaces.DeleteWorkspace.Models;

namespace SharpSense.Application.Workspaces.DeleteWorkspace;

internal sealed class DeleteWorkspaceCommandHandler(IWorkspaceDeletion deletion)
    : ICommandHandler<DeleteWorkspaceCommand, Result>
{
    public Task<Result> Handle(DeleteWorkspaceCommand command, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        ct.ThrowIfCancellationRequested();

        return Task.FromResult(
            command.WorkspaceId == Guid.Empty
                ? Result.Fail("Workspace ID must be a non-empty GUID.")
                : deletion.Delete(command.WorkspaceId, ct));
    }
}
