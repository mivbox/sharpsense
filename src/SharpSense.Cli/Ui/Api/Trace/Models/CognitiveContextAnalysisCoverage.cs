namespace SharpSense.Cli.Ui.Api;

public sealed record CognitiveContextAnalysisCoverage(
    string StateReferences,
    string BodyStructure,
    string ControlFlow,
    string DataFlow);
