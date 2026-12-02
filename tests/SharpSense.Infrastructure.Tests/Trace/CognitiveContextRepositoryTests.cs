using AwesomeAssertions;
using SharpSense.Application.Trace.GetCognitiveContext.Models;
using SharpSense.Application.Trace.Models;
using SharpSense.Domain.KnowledgeGraph.Enums;
using SharpSense.Infrastructure.Persistence;
using SharpSense.Infrastructure.Persistence.Records;
using SharpSense.Infrastructure.Tests.TestData;
using SharpSense.Infrastructure.Trace;
using SharpSense.Testkit;
using static SharpSense.Infrastructure.Tests.TestData.KnowledgeGraphFixture;

namespace SharpSense.Infrastructure.Tests.Trace;

public sealed class CognitiveContextRepositoryTests
{
    [Fact]
    public async Task WhenFocusHasTwoShortestPaths_ThenOnlyTheSelectedWitnessContributesLeads()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = new InMemoryContextFactory<SharpSenseDbContext>(options => new(options));
        await using var db = await database.GetContext(ct);
        await KnowledgeGraphFixture.Seed(db, ct);
        var fields = await AddCodeNodes(db, TargetNodeId, 5, NodeType.Field, ct);
        db.GraphNodes.AddRange(
            new GraphNodeRecord
            {
                Id = 900,
                CanonicalId = "http:fixture",
                Kind = GraphNodeKind.Http
            },
            new GraphNodeRecord
            {
                Id = 901,
                CanonicalId = "package:fixture",
                Kind = GraphNodeKind.Package
            });
        db.DependencyEdges.AddRange(
            Relation(TargetNodeId, CachedMessageNodeId, EdgeType.MethodCall),
            Relation(FormatterNodeId, DirectCallerNodeId, EdgeType.MethodCall),
            Relation(CachedMessageNodeId, DirectCallerNodeId, EdgeType.MethodCall),
            Relation(TargetNodeId, MessageNodeId, EdgeType.MethodCall),
            Relation(FormatterNodeId, TargetNodeId, EdgeType.Implements),
            Relation(FormatterNodeId, 900, EdgeType.HttpRequest),
            Relation(CachedMessageNodeId, 901, EdgeType.Import));
        db.DependencyEdges.AddRange(fields.Select(field => Relation(FormatterNodeId, field.Id, EdgeType.FieldAccess)));
        db.DependencyEdges.Add(Relation(CachedMessageNodeId, fields[0].Id, EdgeType.FieldAccess));
        await db.SaveChangesAsync(ct);
        var repository = new CognitiveContextRepository(database.CreateDbContextFactory());

        var result = await repository.GetCognitiveContext(
            new GetCognitiveContextQuery(TargetNodeId, FocusNodeId: DirectCallerNodeId),
            ct);

        result.IsSuccess.Should().BeTrue();
        var brief = result.Value;
        brief.StopReason.Should().Be("focus_found");
        brief.Reached[DirectCallerNodeId].Should().Be(new CognitiveContextHop(2, FormatterNodeId));
        brief.Breadth!.CodeSymbols.Should().Be(3);
        brief.Contracts!.Count.Should().Be(1);
        brief.Contracts.Sample.Should()
            .ContainSingle()
            .Which.InScopeNodeId.Should()
            .Be(TargetNodeId);

        brief.StateReferences!.Count.Should().Be(5);
        brief.StateReferences.Sample.Select(lead => lead.TargetId)
            .Should()
            .Equal(fields.Take(3).Select(field => field.Id));

        brief.Boundaries!.Sample.Should()
            .ContainSingle()
            .Which.Should()
            .Be(new CognitiveContextRelation(FormatterNodeId, 900, EdgeType.HttpRequest, FormatterNodeId));

