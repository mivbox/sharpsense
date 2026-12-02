using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SharpSense.Application.Workspaces.Abstractions;

namespace SharpSense.Infrastructure.Storage;

public static class WorkspaceDeletionInfrastructureServiceCollectionExtensions
{
    public static IServiceCollection AddWorkspaceDeletionInfrastructure(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddWorkspaceCatalog();
        services.TryAddSingleton<IWorkspaceDeletion>(provider => provider.GetRequiredService<IWorkspaceCatalog>());

        return services;
    }
}
