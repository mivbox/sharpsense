using SharpSense.Application.Trace.Models;

namespace SharpSense.Application.Trace.GetCognitiveContext.Models;

/// <summary>Requests a brief for an indexed callable or a static witness to another callable.</summary>
public sealed record GetCognitiveContextQuery(
    int NodeId,
    TraceDirection Direction = TraceDirection.Callee,
    int MaxDepth = 3,
    int? FocusNodeId = null,
    string? ExpectedAnchorCanonicalId = null);