        brief.Symbols.Select(symbol => symbol.NodeId)
            .Should()
            .NotContain([CachedMessageNodeId, MessageNodeId, 900, 901]);
    }

    [Fact]
    public async Task WhenContractsTouchMultipleCallables_ThenCountsOnceAndRanksByNearestEndpoint()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = new InMemoryContextFactory<SharpSenseDbContext>(options => new(options));
        await using var db = await database.GetContext(ct);
        await KnowledgeGraphFixture.Seed(db, ct);
        db.DependencyEdges.AddRange(
            Relation(TargetNodeId, CachedMessageNodeId, EdgeType.MethodCall),
            Relation(MessageNodeId, TargetNodeId, EdgeType.Implements),
            Relation(TargetNodeId, FormatterNodeId, EdgeType.Implements),
            Relation(CachedMessageNodeId, FormatterNodeId, EdgeType.Implements),
            Relation(CachedMessageNodeId, MessageNodeId, EdgeType.Implements));
        await db.SaveChangesAsync(ct);
        var repository = new CognitiveContextRepository(database.CreateDbContextFactory());

        var result = await repository.GetCognitiveContext(new GetCognitiveContextQuery(TargetNodeId), ct);

        result.IsSuccess.Should().BeTrue();
        var contracts = result.Value.Contracts!;
        contracts.Count.Should().Be(4);
        contracts.Sample.Should()
            .Equal(
                new CognitiveContextRelation(TargetNodeId, FormatterNodeId, EdgeType.Implements, TargetNodeId),
                new CognitiveContextRelation(MessageNodeId, TargetNodeId, EdgeType.Implements, TargetNodeId),
                new CognitiveContextRelation(
                    CachedMessageNodeId,
                    FormatterNodeId,
                    EdgeType.Implements,
                    FormatterNodeId));
    }

    [Theory]
    [InlineData(1, "depth_limit")]
    [InlineData(2, "complete")]
    public async Task WhenCallersHaveACycle_ThenDepthLimitRequiresAnUnseenCallable(int depth, string stopReason)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = new InMemoryContextFactory<SharpSenseDbContext>(options => new(options));
        await using var db = await database.GetContext(ct);
        await KnowledgeGraphFixture.Seed(db, ct);
        db.DependencyEdges.Add(Relation(TargetNodeId, TransitiveCallerNodeId, EdgeType.MethodCall));
        await db.SaveChangesAsync(ct);
        var repository = new CognitiveContextRepository(database.CreateDbContextFactory());

        var result = await repository.GetCognitiveContext(
            new GetCognitiveContextQuery(TargetNodeId, TraceDirection.Caller, depth),
            ct);

        result.IsSuccess.Should().BeTrue();
        result.Value.StopReason.Should().Be(stopReason);
        result.Value.Reached.Keys.Should()
            .Equal(
                depth == 1
                    ? [TargetNodeId, DirectCallerNodeId]
                    : new[] { TargetNodeId, DirectCallerNodeId, TransitiveCallerNodeId });
    }

    [Theory]
    [InlineData(500, "complete")]
    [InlineData(501, "node_limit")]
    public async Task WhenFrontierFillsBudget_ThenOnlyAnOmittedCallableCausesTruncation(int count, string stopReason)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = new InMemoryContextFactory<SharpSenseDbContext>(options => new(options));
        await using var db = await database.GetContext(ct);
        await KnowledgeGraphFixture.Seed(db, ct);
        var callees = await AddCodeNodes(db, CachedMessageNodeId, count, NodeType.Method, ct);
        db.DependencyEdges.AddRange(
            callees.Select(node => Relation(CachedMessageNodeId, node.Id, EdgeType.MethodCall)));
        await db.SaveChangesAsync(ct);
        var repository = new CognitiveContextRepository(database.CreateDbContextFactory());

        var result = await repository.GetCognitiveContext(new GetCognitiveContextQuery(CachedMessageNodeId), ct);

        result.IsSuccess.Should().BeTrue();
        result.Value.StopReason.Should().Be(stopReason);
        result.Value.Reached.Keys.Should()
            .Equal(callees.Take(500).Select(node => node.Id).Prepend(CachedMessageNodeId));
    }

    [Theory]
    [InlineData(TargetNodeId, "focus_found", 1)]
    [InlineData(CachedMessageNodeId, "complete", null)]
    public async Task WhenFocusIsAnchorOrDisconnected_ThenDoesNotSubstituteTheNeighborhood(
        int focusId,
        string stopReason,
        int? scopeCount)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = new InMemoryContextFactory<SharpSenseDbContext>(options => new(options));
        await using var db = await database.GetContext(ct);
        await KnowledgeGraphFixture.Seed(db, ct);
        var repository = new CognitiveContextRepository(database.CreateDbContextFactory());

        var result = await repository.GetCognitiveContext(
            new GetCognitiveContextQuery(TargetNodeId, FocusNodeId: focusId),
            ct);

        result.IsSuccess.Should().BeTrue();
        result.Value.StopReason.Should().Be(stopReason);
        var observedCount = result.Value.Breadth?.CodeSymbols;
        observedCount.Should().Be(scopeCount);
        result.Value.Symbols.Select(symbol => symbol.NodeId)
            .Should()
            .BeEquivalentTo(new[] { TargetNodeId, focusId }.Distinct());
    }

    private static DependencyEdgeRecord Relation(
        int sourceId,
        int targetId,
        EdgeType edgeKind)
        => new()
        {
            CallerNodeId = sourceId,
            CalleeNodeId = targetId,
            EdgeType = edgeKind
        };
}
