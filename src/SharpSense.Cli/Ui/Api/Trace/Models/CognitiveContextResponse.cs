using SharpSense.Application.Trace.GetCognitiveContext.Models;

namespace SharpSense.Cli.Ui.Api;

public sealed record CognitiveContextResponse(
    string GraphRevision,
    int AnchorNodeId,
    CognitiveContextTraversal Traversal,
    CognitiveContextReach Reach,
    CognitiveContextBreadth Breadth,
    CognitiveContextLeads Contracts,
    CognitiveContextLeads StateReferences,
    CognitiveContextLeads Boundaries,
    IReadOnlyList<CognitiveContextSymbol> Symbols,
    CognitiveContextAnalysisCoverage Coverage);
