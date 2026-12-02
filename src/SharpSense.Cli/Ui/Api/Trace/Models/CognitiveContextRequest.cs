namespace SharpSense.Cli.Ui.Api;

public sealed record CognitiveContextRequest(
    int NodeId,
    string ExpectedAnchorCanonicalId,
    string Direction = "callee",
    int MaxDepth = 3);
