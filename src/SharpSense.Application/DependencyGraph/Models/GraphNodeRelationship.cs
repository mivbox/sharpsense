namespace SharpSense.Application.DependencyGraph.Models;

public sealed record GraphNodeRelationship(
    string Type,
    string Direction,
    string? Metadata);
