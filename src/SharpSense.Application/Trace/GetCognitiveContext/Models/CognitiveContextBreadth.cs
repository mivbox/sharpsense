namespace SharpSense.Application.Trace.GetCognitiveContext.Models;

/// <summary>Observed code, document and project counts for the analyzed scope.</summary>
public sealed record CognitiveContextBreadth(
    int CodeSymbols,
    int Files,
    int Projects,
    int SymbolsWithoutProject);
