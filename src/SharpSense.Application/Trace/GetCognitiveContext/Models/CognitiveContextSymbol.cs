using SharpSense.Domain.KnowledgeGraph.Enums;

namespace SharpSense.Application.Trace.GetCognitiveContext.Models;

/// <summary>A code declaration used by the report. Locations are not call sites.</summary>
public sealed record CognitiveContextSymbol(
    int NodeId,
    string Name,
    NodeType Kind,
    string RelativeFilePath,
    int StartLine,
    int EndLine);
