using SharpSense.Application.Trace.Models;
using SharpSense.Domain.KnowledgeGraph.Enums;

namespace SharpSense.Application.Trace.GetCognitiveContext.Models;

/// <summary>The static traversal policy and the reason it stopped.</summary>
public sealed record CognitiveContextTraversal(
    TraceDirection Direction,
    EdgeType EdgeKind,
    int MaxDepth,
    int NodeLimit,
    string StopReason);
