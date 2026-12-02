using FluentResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SharpSense.Application.Shared.Abstractions;
using SharpSense.Application.Workspaces;
using SharpSense.Application.Workspaces.DeleteWorkspace.Models;
using SharpSense.Cli.Shared;
using SharpSense.Infrastructure.Storage;
using Spectre.Console.Cli;
using System.ComponentModel;

namespace SharpSense.Cli.Workspaces;

internal sealed class WorkspaceDeleteCommand : WorkspaceCatalogCommand<WorkspaceDeleteCommand.Settings>
{
    public sealed class Settings : CliSettings
    {
        [CommandArgument(0, "<name-or-id>")]
        public string NameOrId { get; init; } = string.Empty;

        [CommandOption("--yes")]
        [Description("Confirm permanent deletion without a prompt.")]
        public bool Yes { get; init; }

        [CommandOption("--json")]
        [Description("Write machine-readable JSON. Requires --yes.")]
        public bool Json { get; init; }
    }

    protected override void Configure(Settings settings, IServiceCollection services)
    {
        base.Configure(settings, services);
        services.AddWorkspaces()
            .AddWorkspaceDeletionInfrastructure();
    }

    protected override async Task<int> Execute(
        CommandContext context,
        Settings settings,
        IHost host,
        CancellationToken ct)
    {
        var catalog = host.Services.GetRequiredService<IWorkspaceCatalog>();
        var interactions = host.Services.GetRequiredService<IWorkspaceInteractions>();
        if (!settings.Yes && (settings.Json || !interactions.IsInteractive))
        {
            CommandOutput.WriteError(context, "Deleting a workspace without a prompt requires --yes.");

            return 1;
        }

        var target = settings.NameOrId.Trim();
        if (!Guid.TryParse(target, out var workspaceId))
        {
            var selection = catalog.Resolve(target);
            workspaceId = selection.Definition.Id;
            target = $"{selection.Definition.Name} ({workspaceId:D})";
        }

        if (!settings.Yes &&
            !await interactions.Confirm(
                $"Permanently delete workspace '{target}', its index, and its memories? Source files will not be deleted.",
                ct))
        {
            return 0;
        }

        var handler = host.Services.GetRequiredService<ICommandHandler<DeleteWorkspaceCommand, Result>>();
        var result = await handler.Handle(new DeleteWorkspaceCommand(workspaceId), ct);
        if (result.IsFailed)
        {
            CommandOutput.WriteError(context, string.Join("; ", result.Errors.Select(static error => error.Message)));

            return 1;
        }

        WorkspaceOutput.WriteDeletion(context, workspaceId, settings.Json);

        return 0;
    }
}
