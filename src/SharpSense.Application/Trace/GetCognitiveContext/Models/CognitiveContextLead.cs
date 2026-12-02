using SharpSense.Domain.KnowledgeGraph.Enums;

namespace SharpSense.Application.Trace.GetCognitiveContext.Models;

/// <summary>An indexed relation and the static witness to its in-scope endpoint.</summary>
public sealed record CognitiveContextLead(
    int SourceId,
    int TargetId,
    EdgeType EdgeKind,
    int InScopeNodeId,
    IReadOnlyList<int> PathFromAnchor,
    string Reason);
