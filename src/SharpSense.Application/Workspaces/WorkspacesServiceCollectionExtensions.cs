using FluentResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SharpSense.Application.Shared.Abstractions;
using SharpSense.Application.Workspaces.DeleteWorkspace;
using SharpSense.Application.Workspaces.DeleteWorkspace.Models;

namespace SharpSense.Application.Workspaces;

public static class WorkspacesServiceCollectionExtensions
{
    public static IServiceCollection AddWorkspaces(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddTransient<ICommandHandler<DeleteWorkspaceCommand, Result>, DeleteWorkspaceCommandHandler>();

        return services;
    }
}
