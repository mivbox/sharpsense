using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using SharpSense.Infrastructure.Persistence;
using SharpSense.Infrastructure.Storage;
using System.IO.Abstractions;
using System.Net;

namespace SharpSense.IntegrationTests;

public sealed partial class UiCommandIntegrationTests
{
    [Fact]
    public async Task WhenDeletingViaHttp_ThenRejectsActiveUseAndRemovesDataWithoutAWorkspaceHeader()
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("sharpsense-http-delete-");
        var sourceRoot = Directory.CreateDirectory(Path.Combine(directory.FullName, "source")).FullName;
        var catalog = new WorkspaceCatalog(new FileSystem(), Path.Combine(directory.FullName, "home"));
        var target = catalog.Create("old", sourceRoot, []);
        var kept = catalog.Create("kept", sourceRoot, []);
        catalog.Use("kept");
        var targetRoute = $"/api/workspaces/{target.Definition.Id:D}";
        var baseUrl = $"http://127.0.0.1:{GetAvailablePort()}";
        var initializing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continueInitialization = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var app = Cli.Program.CreateCommandApp(
            configureServices: services =>
            {
                services.AddSingleton<IWorkspaceCatalog>(catalog);
                services.AddScoped<IWorkspaceDatabaseInitializer>(provider => new PausingInitializer(
                    ActivatorUtilities.CreateInstance<WorkspaceDatabaseInitializer>(provider),
                    initializing,
                    continueInitialization.Task));
            },
            enableFileLogging: false);
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var runTask = app.RunAsync(["ui", "--url", baseUrl], shutdown.Token);
        try
        {
            await WaitForServer(runTask, $"{baseUrl}/api/workspaces", ct);
            using var client = new HttpClient { BaseAddress = new Uri(baseUrl) };
            using var untrusted = new HttpRequestMessage(HttpMethod.Delete, targetRoute);
            untrusted.Headers.Add("Origin", "https://untrusted.example");
            using var forbidden = await client.SendAsync(untrusted, ct);
            forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            using var selected = await client.DeleteAsync($"/api/workspaces/{kept.Definition.Id:D}", ct);
            selected.StatusCode.Should().Be(HttpStatusCode.Conflict);

            using var overview = new HttpRequestMessage(HttpMethod.Get, "/api/overview");
            overview.Headers.Add("X-SharpSense-Workspace", target.Definition.Id.ToString());
            var read = client.SendAsync(overview, ct);
            await initializing.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            using var busy = await client.DeleteAsync(targetRoute, ct);
            continueInitialization.SetResult();
            using var before = await read;

            busy.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await busy.Content.ReadAsStringAsync(ct)).Should().Contain("in use");
            before.StatusCode.Should().Be(HttpStatusCode.OK, await before.Content.ReadAsStringAsync(ct));
            File.Exists(target.Workspace.DatabasePath).Should().BeTrue();

            using var deleted = await client.DeleteAsync(targetRoute, ct);
            using var unchanged = await client.GetAsync($"/api/workspaces/{kept.Definition.Id:D}", ct);
            using var missing = await client.DeleteAsync(targetRoute, ct);
            using var stale = new HttpRequestMessage(HttpMethod.Get, "/api/overview");
            stale.Headers.Add("X-SharpSense-Workspace", target.Definition.Id.ToString());
            using var unavailable = await client.SendAsync(stale, ct);

            deleted.StatusCode.Should().Be(HttpStatusCode.NoContent);
            unchanged.StatusCode.Should().Be(HttpStatusCode.OK);
            missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
            unavailable.StatusCode.Should().Be(HttpStatusCode.NotFound);
            Directory.Exists(target.DirectoryPath).Should().BeFalse();
            Directory.Exists(sourceRoot).Should().BeTrue();
        }
        finally
        {
            continueInitialization.TrySetResult();
            try
            {
                await shutdown.CancelAsync();
                await runTask.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            }
            finally
            {
                directory.Delete(recursive: true);
            }
        }
    }

    private sealed class PausingInitializer(
        IWorkspaceDatabaseInitializer initializer,
        TaskCompletionSource initializing,
        Task resume) : IWorkspaceDatabaseInitializer
    {
        public async Task Initialize(CancellationToken ct)
        {
            initializing.TrySetResult();
            await resume.WaitAsync(ct);
            await initializer.Initialize(ct);
        }
    }
}
