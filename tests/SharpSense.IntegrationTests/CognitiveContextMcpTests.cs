using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SharpSense.Application.Indexing;
using SharpSense.Infrastructure.Storage;
using SharpSense.Testkit;
using System.Diagnostics;
using System.IO.Abstractions;

namespace SharpSense.IntegrationTests;

public sealed class CognitiveContextMcpTests
{
    [Fact]
    public async Task WhenInvestigatingIndexedTsxWitness_ThenShowsOnlyIndexedBoundaryEvidence()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("sharpsense-mcp-investigation-");
        try
        {
            var source = directory.CreateSubdirectory("source").FullName;
            var home = Path.Combine(directory.FullName, "home");
            await File.WriteAllTextAsync(Path.Combine(source, "tsconfig.json"), """{"include":["*.ts","*.tsx"]}""", ct);
            await File.WriteAllTextAsync(
                Path.Combine(source, "Orders.tsx"),
                """import { load } from "./api"; export function Orders() { return <div>{load()}</div>; }""",
                ct);
            await File.WriteAllTextAsync(
                Path.Combine(source, "api.ts"),
                """import { format } from "order-format"; export function load() { return format(fetch("/internal-orders")); }""",
                ct);
            var catalog = new WorkspaceCatalog(new FileSystem(), home);
            var selection = catalog.Create("fixture", source, [new(WorkspaceSourceKind.TypeScript, "tsconfig.json")]);
            var cli = typeof(Cli.Program).Assembly.Location;
            var analyze = new ProcessStartInfo("dotnet") { WorkingDirectory = source };
            foreach (var argument in new[] { cli, "analyze", "--workspace", "fixture", "--no-embeddings" })
            {
                analyze.ArgumentList.Add(argument);
            }

            analyze.Environment["SHARPSENSE_HOME"] = home;
            var analysis = await TestProcess.Run(analyze, ct);
            analysis.ExitCode.Should().Be(0, analysis.Output + analysis.Error);
            var ordersId = await ReadNodeId(selection.Workspace.DatabasePath, "code:ts:Orders.tsx:Orders", ct);
            var loadId = await ReadNodeId(selection.Workspace.DatabasePath, "code:ts:api.ts:load", ct);
            await using var client = await McpClient.CreateAsync(
                new StdioClientTransport(
                    new StdioClientTransportOptions
                    {
                        Command = "dotnet",
                        Arguments = [cli, "mcp", "--workspace", "fixture"],
                        WorkingDirectory = source,
                        EnvironmentVariables = new Dictionary<string, string?> { ["SHARPSENSE_HOME"] = home }
                    }),
                cancellationToken: ct);

            var response = await client.CallToolAsync(
                "cognitive_context",
                new Dictionary<string, object?>
                {
                    ["nodeId"] = ordersId,
                    ["focusNodeId"] = loadId,
                    ["direction"] = "callee"
                },
                cancellationToken: ct);
            var missing = await client.CallToolAsync(
                "cognitive_context",
                new Dictionary<string, object?> { ["nodeId"] = 99999 },
                cancellationToken: ct);

            response.IsError.Should().NotBe(true);
            var brief = response.Content.OfType<TextContentBlock>().Should().ContainSingle().Which.Text;
            brief.Should()
                .Contain($"path_from_anchor: [{ordersId}, {loadId}]")
                .And.Contain("scope: witness")
                .And.Contain("boundaries: 2 of 2")
                .And.Contain("reason: inspect_outbound_http")
                .And.Contain("reason: inspect_package_import")
                .And.Contain("control_flow: Not analyzed")
                .And.NotContain("/internal-orders");

            missing.IsError.Should().BeTrue();
            missing.Content.OfType<TextContentBlock>()
                .Should()
                .ContainSingle()
                .Which.Text.Should()
                .Contain("cognitive_context failed:");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task<int> ReadNodeId(
        string database,
        string canonicalId,
        CancellationToken ct)
    {
        await using var connection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = database,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
        await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id FROM GraphNodes WHERE CanonicalId = $canonical";
        command.Parameters.AddWithValue("$canonical", canonicalId);
        var value = await command.ExecuteScalarAsync(ct);

        return checked((int)value.Should().BeOfType<long>(canonicalId).Which);
    }
}
