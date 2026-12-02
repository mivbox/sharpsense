using Microsoft.Extensions.DependencyInjection;
using SharpSense.Application.Shared.Options;
using SharpSense.Infrastructure.Storage;

namespace SharpSense.Cli.Shared;

internal static class WorkspaceCommandServiceCollectionExtensions
{
    public static IServiceCollection AddSelectedWorkspace(
        this IServiceCollection services,
        GlobalSettings settings,
        bool discoverFromDirectory = false)
    {
        if (discoverFromDirectory && settings.Workspace is null)
        {
            var workingDirectory = CommandPathResolver.ResolveWorkspaceRoot(settings.WorkspaceRoot);
            services.AddRepositoryWorkspaceFromDirectory(workingDirectory);
        }
        else
        {
            services.AddRepositoryWorkspace(settings.Workspace);
        }

        services.AddOptions<WorkspaceExecutionOptions>()
            .Configure<WorkspaceSelection>((options, selection) =>
            {
                options.RepositoryRoot = selection.Workspace.RootPath;
                options.WorkspaceId = selection.Definition.Id.ToString();
                options.WorkspaceSources = selection.Definition.Sources;
            });

        return services;
    }
}
