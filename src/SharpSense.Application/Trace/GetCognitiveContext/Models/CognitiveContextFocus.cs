namespace SharpSense.Application.Trace.GetCognitiveContext.Models;

/// <summary>The selected witness, or a focus that was not observed within the traversal.</summary>
public sealed record CognitiveContextFocus(
    int NodeId,
    string Status,
    IReadOnlyList<int> PathFromAnchor);
