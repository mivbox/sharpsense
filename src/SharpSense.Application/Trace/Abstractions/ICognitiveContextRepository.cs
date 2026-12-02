using FluentResults;
using SharpSense.Application.Trace.GetCognitiveContext.Models;

namespace SharpSense.Application.Trace.Abstractions;

/// <summary>Reads callable witnesses and investigation evidence from one graph snapshot.</summary>
public interface ICognitiveContextRepository
{
    Task<Result<CognitiveContextFacts>> GetCognitiveContext(GetCognitiveContextQuery query, CancellationToken ct);
}
