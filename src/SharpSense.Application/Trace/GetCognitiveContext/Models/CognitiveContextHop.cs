namespace SharpSense.Application.Trace.GetCognitiveContext.Models;

/// <summary>A shortest hop from the anchor and its selected predecessor.</summary>
public sealed record CognitiveContextHop(int Distance, int? ParentId);
