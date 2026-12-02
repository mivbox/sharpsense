namespace SharpSense.Application.Trace.GetCognitiveContext.Models;

/// <summary>Observed unique callables by shortest distance from the anchor.</summary>
public sealed record CognitiveContextReach(int Direct, int Transitive);
