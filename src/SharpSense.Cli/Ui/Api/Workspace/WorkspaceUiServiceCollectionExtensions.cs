using Microsoft.Extensions.DependencyInjection;
using SharpSense.Application.Workspaces;
using SharpSense.Cli.Shared;
using SharpSense.Infrastructure.Storage;

namespace SharpSense.Cli.Ui.Api;

internal static class WorkspaceUiServiceCollectionExtensions
{
    public static IServiceCollection AddWorkspaceUi(
        this IServiceCollection services,
        WorkspaceUiOptions options)
    {
        services.AddSingleton(options);

        return services.AddWorkspaceExecution()
            .AddWorkspaces()
            .AddWorkspaceDeletionInfrastructure();
    }
}
