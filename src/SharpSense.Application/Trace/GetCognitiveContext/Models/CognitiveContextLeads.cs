namespace SharpSense.Application.Trace.GetCognitiveContext.Models;

/// <summary>The observed total and bounded sample of indexed relationships in one bucket.</summary>
public sealed record CognitiveContextLeads(int ObservedRelations, IReadOnlyList<CognitiveContextLead> Items);
