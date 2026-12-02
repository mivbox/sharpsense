using JetBrains.Annotations;
using Serilog;
using SharpSense.Cli.Shared;
using SharpSense.Infrastructure.CommandExecution;

if (args is
    [
        CommandProcessSupervisor.Argument, var pipeName, var workingDirectory, var executable, .. var commandArguments
    ])
{
    await using var standardOutput = Console.OpenStandardOutput();
    await using var standardError = Console.OpenStandardError();

    return await CommandProcessSupervisor.Run(
        pipeName,
        workingDirectory,
        executable,
        commandArguments,
        standardOutput,
        standardError);
}

try
{
    SharpSenseLogging.UseGlobalLogger(isVerbose: false, commandName: null, enableConsoleLogging: false);
    var logger = Log.ForContext<Program>();
    logger.Information("Configuring SharpSense CLI command application.");
    var app = SharpSense.Cli.Program.CreateCommandApp();
    logger.Information("SharpSense CLI command application configured successfully.");
    logger.Information("Running SharpSense CLI.");

    return await app.RunAsync(args);
}
catch (Exception ex)
{
    Log.Error(ex, "SharpSense CLI terminated unexpectedly.");
    await Console.Error.WriteLineAsync(ex.GetBaseException().Message);

    return 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}

namespace SharpSense.Cli
{
    [UsedImplicitly]
    internal partial class Program;
}
