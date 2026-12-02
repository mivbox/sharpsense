using FluentResults;
using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SharpSense.Application.ImpactAnalysis;
using SharpSense.Application.ImpactAnalysis.ImpactAnalysis.Models;
using SharpSense.Application.ImpactAnalysis.Models;
using SharpSense.Application.Memory;
using SharpSense.Application.Memory.Abstractions;
using SharpSense.Application.Shared.Abstractions;
using SharpSense.Application.Shared.Models;
using SharpSense.Application.Trace;
using SharpSense.Application.Trace.Abstractions;
using SharpSense.Application.Trace.GetTraceGraph.Models;
using SharpSense.Application.Trace.Models;
using SharpSense.Application.Trace.Trace.Models;
using SharpSense.Cli.Shared;
using SharpSense.Domain.KnowledgeGraph.Enums;
using SharpSense.Infrastructure.Embeddings;
using SharpSense.Infrastructure.ImpactAnalysis;
using SharpSense.Infrastructure.Memory;
using SharpSense.Infrastructure.Persistence;
using SharpSense.Infrastructure.Trace;
using Spectre.Console;
using Spectre.Console.Cli;
using System.Text.Json;

namespace SharpSense.Cli.Trace;

[UsedImplicitly]
internal sealed class TraceCommand : AbstractAsyncCommand<TraceCommand.Settings>
{
    [UsedImplicitly]
    public sealed class Settings : GlobalSettings
    {
        [CommandArgument(0, "<identifier>")]
        public string Identifier { get; init; } = string.Empty;

        [CommandOption("-d|--direction <DIRECTION>")]
        public string Direction { get; init; } = "callee";

        [CommandOption("--toon")]
        public bool UseToonFormat { get; init; }

        [CommandOption("--include-structural")]
        public bool IncludeStructural { get; init; }

        [CommandOption("--include-memories")]
        public bool IncludeMemories { get; init; }

        [CommandOption("--max-depth <DEPTH>")]
        public int MaxDepth { get; init; } = 1;

        public override ValidationResult Validate()
        {
            if (string.IsNullOrWhiteSpace(Identifier))
            {
                return ValidationResult.Error("A symbol identifier is required.");
            }

            if (NormalizeDirection(Direction) is null)
            {
                return ValidationResult.Error("Direction must be either 'caller' or 'callee'.");
            }

            if (MaxDepth is < 1 or > 10)
            {
                return ValidationResult.Error("--max-depth must be between 1 and 10.");
            }

            return base.Validate();
        }
    }

    protected override void Configure(
        Settings settings,
        IServiceCollection services)
    {
        services.AddSelectedWorkspace(settings);
        services.AddImpactAnalysis();
        services.AddImpactAnalysisInfrastructure();
        services.AddTrace();
        services.AddTraceInfrastructure();
        services.AddMemory();
        services.AddMemoryInfrastructure();
        services.AddEmbeddingsInfrastructure();
        services.AddPersistence();
    }

    protected override async Task<int> Execute(
        CommandContext context,
        Settings settings,
        IHost host,
        CancellationToken ct)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var traceNavigator = services.GetRequiredService<ITraceNavigator>();
        var direction = NormalizeDirection(settings.Direction) ??
            throw new InvalidOperationException("Direction validation should have prevented invalid values.");
        var includedEdgeTypes = settings.IncludeStructural
            ? KnowledgeGraphEdgeTypes.All
            : null;
        var rootNode = settings.UseToonFormat ||
            settings.IncludeMemories ||
            (direction == "callee" && settings.MaxDepth > 1)
                ? await traceNavigator.GetRootNode(settings.Identifier, ct)
                : null;
        var traceOutput = await QueryTrace(services, settings, direction, rootNode, includedEdgeTypes, ct);

        IReadOnlyDictionary<int, Domain.KnowledgeGraph.Nodes.MemoryNode[]>? memoriesByNodeId = null;
        if (settings.IncludeMemories && rootNode is not null)
        {
            var memoryRepository = services.GetRequiredService<IMemoryRepository>();
            memoriesByNodeId = await memoryRepository.GetNodeMemories(
                [rootNode.Id, .. traceOutput.Nodes.Select(static node => node.Id)],
                intents: null,
                ct);
        }

