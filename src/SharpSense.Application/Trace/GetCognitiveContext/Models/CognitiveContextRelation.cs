using SharpSense.Domain.KnowledgeGraph.Enums;

namespace SharpSense.Application.Trace.GetCognitiveContext.Models;

/// <summary>An indexed relationship with a selected in-scope endpoint.</summary>
public sealed record CognitiveContextRelation(
    int SourceId,
    int TargetId,
    EdgeType EdgeKind,
    int InScopeNodeId);
