using AwesomeAssertions;
using FluentResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using SharpSense.Application.CommandExecution.Abstractions;
using SharpSense.Application.CommandExecution.ExecuteProcess.Models;
using SharpSense.Application.CommandExecution.Models;
using SharpSense.Application.Shared.Abstractions;
using Spectre.Console;
using Spectre.Console.Testing;
using System.Globalization;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;

namespace SharpSense.IntegrationTests;

public sealed partial class CliCommandTests
{
    private const string RepositoryRoot = "/repo";

    [Fact]
    public async Task WhenExecutingCommandIsCancelled_ThenReturnsCancellationExitCode()
    {
        await using var database = await CliCommandTestDatabase.Create(TestContext.Current.CancellationToken);
        using var console = new TestConsole();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var handler =
            new Mock<ICommandHandler<ExecuteProcessCommand, Result<CommandExecutionResult>>>(MockBehavior.Strict);
        handler
            .Setup(candidate => candidate.Handle(It.IsAny<ExecuteProcessCommand>(), It.IsAny<CancellationToken>()))
            .Returns(async (ExecuteProcessCommand _, CancellationToken ct) =>
            {
                await cancellation.CancelAsync();

                return await Task.FromCanceled<Result<CommandExecutionResult>>(ct);
            });
        var app = CreateCommandApp(
            console,
            database,
            configureServices: services => services.AddSingleton(handler.Object));

        var exitCode = await app.RunAsync(
            ["execute", "long-running-command", "--repo-root", RepositoryRoot],
            cancellation.Token);

        exitCode.Should().Be(130);
        console.Output.Should().BeEmpty();
        handler.Verify(
            candidate => candidate.Handle(
                It.IsAny<ExecuteProcessCommand>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Theory]
    [InlineData("*")]
    [InlineData("MessageProvider(*")]
    public async Task WhenSearchContainsPunctuation_ThenReturnsJsonResults(string expression)
    {
        await using var database = await CliCommandTestDatabase.Create(TestContext.Current.CancellationToken);
        using var console = new TestConsole();
        var app = CreateCommandApp(console, database);

        var exitCode = await app.RunAsync(
            ["search", expression, "--repo-root", RepositoryRoot],
            TestContext.Current.CancellationToken);

        exitCode.Should().Be(0);
        using var results = JsonDocument.Parse(console.Output);
        results.RootElement.ValueKind.Should().Be(JsonValueKind.Array);
        if (expression == "*")
        {
            results.RootElement.GetArrayLength().Should().Be(0);
        }
        else
        {
            results.RootElement.EnumerateArray()
                .Select(hit => hit.GetProperty("id").GetInt32())
                .Should()
                .Contain(CliCommandTestDatabase.CalleeNodeId);
        }
    }

    [Fact]
    public async Task WhenTraceCallerDirectionRuns_ThenOutputsUpstreamNodesAsJson()
    {
        await using var database = await CliCommandTestDatabase.Create(TestContext.Current.CancellationToken);
        using var console = new TestConsole();
        var app = CreateCommandApp(console, database);

        var exitCode = await app.RunAsync(
            [
                "trace",
                CliCommandTestDatabase.SeedNodeId.ToString(CultureInfo.InvariantCulture),
                "--direction",
                "caller",
                "--repo-root",
                RepositoryRoot
            ],
            TestContext.Current.CancellationToken);

        exitCode.Should().Be(0);

        using var jsonDocument = JsonDocument.Parse(console.Output);
        var nodes = jsonDocument.RootElement;
        nodes.ValueKind.Should().Be(JsonValueKind.Array);
        nodes.GetArrayLength().Should().Be(1);

        var node = nodes[0];
        node.GetProperty("id")
            .GetInt32()
            .Should()
            .Be(CliCommandTestDatabase.CallerNodeId);
        node.GetProperty("canonicalId")
            .GetString()
            .Should()
            .Be(CliCommandTestDatabase.CallerCanonicalId);
        node.GetProperty("fullyQualifiedName")
            .GetString()
            .Should()
            .Be("Fixture.App.HttpEndpoint.Handle()");
        node.GetProperty("displayName")
            .GetString()
            .Should()
            .Be("HttpEndpoint.Handle()");
        node.GetProperty("startLine")
            .GetInt32()
            .Should()
            .Be(5);
        node.GetProperty("endLine")
            .GetInt32()
            .Should()
            .Be(12);
    }

    [Fact]
    public async Task WhenTraceCalleeDirectionRunsWithToon_ThenOutputsDownstreamNodesInToonFormat()
    {
        await using var database = await CliCommandTestDatabase.Create(TestContext.Current.CancellationToken);
        using var console = new TestConsole();
        var app = CreateCommandApp(console, database);

        var exitCode = await app.RunAsync(
            [
                "trace",
                CliCommandTestDatabase.SeedNodeId.ToString(CultureInfo.InvariantCulture),
                "--direction",
                "callee",
                "--toon",
                "--repo-root",
                RepositoryRoot
            ],
            TestContext.Current.CancellationToken);

        exitCode.Should().Be(0);
        console.Output.Should()
            .Be(
                $"- [M] `{CliCommandTestDatabase.SeedNodeId}` MessageConsumer.Render @ src/Fixture.App/MessageConsumer.cs:L20-28" +
                Environment.NewLine +
                $"  -> [M] `{CliCommandTestDatabase.CalleeNodeId}` MessageProvider.GetMessage @ src/Fixture.App/MessageProvider.cs:L7-11");
    }

    [Fact]
    public async Task WhenTraceRunsWithoutDirection_ThenItUsesCalleeTraversalByDefault()
    {
        await using var database = await CliCommandTestDatabase.Create(TestContext.Current.CancellationToken);
        using var console = new TestConsole();
        var app = CreateCommandApp(console, database);

        var exitCode = await app.RunAsync(
            [
                "trace",
                CliCommandTestDatabase.SeedNodeId.ToString(CultureInfo.InvariantCulture),
                "--toon",
                "--repo-root",
                RepositoryRoot
            ],
            TestContext.Current.CancellationToken);

        exitCode.Should().Be(0);
        console.Output.Should()
            .Be(
                $"- [M] `{CliCommandTestDatabase.SeedNodeId}` MessageConsumer.Render @ src/Fixture.App/MessageConsumer.cs:L20-28" +
                Environment.NewLine +
                $"  -> [M] `{CliCommandTestDatabase.CalleeNodeId}` MessageProvider.GetMessage @ src/Fixture.App/MessageProvider.cs:L7-11");
    }

    [Fact]
    public async Task WhenTraceCallerDirectionRunsWithToon_ThenOutputsUpstreamChainToTarget()
    {
        await using var database = await CliCommandTestDatabase.Create(TestContext.Current.CancellationToken);
        using var console = new TestConsole();
        var app = CreateCommandApp(console, database);

        var exitCode = await app.RunAsync(
            [
                "trace",
                CliCommandTestDatabase.SeedNodeId.ToString(CultureInfo.InvariantCulture),
                "--direction",
                "caller",
                "--toon",
                "--repo-root",
                RepositoryRoot
            ],
            TestContext.Current.CancellationToken);

        exitCode.Should().Be(0);
        console.Output.Should()
            .Be(
                $"- [M] `{CliCommandTestDatabase.CallerNodeId}` HttpEndpoint.Handle @ src/Fixture.App/HttpEndpoint.cs:L5-12" +
                Environment.NewLine +
                $"  -> [M] `{CliCommandTestDatabase.SeedNodeId}` MessageConsumer.Render @ src/Fixture.App/MessageConsumer.cs:L20-28");
    }

    [Fact]
    public async Task WhenSearchRunsWithToon_ThenOutputsMatchingNodesInHierarchicalToonFormat()
    {
        await using var database = await CliCommandTestDatabase.Create(TestContext.Current.CancellationToken);
        using var console = new TestConsole();
        var app = CreateCommandApp(console, database);

        var exitCode = await app.RunAsync(
            ["search", "MessageProvider", "--toon", "--repo-root", RepositoryRoot],
            TestContext.Current.CancellationToken);

        exitCode.Should().Be(0);
        console.Output.Should()
            .Be(
                "src/Fixture.App/:" +
                Environment.NewLine +
                "  MessageProvider.cs:" +
                Environment.NewLine +
                $"    - [M] `{CliCommandTestDatabase.CalleeNodeId}` MessageProvider.GetMessage L7-11");
    }

    [Fact]
    public async Task WhenSearchRunsWithToonForDocumentNode_ThenOutputsDocumentNodesInHierarchicalToonFormat()
    {
        await using var database = await CliCommandTestDatabase.Create(TestContext.Current.CancellationToken);
        using var console = new TestConsole();
        var app = CreateCommandApp(console, database);

        var exitCode = await app.RunAsync(
            ["search", "Getting Started", "--toon", "--repo-root", RepositoryRoot],
            TestContext.Current.CancellationToken);

        exitCode.Should().Be(0);
        console.Output.Should()
            .Be(
                "docs/:" +
                Environment.NewLine +
                "  Guide.md:" +
                Environment.NewLine +
                $"    - [D] `{CliCommandTestDatabase.DocumentNodeId}` Guide#getting-started L1-3");
    }

    [Fact]
    public async Task WhenContextNodeIsMissing_ThenItWritesToStderrAndReturnsANonzeroExitCode()
    {
        await using var database = await CliCommandTestDatabase.Create(TestContext.Current.CancellationToken);
        using var console = new TestConsole();
        using var errors = new StringWriter();
        var previousConsole = AnsiConsole.Console;
        var previousError = Console.Error;

        try
        {
            AnsiConsole.Console = console;
            Console.SetError(errors);
            var app = CreateCommandApp(null, database);

            var exitCode = await app.RunAsync(
                ["context", "--node-id", "999999", "--include-memories", "--repo-root", RepositoryRoot],
                TestContext.Current.CancellationToken);

            exitCode.Should().Be(1);
            console.Output.Should().BeEmpty();
            errors.ToString().Should().Be($"Error: No persisted node exists for id 999999.{Environment.NewLine}");
        }
        finally
        {
            AnsiConsole.Console = previousConsole;
            Console.SetError(previousError);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenContextRunsWithoutToon_ThenItOutputsNodeRelationshipsAsJson(bool includeMemories)
    {
        await using var database = await CliCommandTestDatabase.Create(TestContext.Current.CancellationToken);
        using var console = new TestConsole();
        var app = CreateCommandApp(console, database);
        var memoryOptions = includeMemories ? new[] { "--include-memories" } : [];

        var exitCode = await app.RunAsync(
            [
                "context",
                "--node-id",
                CliCommandTestDatabase.SeedNodeId.ToString(CultureInfo.InvariantCulture),
                "--repo-root",
                RepositoryRoot,
                .. memoryOptions
            ],
            TestContext.Current.CancellationToken);

        exitCode.Should().Be(0);
        using var json = JsonDocument.Parse(console.Output);
        var context = json.RootElement;
        var target = context.GetProperty("targetNode");
        target.GetProperty("id")
            .GetInt32()
            .Should()
            .Be(CliCommandTestDatabase.SeedNodeId);
        target.GetProperty("name")
            .GetString()
            .Should()
            .Be("MessageConsumer.Render()");
        target.GetProperty("kind")
            .GetString()
            .Should()
            .Be("Method");
        var caller = context.GetProperty("callers")
            .EnumerateArray()
            .Should()
            .ContainSingle()
            .Which;
        caller.GetProperty("id")
            .GetInt32()
            .Should()
            .Be(CliCommandTestDatabase.CallerNodeId);
        var callee = context.GetProperty("callees")
            .EnumerateArray()
            .Should()
            .ContainSingle()
            .Which;
        callee.GetProperty("id")
            .GetInt32()
            .Should()
            .Be(CliCommandTestDatabase.CalleeNodeId);
        foreach (var relationship in new[] { "implementers", "inherits", "parents", "children" })
        {
            context.GetProperty(relationship)
                .EnumerateArray()
                .Should()
                .BeEmpty();
        }

        context.TryGetProperty("memories", out var memories).Should().Be(includeMemories);
        if (includeMemories)
        {
            memories.EnumerateArray().Should().BeEmpty();
        }
    }

    [Fact]
    public async Task WhenContextRunsForMethodNode_ThenItOutputsImmediateCallersAndCalleesAsToon()
    {
        await using var database = await CliCommandTestDatabase.Create(TestContext.Current.CancellationToken);
        using var console = new TestConsole();
        var app = CreateCommandApp(console, database);

        var exitCode = await app.RunAsync(
            [
                "context",
                "--node-id",
                CliCommandTestDatabase.SeedNodeId.ToString(CultureInfo.InvariantCulture),
                "--repo-root",
                RepositoryRoot,
                "--toon"
            ],
            TestContext.Current.CancellationToken);

        exitCode.Should().Be(0);
        console.Output.Should()
            .Be(
                "node:" +
                Environment.NewLine +
                $"  id: {CliCommandTestDatabase.SeedNodeId}" +
                Environment.NewLine +
                "  name: MessageConsumer.Render()" +
                Environment.NewLine +
                "  kind: M" +
                Environment.NewLine +
                "  file: src/Fixture.App/MessageConsumer.cs:20-28" +
                Environment.NewLine +
                Environment.NewLine +
                "incoming:" +
                Environment.NewLine +
                $"  callers: [HttpEndpoint.Handle (Id:{CliCommandTestDatabase.CallerNodeId} @ src/Fixture.App/HttpEndpoint.cs:5)]" +
                Environment.NewLine +
                "  implementers: []" +
                Environment.NewLine +
                Environment.NewLine +
                "outgoing:" +
                Environment.NewLine +
                $"  callees: [MessageProvider.GetMessage (Id:{CliCommandTestDatabase.CalleeNodeId} @ src/Fixture.App/MessageProvider.cs:7)]" +
                Environment.NewLine +
                "  inherits: []" +
                Environment.NewLine +
                Environment.NewLine +
                "structural:" +
                Environment.NewLine +
                "  parents: []" +
                Environment.NewLine +
                "  children: []");
    }

    [Fact]
    public async Task WhenContextRunsForInterfaceNode_ThenItOutputsIncomingImplementersAsToon()
    {
        await using var database = await CliCommandTestDatabase.Create(TestContext.Current.CancellationToken);
        using var console = new TestConsole();
        var app = CreateCommandApp(console, database);

        var exitCode = await app.RunAsync(
            [
                "context",
                "--node-id",
                CliCommandTestDatabase.InterfaceNodeId.ToString(CultureInfo.InvariantCulture),
                "--repo-root",
                RepositoryRoot,
                "--toon"
            ],
            TestContext.Current.CancellationToken);

        exitCode.Should().Be(0);
        console.Output.Should()
            .Be(
                "node:" +
                Environment.NewLine +
                $"  id: {CliCommandTestDatabase.InterfaceNodeId}" +
                Environment.NewLine +
                "  name: IMessageRenderer" +
                Environment.NewLine +
                "  kind: I" +
                Environment.NewLine +
                "  file: src/Fixture.App/IMessageRenderer.cs:3-8" +
                Environment.NewLine +
                Environment.NewLine +
                "incoming:" +
                Environment.NewLine +
                "  callers: []" +
                Environment.NewLine +
                $"  implementers: [HtmlRenderer (Id:{CliCommandTestDatabase.HtmlRendererNodeId} @ src/Fixture.App/HtmlRenderer.cs:3), TerminalRenderer (Id:{CliCommandTestDatabase.TerminalRendererNodeId} @ src/Fixture.App/TerminalRenderer.cs:3)]" +
                Environment.NewLine +
                Environment.NewLine +
                "outgoing:" +
                Environment.NewLine +
                "  callees: []" +
                Environment.NewLine +
                "  inherits: []" +
                Environment.NewLine +
                Environment.NewLine +
                "structural:" +
                Environment.NewLine +
                "  parents: []" +
                Environment.NewLine +
                "  children: []");
    }

    [Fact]
    public async Task WhenContextRunsForDerivedClassNode_ThenItOutputsOutgoingInheritanceAsToon()
    {
        await using var database = await CliCommandTestDatabase.Create(TestContext.Current.CancellationToken);
        using var console = new TestConsole();
        var app = CreateCommandApp(console, database);

        var exitCode = await app.RunAsync(
            [
                "context",
                "--node-id",
                CliCommandTestDatabase.DerivedClassNodeId.ToString(CultureInfo.InvariantCulture),
                "--repo-root",
                RepositoryRoot,
                "--toon"
            ],
            TestContext.Current.CancellationToken);

        exitCode.Should().Be(0);
        console.Output.Should()
            .Be(
                "node:" +
                Environment.NewLine +
                $"  id: {CliCommandTestDatabase.DerivedClassNodeId}" +
                Environment.NewLine +
                "  name: FancyRenderer" +
                Environment.NewLine +
                "  kind: C" +
                Environment.NewLine +
                "  file: src/Fixture.App/FancyRenderer.cs:3-18" +
                Environment.NewLine +
                Environment.NewLine +
                "incoming:" +
                Environment.NewLine +
                "  callers: []" +
                Environment.NewLine +
                "  implementers: []" +
                Environment.NewLine +
                Environment.NewLine +
                "outgoing:" +
                Environment.NewLine +
                "  callees: []" +
                Environment.NewLine +
                $"  inherits: [BaseRenderer (Id:{CliCommandTestDatabase.BaseClassNodeId} @ src/Fixture.App/BaseRenderer.cs:3)]" +
                Environment.NewLine +
                Environment.NewLine +
                "structural:" +
                Environment.NewLine +
                "  parents: []" +
                Environment.NewLine +
                "  children: []");
    }

    [Fact]
    public async Task WhenTraceCalleeDirectionRunsForDocumentRoot_ThenOutputsDownstreamDocumentNodesInToonFormat()
    {
        await using var database = await CliCommandTestDatabase.Create(TestContext.Current.CancellationToken);
        using var console = new TestConsole();
        var app = CreateCommandApp(console, database);

        var exitCode = await app.RunAsync(
            [
                "trace",
                CliCommandTestDatabase.DocumentRootNodeId.ToString(CultureInfo.InvariantCulture),
                "--direction",
                "callee",
                "--toon",
                "--repo-root",
                RepositoryRoot
            ],
            TestContext.Current.CancellationToken);

        exitCode.Should().Be(0);
        console.Output.Should()
            .Be(
                $"- [D] `{CliCommandTestDatabase.DocumentRootNodeId}` DocA @ docs/DocA.md:L1" +
                Environment.NewLine +
                $"  -> [D] `{CliCommandTestDatabase.LinkedDocumentRootNodeId}` Reference @ docs/Reference.md:L1");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("/exported-skills")]
    public async Task WhenLegacySkillsCommandRuns_ThenItFailsWithoutWritingFiles(string? destination)
    {
        using var console = new TestConsole();
        var fileSystem = new MockFileSystem(
            new Dictionary<string, MockFileData> { ["/repo/.git/HEAD"] = new("ref: refs/heads/main") },
            RepositoryRoot);
        var app = Cli.Program.CreateCommandApp(
            console,
            services => services.AddSingleton<IFileSystem>(fileSystem),
            enableFileLogging: false);

        var exitCode = await app.RunAsync(
            destination is null ? ["skills"] : ["skills", destination],
            TestContext.Current.CancellationToken);

        exitCode.Should().NotBe(0);
        console.Output.Should().Contain("skills");
        fileSystem.AllFiles.Should().BeEquivalentTo("/repo/.git/HEAD");
        fileSystem.Directory.Exists("/repo/.agents").Should().BeFalse();
        fileSystem.Directory.Exists("/exported-skills").Should().BeFalse();
    }

    [Fact]
    public async Task WhenHelpRuns_ThenItDoesNotAdvertiseLegacySkillsInstallation()
    {
        using var console = new TestConsole();
        var app = Cli.Program.CreateCommandApp(console, enableFileLogging: false);

        var exitCode = await app.RunAsync(
            ["--help"],
            TestContext.Current.CancellationToken);

        exitCode.Should().Be(0);
        console.Output.Should().Contain("workspace");
        console.Output.Should().Contain("ui");
        console.Output.Should().NotContain("skills");
    }

    [Fact]
    public async Task WhenInheritorsRunsForClassNodeWithToon_ThenOutputsDerivedClassesInToonFormat()
    {
        await using var database = await CliCommandTestDatabase.Create(TestContext.Current.CancellationToken);
        using var console = new TestConsole();
        var app = CreateCommandApp(console, database);

        var exitCode = await app.RunAsync(
            [
                "inheritors",
                CliCommandTestDatabase.BaseClassNodeId.ToString(CultureInfo.InvariantCulture),
                "--toon",
                "--repo-root",
                RepositoryRoot
            ],
            TestContext.Current.CancellationToken);

        exitCode.Should().Be(0);
        console.Output.Should()
            .Be(
                $"[C] `{CliCommandTestDatabase.DerivedClassNodeId}` FancyRenderer @ src/Fixture.App/FancyRenderer.cs:3-18");
    }

    [Fact]
    public async Task WhenInheritorsRunsForInterfaceNodeWithToon_ThenOutputsImplementingClassesInToonFormat()
    {
        await using var database = await CliCommandTestDatabase.Create(TestContext.Current.CancellationToken);
        using var console = new TestConsole();
        var app = CreateCommandApp(console, database);

        var exitCode = await app.RunAsync(
            [
                "inheritors",
                CliCommandTestDatabase.InterfaceNodeId.ToString(CultureInfo.InvariantCulture),
                "--toon",
                "--repo-root",
                RepositoryRoot
            ],
            TestContext.Current.CancellationToken);

        exitCode.Should().Be(0);
        console.Output.Should()
            .Be(
                $"[C] `{CliCommandTestDatabase.HtmlRendererNodeId}` HtmlRenderer @ src/Fixture.App/HtmlRenderer.cs:3-16" +
                Environment.NewLine +
                $"[C] `{CliCommandTestDatabase.TerminalRendererNodeId}` TerminalRenderer @ src/Fixture.App/TerminalRenderer.cs:3-15");
    }

    [Fact]
    public async Task WhenExecuteRunsWithToon_ThenItFormatsCondensedCommandOutput()
    {
        await using var database = await CliCommandTestDatabase.Create(TestContext.Current.CancellationToken);
        using var console = new TestConsole();
        var ct = TestContext.Current.CancellationToken;
        CancellationToken executionToken = default;
        var processRunner = new Mock<ICommandProcessRunner>(MockBehavior.Strict);
        var executeLogIndexFactory = new Mock<IExecuteLogIndexFactory>(MockBehavior.Strict);
        var executeLogIndex = new Mock<IExecuteLogIndex>(MockBehavior.Strict);

        executeLogIndexFactory
            .Setup(candidate => candidate.Create(It.Is<CancellationToken>(token => token.CanBeCanceled)))
            .Callback<CancellationToken>(token => executionToken = token)
            .ReturnsAsync(executeLogIndex.Object);
        executeLogIndex
            .Setup(candidate => candidate.AppendLine(
                "Build succeeded in 13.7s",
                It.Is<CancellationToken>(token => token == executionToken)))
            .ReturnsAsync(Result.Ok(1));
        executeLogIndex
            .Setup(candidate => candidate.FindMatches(
                "Build succeeded",
                It.Is<CancellationToken>(token => token == executionToken)))
            .ReturnsAsync(Result.Ok<int[]>([1]));
        executeLogIndex
            .Setup(candidate => candidate.ReadRange(
                new ExecutionLineRange(1, 1),
                It.Is<CancellationToken>(token => token == executionToken)))
            .ReturnsAsync(Result.Ok<ExecutionLogLine[]>([new ExecutionLogLine(1, "Build succeeded in 13.7s")]));
        executeLogIndex
            .Setup(candidate => candidate.DisposeAsync())
            .Returns(ValueTask.CompletedTask);
        processRunner
            .Setup(candidate => candidate.Execute(
                It.Is<CommandProcessRequest>(request =>
                    request.Command == "dotnet build SharpSense.sln" && request.WorkingDirectory == RepositoryRoot),
                It.IsAny<Func<string, CancellationToken, Task>>(),
                It.Is<CancellationToken>(token => token == executionToken)))
            .Returns(async (
                CommandProcessRequest _,
                Func<string, CancellationToken, Task> onOutput,
                CancellationToken innerCt) =>
            {
                await onOutput("Build succeeded in 13.7s", innerCt);

                return Result.Ok(new CommandProcessResult(0, 1));
            });
        var app = CreateCommandApp(
            console,
            database,
            configureServices: services =>
            {
                services.RemoveAll<ICommandProcessRunner>();
                services.RemoveAll<IExecuteLogIndexFactory>();
                services.AddScoped<ICommandProcessRunner>(_ => processRunner.Object);
                services.AddScoped<IExecuteLogIndexFactory>(_ => executeLogIndexFactory.Object);
            });

        var exitCode = await app.RunAsync(
            [
                "execute",
                "dotnet build SharpSense.sln",
                "--query",
                "Build succeeded",
                "--toon",
                "--repo-root",
                RepositoryRoot
            ],
            ct);

        exitCode.Should().Be(0);
        console.Output.Should()
            .Be(
                "command: dotnet build SharpSense.sln" +
                Environment.NewLine +
                "status: success" +
                Environment.NewLine +
                "exit_code: 0" +
                Environment.NewLine +
                "working_directory: /repo" +
                Environment.NewLine +
                "query: Build succeeded" +
                Environment.NewLine +
                "metrics:" +
                Environment.NewLine +
                "  captured_lines: 1" +
                Environment.NewLine +
                "  matched_lines: 1" +
                Environment.NewLine +
                "  block_count: 1" +
                Environment.NewLine +
                "  truncated: false" +
                Environment.NewLine +
                "summary: Returned 1 merged block(s) from 1 matched line(s) across 1 captured line(s)." +
                Environment.NewLine +
                "output:" +
                Environment.NewLine +
                "  - span: 1-1" +
                Environment.NewLine +
                "    text: |" +
                Environment.NewLine +
                "      1| Build succeeded in 13.7s");
    }

    [Fact]
    public async Task WhenExecuteFails_ThenItOutputsErrorJsonAndReturnsExitCodeOne()
    {
        await using var database = await CliCommandTestDatabase.Create(TestContext.Current.CancellationToken);
        using var console = new TestConsole();
        var ct = TestContext.Current.CancellationToken;
        CancellationToken executionToken = default;
        var processRunner = new Mock<ICommandProcessRunner>(MockBehavior.Strict);
        var executeLogIndexFactory = new Mock<IExecuteLogIndexFactory>(MockBehavior.Strict);
        var executeLogIndex = new Mock<IExecuteLogIndex>(MockBehavior.Strict);

        executeLogIndexFactory
            .Setup(candidate => candidate.Create(It.Is<CancellationToken>(token => token.CanBeCanceled)))
            .Callback<CancellationToken>(token => executionToken = token)
            .ReturnsAsync(executeLogIndex.Object);
        executeLogIndex
            .Setup(candidate => candidate.DisposeAsync())
            .Returns(ValueTask.CompletedTask);
        processRunner
            .Setup(candidate => candidate.Execute(
                It.Is<CommandProcessRequest>(request =>
                    request.Command == "missing-command" && request.WorkingDirectory == RepositoryRoot),
                It.IsAny<Func<string, CancellationToken, Task>>(),
                It.Is<CancellationToken>(token => token == executionToken)))
            .ReturnsAsync(Result.Fail<CommandProcessResult>("Failed to start command 'missing-command'."));
        var app = CreateCommandApp(
            console,
            database,
            configureServices: services =>
            {
                services.RemoveAll<ICommandProcessRunner>();
                services.RemoveAll<IExecuteLogIndexFactory>();
                services.AddScoped<ICommandProcessRunner>(_ => processRunner.Object);
                services.AddScoped<IExecuteLogIndexFactory>(_ => executeLogIndexFactory.Object);
            });

        var exitCode = await app.RunAsync(
            ["execute", "missing-command", "--query", "Error", "--repo-root", RepositoryRoot],
            ct);

        exitCode.Should().Be(1);

        using var jsonDocument = JsonDocument.Parse(console.Output);
        jsonDocument.RootElement.GetProperty("command")
            .GetString()
            .Should()
            .Be("missing-command");
        jsonDocument.RootElement.GetProperty("status")
            .GetString()
            .Should()
            .Be("error");
        jsonDocument.RootElement.GetProperty("errorMessage")
            .GetString()
            .Should()
            .Be("Failed to start command 'missing-command'.");
    }

    private static Spectre.Console.Cli.CommandApp CreateCommandApp(
        TestConsole? console,
        CliCommandTestDatabase database,
        MockFileSystem? fileSystem = null,
        Action<IServiceCollection>? configureServices = null,
        bool useRealEmbeddings = false)
    {
        fileSystem ??= new MockFileSystem(
            new Dictionary<string, MockFileData> { ["/repo/.git/HEAD"] = new("ref: refs/heads/main") },
            RepositoryRoot);

        return Cli.Program.CreateCommandApp(
            console,
            services =>
            {
                services.AddWorkspaceFixture(RepositoryRoot, fileSystem);
                database.ConfigureServices(services, useRealEmbeddings);
                configureServices?.Invoke(services);
            },
            enableFileLogging: false);
    }
}
