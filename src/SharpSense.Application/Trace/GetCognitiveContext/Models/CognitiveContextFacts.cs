namespace SharpSense.Application.Trace.GetCognitiveContext.Models;

/// <summary>Indexed facts read from a single graph snapshot for the investigation handler.</summary>
public sealed record CognitiveContextFacts(
    string GraphRevision,
    string StopReason,
    int NodeLimit,
    IReadOnlyDictionary<int, CognitiveContextHop> Reached,
    CognitiveContextBreadth? Breadth,
    CognitiveContextRelations? Contracts,
    CognitiveContextRelations? StateReferences,
    CognitiveContextRelations? Boundaries,
    IReadOnlyList<CognitiveContextSymbol> Symbols);
