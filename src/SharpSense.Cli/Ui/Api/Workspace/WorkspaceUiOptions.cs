namespace SharpSense.Cli.Ui.Api;

internal sealed record WorkspaceUiOptions(
    string? InitialWorkspace,
    string WorkingDirectory,
    Uri Address);
