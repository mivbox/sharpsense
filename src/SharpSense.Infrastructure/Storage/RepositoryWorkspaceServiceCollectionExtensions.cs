using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace SharpSense.Infrastructure.Storage;

public static class RepositoryWorkspaceServiceCollectionExtensions
{
    public static IServiceCollection AddWorkspaceCatalog(this IServiceCollection services)
    {
        services.AddFileSystem();
        services.TryAddSingleton<IWorkspaceCatalog, WorkspaceCatalog>();
        services.TryAddScoped<IWorkspaceScope, WorkspaceScope>();

        return services;
    }

    public static IServiceCollection AddRepositoryWorkspace(
        this IServiceCollection services,
        string? workspaceNameOrId = null) =>
        AddBoundWorkspace(services, catalog => catalog.Resolve(workspaceNameOrId));

    /// <summary>Registers a prebound workspace; the caller owns its lifetime and any use lease.</summary>
    public static IServiceCollection AddRepositoryWorkspace(
        this IServiceCollection services,
        WorkspaceSelection selection)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(selection);

        services.AddFileSystem();
        services.AddSingleton(selection);
        services.AddSingleton(selection.Workspace);

        return services;
    }

    public static IServiceCollection AddRepositoryWorkspaceFromDirectory(
        this IServiceCollection services,
        string workingDirectory) =>
        AddBoundWorkspace(services, catalog => catalog.ResolveFromDirectory(workingDirectory));

    private static IServiceCollection AddBoundWorkspace(
        IServiceCollection services,
        Func<IWorkspaceCatalog, WorkspaceSelection> resolve)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddWorkspaceCatalog();
        services.TryAddSingleton(provider =>
        {
            var catalog = provider.GetRequiredService<IWorkspaceCatalog>();
            var selection = resolve(catalog);

            return new WorkspaceHostBinding(selection, catalog.AcquireUseLease(selection));
        });
        services.TryAddSingleton(provider => provider.GetRequiredService<WorkspaceHostBinding>().Selection);
        services.TryAddSingleton(provider => provider.GetRequiredService<WorkspaceSelection>().Workspace);

        return services;
    }
}
