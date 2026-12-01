using AwesomeAssertions;
using FluentResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using SharpSense.Application.Memory.Abstractions;
using SharpSense.Application.Memory.AttachMemory;
using SharpSense.Application.Memory.AttachMemory.Models;
using SharpSense.Application.Shared.Abstractions;
using SharpSense.Domain.KnowledgeGraph.Enums;
using SharpSense.Domain.KnowledgeGraph.Nodes;
using Spectre.Console.Testing;
using System.Globalization;
using System.Text.Json;

namespace SharpSense.IntegrationTests;

public sealed partial class CliCommandTests
{
    [Fact]
    public async Task WhenAnotherWriterAttachesBeforeCommandReturns_ThenPrintsItsOwnSavedMemory()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await CliCommandTestDatabase.Create(ct);
        using var console = new TestConsole();
        MemoryNode? saved = null;
        MemoryNode? other = null;
        var app = CreateCommandApp(
            console,
            database,
            configureServices: services =>
                services.AddScoped<ICommandHandler<AttachMemoryCommand, Result<MemoryNode>>>(provider =>
                {
                    var store = provider.GetRequiredService<IMemoryRepository>();
                    var handler = new Mock<ICommandHandler<AttachMemoryCommand, Result<MemoryNode>>>();
                    handler.Setup(candidate => candidate.Handle(
                            It.IsAny<AttachMemoryCommand>(),
                            It.IsAny<CancellationToken>()))
                        .Returns(async (AttachMemoryCommand command, CancellationToken token) =>
                        {
                            var result = await new AttachMemoryCommandHandler(store).Handle(command, token);
                            result.IsSuccess.Should().BeTrue();
                            saved = result.Value;
                            var competing = await store.AttachMemory(
                                command.NodeId,
                                "Another writer's note",
                                [],
                                MemoryIntent.Warning,
                                token);
                            competing.IsSuccess.Should().BeTrue();
                            other = competing.Value;

                            return result;
                        });

                    return handler.Object;
                }));

        var exitCode = await app.RunAsync(
            [
                "memory",
                "add",
                "--node-id",
                CliCommandTestDatabase.SeedNodeId.ToString(CultureInfo.InvariantCulture),
                "--content",
                "My note",
                "--repo-root",
                RepositoryRoot
            ],
            ct);