        var output = FormatTraceOutput(settings, direction, rootNode, traceOutput, memoriesByNodeId);

        CommandOutput.Write(context, output);

        return 0;
    }

    private static async Task<TraceQueryOutput> QueryTrace(
        IServiceProvider services,
        Settings settings,
        string direction,
        CodeNodeResult? rootNode,
        Domain.KnowledgeGraph.Enums.EdgeType[]? includedEdgeTypes,
        CancellationToken ct)
    {
        switch (direction)
        {
            case "caller":
                {
                    var impactResult = await services
                        .GetRequiredService<IQueryHandler<ImpactAnalysisQuery, ImpactAnalysisResult>>()
                        .Handle(
                            new ImpactAnalysisQuery(
                                settings.Identifier,
                                MaxDepth: settings.MaxDepth,
                                IncludeTransitive: settings.MaxDepth > 1,
                                IncludedEdgeTypes: includedEdgeTypes),
                            ct);

                    return new TraceQueryOutput(
                        ImpactedNodeMapper.Map(impactResult.ImpactedNodes),
                        impactResult,
                        null,
                        false);
                }

            case "callee":
                if (settings.MaxDepth > 1)
                {
                    if (rootNode is null)
                    {
                        return new TraceQueryOutput([], null, null, false);
                    }

                    var graphResult = await services
                        .GetRequiredService<IQueryHandler<GetTraceGraphQuery, Result<TraceGraphResult>>>()
                        .Handle(
                            new GetTraceGraphQuery(
                                rootNode.Id,
                                TraceDirection.Callee,
                                settings.MaxDepth,
                                includedEdgeTypes),
                            ct);

                    return graphResult.IsSuccess
                        ? new TraceQueryOutput(
                            graphResult.Value.Nodes,
                            null,
                            graphResult.Value.Dependencies,
                            graphResult.Value.Truncated)
                        : new TraceQueryOutput([], null, null, false);
                }

                var directCallees = await services
                    .GetRequiredService<IQueryHandler<TraceQuery, CodeNodeResult[]>>()
                    .Handle(new TraceQuery(settings.Identifier, includedEdgeTypes), ct);

                return new TraceQueryOutput(directCallees, null, null, false);

            default:
                throw new InvalidOperationException($"Unsupported direction '{direction}'.");
        }
    }

    private static string FormatTraceOutput(
        Settings settings,
        string direction,
        CodeNodeResult? rootNode,
        TraceQueryOutput traceOutput,
        IReadOnlyDictionary<int, Domain.KnowledgeGraph.Nodes.MemoryNode[]>? memoriesByNodeId)
    {
        if (settings.UseToonFormat)
        {
            if (rootNode is null)
            {
                return string.Empty;
            }

            return direction == "caller"
                ? TokenObjectNotation.SerializeCallerTrace(
                    rootNode,
                    traceOutput.Nodes,
                    traceOutput.ImpactResult?.Dependencies ?? [],
                    memoriesByNodeId)
                : TokenObjectNotation.SerializeCalleeTrace(
                    rootNode,
                    traceOutput.Nodes,
                    memoriesByNodeId,
                    traceOutput.CalleeDependencies,
                    traceOutput.CalleeTruncated);
        }

        if (settings.IncludeMemories)
        {
            return JsonSerializer.Serialize(
                new
                {
                    RootNode = rootNode,
                    Nodes = traceOutput.Nodes,
                    MemoriesByNodeId = memoriesByNodeId?.ToDictionary(
                        static pair => pair.Key,
                        static pair => pair.Value
                            .Select(static memory => new
                            {
                                memory.Id,
                                memory.Intent,
                                memory.IsStale,
                                memory.Tags
                            }))
                },
                CliJsonOptions.Default);
        }

        return JsonSerializer.Serialize(traceOutput.Nodes, CliJsonOptions.Default);
    }

    private sealed record TraceQueryOutput(
        CodeNodeResult[] Nodes,
        ImpactAnalysisResult? ImpactResult,
        ImpactedDependencyEdge[]? CalleeDependencies,
        bool CalleeTruncated);

    private static string? NormalizeDirection(string direction)
        => direction.Trim().ToLowerInvariant() switch
        {
            "caller" => "caller",
            "callee" => "callee",
            _ => null
        };
}
