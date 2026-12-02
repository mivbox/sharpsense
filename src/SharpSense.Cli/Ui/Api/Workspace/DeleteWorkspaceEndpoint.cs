using FluentResults;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using SharpSense.Application.Shared.Abstractions;
using SharpSense.Application.Workspaces.DeleteWorkspace.Models;

namespace SharpSense.Cli.Ui.Api;

internal static class DeleteWorkspaceEndpoint
{
    public static IEndpointRouteBuilder MapDeleteWorkspaceEndpoint(this IEndpointRouteBuilder builder)
    {
        builder.MapDelete("/{workspaceId:guid}", DeleteWorkspace)
            .WithName(nameof(DeleteWorkspace))
            .Produces(StatusCodes.Status204NoContent)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        return builder;
    }

    private static async Task<IResult> DeleteWorkspace(
        Guid workspaceId,
        ICommandHandler<DeleteWorkspaceCommand, Result> handler,
        CancellationToken ct)
    {
        var result = await handler.Handle(new DeleteWorkspaceCommand(workspaceId), ct);

        return result.IsSuccess ? Results.NoContent() : UiProblemResults.Failure(result.Errors);
    }
}