        exitCode.Should().Be(0, console.Output);
        saved.Should().NotBeNull();
        other.Should().NotBeNull();
        console.Output.Should().Contain($"memory_id: {saved.Id}");
        console.Output.Should().Contain("My note");
        console.Output.Should().NotContain(other.Id.ToString());
        console.Output.Should().NotContain(other.Content);
    }

    [Theory]
    [InlineData("add", "--intent")]
    [InlineData("list", "--intent-filter")]
    public async Task WhenMemoryIntentIsUndefined_ThenRejectsCommandWithoutPersisting(string action, string option)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await CliCommandTestDatabase.Create(ct);
        using var console = new TestConsole();
        var app = CreateCommandApp(console, database);

        var exitCode = await app.RunAsync(
            [
                "memory",
                action,
                "--node-id",
                CliCommandTestDatabase.SeedNodeId.ToString(CultureInfo.InvariantCulture),
                "--content",
                "Keep the intended classification",
                option,
                "99",
                "--repo-root",
                RepositoryRoot
            ],
            ct);

        exitCode.Should().NotBe(0);
        console.Output.Should().Contain(option);
        console.Output.Should().Contain("must be one of:");
        await using var verification = await database.GetDbContext(ct);
        (await verification.MemoryNodes.CountAsync(ct)).Should().Be(0);
    }

    [Fact]
    public async Task WhenMemoryAddRuns_ThenItAttachesAndReturnsTheNewMemory()
    {
        await using var database = await CliCommandTestDatabase.Create(TestContext.Current.CancellationToken);
        using var console = new TestConsole();
        var app = CreateCommandApp(console, database);
        var ct = TestContext.Current.CancellationToken;

        var exitCode = await app.RunAsync(
            [
                "memory",
                "add",
                "--node-id",
                CliCommandTestDatabase.SeedNodeId.ToString(CultureInfo.InvariantCulture),
                "--content",
                "Always greet politely",
                "--tag",
                "convention",
                "--repo-root",
                RepositoryRoot
            ],
            ct);

        var actualOutput = console.Output;
        exitCode.Should().Be(0, "actual output was: <" + actualOutput + ">");
        actualOutput.Should().Contain("added_memory: true");
        actualOutput.Should().Contain("memory_id: ");
        actualOutput.Should().Contain("content: \"Always greet politely\"");

        await using var verification = await database.GetDbContext(ct);
        var persistedMemory = await verification.MemoryNodes.SingleAsync(ct);

        actualOutput.Should().Contain($"memory_id: {persistedMemory.Id}");
        persistedMemory.TargetCodeNodeId.Should().Be(CliCommandTestDatabase.SeedNodeId);
        persistedMemory.Content.Should().Be("Always greet politely");
        persistedMemory.Intent.Should().Be(nameof(MemoryIntent.Convention));
        JsonSerializer.Deserialize<string[]>(persistedMemory.TagsJson).Should().Equal("convention");
    }

    [Fact]
    public async Task WhenMemoryListRuns_ThenItPrintsAttachedMemories()
    {
        await using var database = await CliCommandTestDatabase.Create(TestContext.Current.CancellationToken);
        using var seedConsole = new TestConsole();
        var seedApp = CreateCommandApp(seedConsole, database);
        var ct = TestContext.Current.CancellationToken;

        var addExit = await seedApp.RunAsync(
            [
                "memory",
                "add",
                "--node-id",
                CliCommandTestDatabase.SeedNodeId.ToString(CultureInfo.InvariantCulture),
                "--content",
                "Always greet politely",
                "--repo-root",
                RepositoryRoot
            ],
            ct);
        addExit.Should().Be(0);

        using var listConsole = new TestConsole();
        var listApp = CreateCommandApp(listConsole, database);

        var exitCode = await listApp.RunAsync(
            [
                "memory",
                "list",
                "--node-id",
                CliCommandTestDatabase.SeedNodeId.ToString(CultureInfo.InvariantCulture),
                "--repo-root",
                RepositoryRoot
            ],
            ct);

        exitCode.Should().Be(0);
        listConsole.Output.Should().Contain("count: 1");
        listConsole.Output.Should().Contain("content: \"Always greet politely\"");
    }

    [Fact]
    public async Task WhenMemoryRemoveRuns_ThenItDeletesTheMemory()
    {
        await using var database = await CliCommandTestDatabase.Create(TestContext.Current.CancellationToken);
        using var seedConsole = new TestConsole();
        var seedApp = CreateCommandApp(seedConsole, database);
        var ct = TestContext.Current.CancellationToken;

        var addExit = await seedApp.RunAsync(
            [
                "memory",
                "add",
                "--node-id",
                CliCommandTestDatabase.SeedNodeId.ToString(CultureInfo.InvariantCulture),
                "--content",
                "Always greet politely",
                "--repo-root",
                RepositoryRoot
            ],
            ct);
        addExit.Should().Be(0);
        var memoryId = await GetSingleMemoryId(database, ct);

        using var removeConsole = new TestConsole();
        var removeApp = CreateCommandApp(removeConsole, database);

        var exitCode = await removeApp.RunAsync(
            ["memory", "remove", "--memory-id", memoryId.ToString(), "--repo-root", RepositoryRoot],
            ct);

        exitCode.Should().Be(0);
        removeConsole.Output.Should().Contain($"removed_memory: {memoryId}");

        await using var verification = await database.GetDbContext(ct);
        var memoryCount = await verification.MemoryNodes.CountAsync(ct);
        memoryCount.Should().Be(0, "the memory must be removed by the CLI command");
    }

    [Fact]
    public async Task WhenMemoryRemoveRunsWithUnknownId_ThenItReturnsExitCodeOne()
    {
        await using var database = await CliCommandTestDatabase.Create(TestContext.Current.CancellationToken);
        using var console = new TestConsole();
        var app = CreateCommandApp(console, database);
        var unknownId = Guid.NewGuid();

        var exitCode = await app.RunAsync(
            ["memory", "remove", "--memory-id", unknownId.ToString(), "--repo-root", RepositoryRoot],
            TestContext.Current.CancellationToken);

        exitCode.Should().Be(1);
        console.Output.Should().Contain("remove failed:");
        console.Output.Should().Contain($"No persisted memory exists for id {unknownId}.");
    }

    [Fact]
    public async Task WhenMemoryGetRuns_ThenItPrintsFullMemoryContent()
    {
        await using var database = await CliCommandTestDatabase.Create(TestContext.Current.CancellationToken);
        using var seedConsole = new TestConsole();
        var seedApp = CreateCommandApp(seedConsole, database);
        var ct = TestContext.Current.CancellationToken;

        var addExit = await seedApp.RunAsync(
            [
                "memory",
                "add",
                "--node-id",
                CliCommandTestDatabase.SeedNodeId.ToString(CultureInfo.InvariantCulture),
                "--content",
                "Always greet politely",
                "--tag",
                "convention",
                "--repo-root",
                RepositoryRoot
            ],
            ct);
        addExit.Should().Be(0);
        var memoryId = await GetSingleMemoryId(database, ct);

        using var getConsole = new TestConsole();
        var getApp = CreateCommandApp(getConsole, database);

        var exitCode = await getApp.RunAsync(
            ["memory", "get", "--memory-id", memoryId.ToString(), "--repo-root", RepositoryRoot],
            ct);

        exitCode.Should().Be(0);
        getConsole.Output.Should().Contain("memory:");
        getConsole.Output.Should().Contain($"id: {memoryId}");
        getConsole.Output.Should().Contain("Always greet politely");
        getConsole.Output.Should().Contain("tags: [convention]");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenContextRunsWithIncludeMemories_ThenItPrintsOnlyMemoryMetadata(bool useToon)
    {
        await using var database = await CliCommandTestDatabase.Create(TestContext.Current.CancellationToken);
        using var seedConsole = new TestConsole();
        var seedApp = CreateCommandApp(seedConsole, database);
        var ct = TestContext.Current.CancellationToken;

        var addExitCode = await seedApp.RunAsync(
            [
                "memory",
                "add",
                "--node-id",
                CliCommandTestDatabase.SeedNodeId.ToString(CultureInfo.InvariantCulture),
                "--content",
                "Always greet politely",
                "--tag",
                "convention",
                "--repo-root",
                RepositoryRoot
            ],
            ct);
        addExitCode.Should().Be(0);
        var memoryId = await GetSingleMemoryId(database, ct);

        using var contextConsole = new TestConsole();
        var contextApp = CreateCommandApp(contextConsole, database);
        var outputOptions = useToon ? new[] { "--toon" } : [];

        var exitCode = await contextApp.RunAsync(
            [
                "context",
                "--node-id",
                CliCommandTestDatabase.SeedNodeId.ToString(CultureInfo.InvariantCulture),
                "--include-memories",
                "--repo-root",
                RepositoryRoot,
                .. outputOptions
            ],
            ct);

        exitCode.Should().Be(0);
        contextConsole.Output.Should().NotContain("Always greet politely");
        if (useToon)
        {
            contextConsole.Output.Should().Contain("memories: 1 (");
            contextConsole.Output.Should().Contain("semantic_context:");
            contextConsole.Output.Should().Contain($"id={memoryId}");
            contextConsole.Output.Should().Contain("stale=false");
        }
        else
        {
            using var json = JsonDocument.Parse(contextConsole.Output);
            var memory = json.RootElement.GetProperty("memories")
                .EnumerateArray()
                .Should()
                .ContainSingle()
                .Which;
            memory.GetProperty("id")
                .GetGuid()
                .Should()
                .Be(memoryId);
            memory.GetProperty("intent")
                .GetString()
                .Should()
                .Be("Convention");
            memory.GetProperty("isStale")
                .GetBoolean()
                .Should()
                .BeFalse();
            memory.GetProperty("tags")
                .EnumerateArray()
                .Select(tag => tag.GetString())
                .Should()
                .Equal("convention");
            memory.TryGetProperty("content", out _).Should().BeFalse();
        }
    }

    [Fact]
    public async Task WhenMemoryCommandsUseProductionRegistrations_ThenCompleteMemoryLifecycle()
    {
        await using var database = await CliCommandTestDatabase.Create(TestContext.Current.CancellationToken);
        var ct = TestContext.Current.CancellationToken;

        async Task<string> Run(params string[] arguments)
        {
            using var console = new TestConsole();
            var app = CreateCommandApp(console, database, useRealEmbeddings: true);
            var exitCode = await app.RunAsync([.. arguments, "--repo-root", RepositoryRoot], ct);

            exitCode.Should().Be(0, console.Output);

            return console.Output;
        }

        var nodeId = CliCommandTestDatabase.SeedNodeId.ToString(CultureInfo.InvariantCulture);
        await Run(
            "memory",
            "add",
            "--node-id",
            nodeId,
            "--content",
            "Production composition keeps memories available.");
        var memoryId = await GetSingleMemoryId(database, ct);

        (await Run("memory", "list", "--node-id", nodeId)).Should().Contain(memoryId.ToString());
        (await Run(
                "memory",
                "get",
                "--memory-id",
                memoryId.ToString())).Should()
            .Contain("Production composition keeps memories available.");
        (await Run("context", "--node-id", nodeId, "--include-memories")).Should().Contain(memoryId.ToString());
        (await Run("trace", nodeId, "--include-memories", "--toon")).Should().Contain(memoryId.ToString());
        await Run("memory", "remove", "--memory-id", memoryId.ToString());

        await using var context = await database.GetDbContext(ct);
        (await context.MemoryNodes.CountAsync(ct)).Should().Be(0);
    }

    [Theory]
    [InlineData("caller", false)]
    [InlineData("callee", false)]
    [InlineData("caller", true)]
    [InlineData("callee", true)]
    public async Task WhenTraceIncludesMemories_ThenReturnsMetadataInEitherFormat(string direction, bool useToon)
    {
        await using var database = await CliCommandTestDatabase.Create(TestContext.Current.CancellationToken);
        using var seedConsole = new TestConsole();
        var seedApp = CreateCommandApp(seedConsole, database);
        var ct = TestContext.Current.CancellationToken;
        var nodeId = CliCommandTestDatabase.SeedNodeId.ToString(CultureInfo.InvariantCulture);
        var addExitCode = await seedApp.RunAsync(
            [
                "memory",
                "add",
                "--node-id",
                nodeId,
                "--content",
                "Private note content",
                "--tag",
                "review",
                "--repo-root",
                RepositoryRoot
            ],
            ct);
        addExitCode.Should().Be(0, seedConsole.Output);
        var memoryId = await GetSingleMemoryId(database, ct);
        using var console = new TestConsole();
        var app = CreateCommandApp(console, database);
        string[] format = useToon ? ["--toon"] : [];

        var exitCode = await app.RunAsync(
            ["trace", nodeId, "--direction", direction, "--include-memories", "--repo-root", RepositoryRoot, .. format],
            ct);

        exitCode.Should().Be(0, console.Output);
        console.Output.Should().Contain(memoryId.ToString());
        console.Output.Should().NotContain("Private note content");
        if (!useToon)
        {
            using var json = JsonDocument.Parse(console.Output);
            json.RootElement.GetProperty("rootNode")
                .GetProperty("id")
                .GetInt32()
                .Should()
                .Be(CliCommandTestDatabase.SeedNodeId);
            json.RootElement.GetProperty("nodes")
                .EnumerateArray()
                .Select(node => node.GetProperty("id").GetInt32())
                .Should()
                .Equal(
                    direction == "caller" ? CliCommandTestDatabase.CallerNodeId : CliCommandTestDatabase.CalleeNodeId);
            var memory = json.RootElement.GetProperty("memoriesByNodeId")
                .GetProperty(nodeId)
                .EnumerateArray()
                .Should()
                .ContainSingle()
                .Which;
            memory.GetProperty("id")
                .GetGuid()
                .Should()
                .Be(memoryId);
            memory.GetProperty("intent")
                .GetString()
                .Should()
                .Be("Convention");
            memory.GetProperty("isStale")
                .GetBoolean()
                .Should()
                .BeFalse();
            memory.GetProperty("tags")
                .EnumerateArray()
                .Select(tag => tag.GetString())
                .Should()
                .Equal("review");
        }
    }

    [Fact]
    public async Task WhenMemoryListRunsWithoutNodeId_ThenListsWorkspaceMemoriesWithTrailingNewline()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await CliCommandTestDatabase.Create(ct);

        using var addConsole = new TestConsole();
        var addExit = await CreateCommandApp(addConsole, database)
            .RunAsync(
                [
                    "memory",
                    "add",
                    "--node-id",
                    CliCommandTestDatabase.SeedNodeId.ToString(CultureInfo.InvariantCulture),
                    "--content",
                    "Keep rendering deterministic.",
                    "--intent",
                    "Invariant",
                    "--tag",
                    "rendering",
                    "--repo-root",
                    RepositoryRoot
                ],
                ct);
        addExit.Should().Be(0);

        using var listConsole = new TestConsole();
        var listExit = await CreateCommandApp(listConsole, database)
            .RunAsync(
                [
                    "memory",
                    "list",
                    "--intent-filter",
                    "Invariant",
                    "--tag",
                    "rendering",
                    "--query",
                    "deterministic",
                    "--repo-root",
                    RepositoryRoot
                ],
                ct);

        listExit.Should().Be(0);
        listConsole.Output.Should().EndWith(Environment.NewLine);
        listConsole.Output.Should().Contain("memories: 1 of 1 (stale: 0, has_more: false)");
        listConsole.Output.Should().Contain("Keep rendering deterministic.");
    }

    [Fact]
    public async Task WhenContextRunsWithSectionFilter_ThenOutputsOnlyRequestedSectionAndOmissions()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await CliCommandTestDatabase.Create(ct);
        using var console = new TestConsole();
        var app = CreateCommandApp(console, database);

        var exitCode = await app.RunAsync(
            [
                "context",
                "--node-id",
                CliCommandTestDatabase.SeedNodeId.ToString(CultureInfo.InvariantCulture),
                "--section",
                "Callers",
                "--limit",
                "5",
                "--toon",
                "--repo-root",
                RepositoryRoot
            ],
            ct);

        exitCode.Should().Be(0);
        console.Output.Should().Contain("incoming:");
        console.Output.Should().Contain("callers: [HttpEndpoint.Handle");
        console.Output.Should().NotContain("outgoing:");
        console.Output.Should().NotContain("structural:");
        console.Output.Should().Contain("omitted_sections: [Implementers, Callees, Inherits, Parents, Children]");
    }
}
