using Microsoft.Extensions.DependencyInjection;
using SharpSense.Cli.Analyze;
using SharpSense.Cli.Context;
using SharpSense.Cli.Doctor;
using SharpSense.Cli.Execute;
using SharpSense.Cli.Inheritors;
using SharpSense.Cli.Mcp;
using SharpSense.Cli.Memory;
using SharpSense.Cli.Search;
using SharpSense.Cli.Shared;
using SharpSense.Cli.Trace;
using SharpSense.Cli.Ui;
using SharpSense.Cli.Workspaces;
using Spectre.Console;
using Spectre.Console.Cli;
using System.Diagnostics;

namespace SharpSense.Cli;

internal partial class Program
{
    protected Program()
    {
    }

    public static CommandApp CreateCommandApp(
        IAnsiConsole? console = null,
        Action<IServiceCollection>? configureServices = null,
        bool enableFileLogging = true)
    {
        var app = new CommandApp();
        ConfigureCommandApp(app, console, configureServices, enableFileLogging);

        return app;
    }

    private static void ConfigureCommandApp(
        ICommandApp app,
        IAnsiConsole? console,
        Action<IServiceCollection>? configureServices,
        bool enableFileLogging)
    {
        ArgumentNullException.ThrowIfNull(app);

        var executionContext = CreateExecutionContext(console, configureServices, enableFileLogging);

        app.Configure(config =>
        {
            if (console is not null)
            {
                config.Settings.Console = console;
            }

            config.UseStrictParsing();
            config.SetApplicationName("sharpsense");
            config.SetApplicationVersion(
                FileVersionInfo.GetVersionInfo(typeof(Program).Assembly.Location).ProductVersion ??
                typeof(Program).Assembly.GetName().Version?.ToString() ?? "unknown");

            AddCommand<WorkspaceCreateCommand>(
                config,
                "configure",
                "Alias for workspace create; prompts for missing inputs in an interactive terminal.",
                executionContext);
            ConfigureWorkspaceBranch(config, executionContext);
            ConfigureAnalysisCommands(config, executionContext);
            ConfigureQueryCommands(config, executionContext);
        });
    }

    private static void ConfigureAnalysisCommands(
        IConfigurator config,
        CliCommandExecutionContext? executionContext)
    {
        AddCommand<AnalyzeCommand>(
            config,
            "analyze",
            "Analyze every source in the selected registered workspace.",
            executionContext);
        AddCommand<DoctorCommand>(
            config,
            "doctor",
            "Check local indexing prerequisites and inspect the repository index without changing its database.",
            executionContext);
        AddCommand<ExecuteCommand>(
            config,
            "execute",
            "Run a local command and reduce its output into compact excerpts.",
            executionContext);
        AddCommand<McpCommand>(
            config,
            "mcp",
            "Start an MCP server over stdio; use --workspace or discover a unique workspace from this directory.",
            executionContext);
        AddCommand<UiCommand>(
            config,
            "ui",
            "Start the embedded SharpSense UI.",
            executionContext);
    }

    private static void ConfigureQueryCommands(
        IConfigurator config,
        CliCommandExecutionContext? executionContext)
    {
        AddCommand<ContextCommand>(
            config,
            "context",
            "Show immediate callers, callees, and hierarchy breadth for a node ID.",
            executionContext);
        AddCommand<InheritorsCommand>(
            config,
            "inheritors",
            "List direct inheritors or interface implementers for a node ID.",
            executionContext);
        AddCommand<MemoryCommand>(
            config,
            "memory",
            "Manage semantic memories: add --node-id, list (workspace or --node-id), get --memory-id/--memory-ids, or remove --memory-id.",
            executionContext);
        AddCommand<SearchCommand>(
            config,
            "search",
            "Search the current repository index as JSON or TOON.",
            executionContext);
        AddCommand<TraceCommand>(
            config,
            "trace",
            "Trace callers or callees for a node ID.",
            executionContext);
    }

    private static void ConfigureWorkspaceBranch(
        IConfigurator config,
        CliCommandExecutionContext? executionContext)
    {
        config.AddBranch(
            "workspace",
            workspace =>
            {
                workspace.SetDescription("Create and manage named workspaces stored under ~/.sharpsense.");
                AttachData(
                    workspace.AddCommand<WorkspaceCreateCommand>("create")
                        .WithDescription(
                            "Create a workspace, with guided setup for missing inputs in an interactive terminal."),
                    executionContext);
                AttachData(
                    workspace.AddCommand<WorkspaceListCommand>("list")
                        .WithDescription("List registered workspaces without opening their databases."),
                    executionContext);
                AttachData(
                    workspace.AddCommand<WorkspaceListCommand>("ls")
                        .WithDescription("Alias for workspace list."),
                    executionContext);
                AttachData(
                    workspace.AddCommand<WorkspaceUseCommand>("use")
                        .WithDescription("Save the default workspace for CLI commands; --workspace overrides it."),
                    executionContext);
                AttachData(
                    workspace.AddCommand<WorkspaceShowCommand>("show")
                        .WithDescription("Show workspace sources and storage locations."),
                    executionContext);
                AttachData(
                    workspace.AddCommand<WorkspaceRenameCommand>("rename")
                        .WithDescription("Rename a workspace while preserving its identity and index."),
                    executionContext);
                AttachData(
                    workspace.AddCommand<WorkspaceAddCommand>("add")
                        .WithDescription("Add sources to an existing workspace."),
                    executionContext);
                AttachData(
                    workspace.AddCommand<WorkspaceRemoveCommand>("remove")
                        .WithDescription("Remove selected sources; preserve the workspace and its database."),
                    executionContext);
                AttachData(
                    workspace.AddCommand<WorkspaceDeleteCommand>("delete")
                        .WithDescription(
                            "Permanently delete a workspace, its index, and its memories; preserve source files."),
                    executionContext);
                AttachData(
                    workspace.AddCommand<WorkspaceMergeCommand>("merge")
                        .WithDescription(
                            "Create a workspace combining sources from existing workspaces in the same repository."),
                    executionContext);
            });
    }

    private static void AddCommand<TCommand>(
        IConfigurator config,
        string name,
        string description,
        CliCommandExecutionContext? executionContext)
        where TCommand : class, ICommand
        => AttachData(config.AddCommand<TCommand>(name).WithDescription(description), executionContext);

    internal static CliCommandExecutionContext? CreateExecutionContext(
        IAnsiConsole? console,
        Action<IServiceCollection>? configureServices,
        bool enableFileLogging)
        => console is null && configureServices is null && enableFileLogging
            ? null
            : new CliCommandExecutionContext(console, configureServices, enableFileLogging);

    private static void AttachData(
        ICommandConfigurator commandConfigurator,
        CliCommandExecutionContext? executionContext)
    {
        ArgumentNullException.ThrowIfNull(commandConfigurator);

        if (executionContext is not null)
        {
            commandConfigurator.WithData(executionContext);
        }
    }
}
