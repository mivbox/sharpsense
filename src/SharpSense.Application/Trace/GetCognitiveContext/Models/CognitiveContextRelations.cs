namespace SharpSense.Application.Trace.GetCognitiveContext.Models;

/// <summary>The observed count and ordered sample of an indexed relationship category.</summary>
public sealed record CognitiveContextRelations(int Count, IReadOnlyList<CognitiveContextRelation> Sample);
