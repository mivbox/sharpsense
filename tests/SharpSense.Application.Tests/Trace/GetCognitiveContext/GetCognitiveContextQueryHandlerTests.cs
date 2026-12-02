using AwesomeAssertions;
using FluentResults;
using Moq;
using SharpSense.Application.Shared.Errors;
using SharpSense.Application.Trace.Abstractions;
using SharpSense.Application.Trace.GetCognitiveContext;
using SharpSense.Application.Trace.GetCognitiveContext.Models;
using SharpSense.Application.Trace.Models;
using SharpSense.Domain.KnowledgeGraph.Enums;

namespace SharpSense.Application.Tests.Trace.GetCognitiveContext;

public sealed class GetCognitiveContextQueryHandlerTests
{
    private readonly Mock<ICognitiveContextRepository> _repository = new(MockBehavior.Strict);

    [Theory]
    [InlineData(0, TraceDirection.Callee, 3, null, null)]
    [InlineData(42, TraceDirection.Callee, 0, null, null)]
    [InlineData(42, TraceDirection.Callee, 11, null, null)]
    [InlineData(42, TraceDirection.Callee, 3, -1, null)]
    [InlineData(42, (TraceDirection)99, 3, null, null)]
    [InlineData(42, TraceDirection.Callee, 3, null, "   ")]
    public async Task WhenRequestIsInvalid_ThenDoesNotReadTheGraph(
        int nodeId,
        TraceDirection direction,
        int depth,
        int? focus,
        string? expectedCanonicalId)
    {
        var ct = TestContext.Current.CancellationToken;
        var handler = new GetCognitiveContextQueryHandler(_repository.Object);

        var result = await handler.Handle(
            new GetCognitiveContextQuery(nodeId, direction, depth, focus, expectedCanonicalId),
            ct);

        result.Errors.Should()
            .ContainSingle()
            .Which.Should()
            .BeOfType<ServiceError>()
            .Which.ErrorCode.Should()
            .Be(ServiceErrorCode.InvalidArgument);

        _repository.Verify(
            repository => repository.GetCognitiveContext(It.IsAny<GetCognitiveContextQuery>(), ct),
            Times.Never);
    }

    [Fact]
    public async Task WhenLeadBelongsToATransitiveCaller_ThenBriefIncludesItsAnchorOutwardPath()
    {
        var ct = TestContext.Current.CancellationToken;
        var query = new GetCognitiveContextQuery(42, TraceDirection.Caller);
        var facts = new CognitiveContextFacts(
            "fixture",
            "complete",
            500,
            new Dictionary<int, CognitiveContextHop>
            {
                [42] = new(0, null),
                [10] = new(1, 42),
                [17] = new(2, 10)
            },
            new CognitiveContextBreadth(3, 2, 1, 0),
            new CognitiveContextRelations(1, [new CognitiveContextRelation(10, 80, EdgeType.Implements, 10)]),
            new CognitiveContextRelations(1, [new CognitiveContextRelation(17, 91, EdgeType.FieldAccess, 17)]),
            new CognitiveContextRelations(
                2,
                [
                    new CognitiveContextRelation(17, 92, EdgeType.HttpRequest, 17),
                    new CognitiveContextRelation(17, 93, EdgeType.Import, 17)
                ]),
            []);
        _repository.Setup(repository => repository.GetCognitiveContext(query, ct))
            .ReturnsAsync(Result.Ok(facts));

        var handler = new GetCognitiveContextQueryHandler(_repository.Object);

        var result = await handler.Handle(query, ct);

        result.IsSuccess.Should().BeTrue();
        result.Value.Scope.Should().Be("neighborhood");
        result.Value.Reach.Should().Be(new CognitiveContextReach(1, 1));
        result.Value.Contracts!.Items.Should().ContainSingle().Which.Reason.Should().Be("inspect_contract");

        var lead = result.Value.StateReferences!.Items.Should().ContainSingle().Which;
        lead.PathFromAnchor.Should().Equal(42, 10, 17);
        lead.EdgeKind.Should().Be(EdgeType.FieldAccess);
        lead.Reason.Should().Be("inspect_field_or_property");

        result.Value.Boundaries!.Items.Select(static item => item.Reason)
            .Should()
            .Equal("inspect_outbound_http", "inspect_package_import");
    }

    [Fact]
    public async Task WhenFocusIsNotObserved_ThenReturnsNoneScopeWithoutNeighborhoodReach()
    {
        var ct = TestContext.Current.CancellationToken;
        var query = new GetCognitiveContextQuery(42, TraceDirection.Callee, FocusNodeId: 99);
        var facts = new CognitiveContextFacts(
            "fixture",
            "depth_limit",
            500,
            new Dictionary<int, CognitiveContextHop>
            {
                [42] = new(0, null),
                [10] = new(1, 42)
            },
            null,
            null,
            null,
            null,
            []);
        _repository.Setup(repository => repository.GetCognitiveContext(query, ct))
            .ReturnsAsync(Result.Ok(facts));

        var handler = new GetCognitiveContextQueryHandler(_repository.Object);

        var result = await handler.Handle(query, ct);

        result.IsSuccess.Should().BeTrue();
        result.Value.Scope.Should().Be("none");
        result.Value.Reach.Should().BeNull();
        result.Value.Contracts.Should().BeNull();
        result.Value.Focus.Should().BeEquivalentTo(new CognitiveContextFocus(99, "not_observed", []));
    }

    [Fact]
    public async Task WhenRepositoryFails_ThenPropagatesErrors()
    {
        var ct = TestContext.Current.CancellationToken;
        var query = new GetCognitiveContextQuery(42);
        var error = new ServiceError(ServiceErrorCode.NotFound, "Missing node.");
        _repository.Setup(repository => repository.GetCognitiveContext(query, ct))
            .ReturnsAsync(Result.Fail<CognitiveContextFacts>(error));

        var handler = new GetCognitiveContextQueryHandler(_repository.Object);

        var result = await handler.Handle(query, ct);

        result.IsFailed.Should().BeTrue();
        result.Errors.Should().ContainSingle().Which.Should().BeSameAs(error);
    }
}
