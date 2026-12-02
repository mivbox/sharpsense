using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;
using Spectre.Console.Cli;

namespace SharpSense.Cli.Shared;

/// <summary>
/// Base class for async commands that require a full ASP.NET Core WebApplication host
/// (e.g., serving UI assets or HTTP APIs).
/// </summary>
internal abstract class AbstractWebAsyncCommand<TSettings> : AsyncCommand<TSettings>
    where TSettings : GlobalSettings
{
    private static ILogger Logger => Log.ForContext<AbstractWebAsyncCommand<TSettings>>();

    protected abstract void ConfigureServices(TSettings settings, IServiceCollection services);

    protected abstract void ConfigureApp(TSettings settings, WebApplication app);

    public sealed override async Task<int> ExecuteAsync(
        CommandContext context,
        TSettings settings,
        CancellationToken cancellationToken)
    {
        var executionContext = CommandOutput.GetExecutionContext(context);
        var enableFileLogging = executionContext?.EnableFileLogging ?? true;
        var previousLogger = Log.Logger;
        SharpSenseLogging.UseGlobalLogger(
            settings.IsVerbose,
            context.Name,
            enableConsoleLogging: true,
            enableFileLogging);

        var builder = WebApplication.CreateBuilder();
        var logFilePath = enableFileLogging ? SharpSenseLogging.GetLogFilePath(context.Name) : null;
        WebApplication? app = null;

        try
        {
            builder.Host.UseSerilog((_, cfg) =>
                SharpSenseLogging.ConfigureLogger(cfg, settings.IsVerbose, logFilePath, true, enableFileLogging));

            Logger.Information(
                "Building web host for command {CommandName} and settings type {SettingsType} with log file {LogFilePath}",
                context.Name,
                typeof(TSettings).FullName,
                logFilePath ?? "<disabled>");
            ConfigureServices(settings, builder.Services);
            executionContext?.ConfigureServices?.Invoke(builder.Services);
            Logger.Information("Finished configuring web services for {SettingsType}", typeof(TSettings).FullName);

            app = builder.Build();
            Logger.Information(
                "Web service provider built successfully for {SettingsType}",
                typeof(TSettings).FullName);

            app.UseSerilogRequestLogging();
            ConfigureApp(settings, app);

            await app.StartAsync(cancellationToken);
            Logger.Information("Web host started for {SettingsType}", typeof(TSettings).FullName);
            await app.WaitForShutdownAsync(token: cancellationToken);

            return 0;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Web command execution failed for {SettingsType}", typeof(TSettings).FullName);
            CommandOutput.WriteError(
                context,
                ex.GetBaseException().Message);

            return 1;
        }
        finally
        {
            if (app is not null)
            {
                Logger.Information("Stopping web host for {SettingsType}", typeof(TSettings).Name);
                await app.StopAsync(CancellationToken.None);
                Logger.Information("Web host stopped for {SettingsType}", typeof(TSettings).Name);
                await app.DisposeAsync();
            }

            await Log.CloseAndFlushAsync();
            Log.Logger = previousLogger;
        }
    }
}
