namespace SharpSense.Application.Trace.GetCognitiveContext.Models;

/// <summary>A bounded, evidence-backed brief from one indexed graph revision.</summary>
public sealed record CognitiveContextResult(
    string GraphRevision,
    string Scope,
    int AnchorNodeId,
    CognitiveContextFocus? Focus,
    CognitiveContextTraversal Traversal,
    CognitiveContextReach? Reach,
    CognitiveContextBreadth? Breadth,
    CognitiveContextLeads? Contracts,
    CognitiveContextLeads? StateReferences,
    CognitiveContextLeads? Boundaries,
    IReadOnlyList<CognitiveContextSymbol> Symbols);
