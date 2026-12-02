namespace SharpSense.Cli.Ui.Api;

public sealed record ToolDescriptor(
    string Id,
    string Name,
    string Description,
    bool RequiresNode);
