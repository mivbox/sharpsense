using AwesomeAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SharpSense.Domain.KnowledgeGraph.Enums;
using SharpSense.Infrastructure.Persistence;
using SharpSense.Infrastructure.Persistence.Records;
using SharpSense.Infrastructure.Storage;
using SharpSense.Testkit;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;

namespace SharpSense.IntegrationTests;

public sealed partial class UiCommandIntegrationTests
{
    [Fact]
    public async Task WhenGlobalUi_ThenRejectsCrossOriginAndUnexpectedHostBeforeCatalogWrites()
    {
        var ct = TestContext.Current.CancellationToken;
        var fileSystem = new MockFileSystem(
            new Dictionary<string, MockFileData> { ["/repo/.git/HEAD"] = new("ref: refs/heads/main") },
            RepositoryRoot);
        var catalog = new WorkspaceCatalog(fileSystem, "/workspace-home");
        var baseUrl = $"http://127.0.0.1:{GetAvailablePort()}";
        var app = Cli.Program.CreateCommandApp(
            configureServices: services =>
            {
                services.AddSingleton<IFileSystem>(fileSystem);
                services.AddSingleton<IWorkspaceCatalog>(catalog);
            },
            enableFileLogging: false);
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var runTask = app.RunAsync(["ui", "--url", baseUrl], shutdown.Token);
        try
        {
            await WaitForServer(
                runTask,
                $"{baseUrl}/",
                ct);
            using var client = new HttpClient { BaseAddress = new Uri(baseUrl) };
            foreach (var (header, value) in new[]
                     {
                         ("Origin", "https://untrusted.example"),
                         ("Host", "untrusted.example"),
                         ("Sec-Fetch-Site", "cross-site")
                     })
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/api/workspaces")
                {
                    Content = JsonContent.Create(
                        new
                        {
                            name = "blocked",
                            repositoryRoot = RepositoryRoot,
                            sources = Array.Empty<object>()
                        })
                };
                request.Headers.TryAddWithoutValidation(header, value);
                using var response = await client.SendAsync(request, ct);
                response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            }

            catalog.List().Should().BeEmpty();
            fileSystem.Directory.Exists(catalog.HomeDirectory).Should().BeFalse();
        }
        finally
        {
            await shutdown.CancelAsync();
            // Cleanup must finish even when the test is cancelled.
            await runTask.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenAmbientKestrelEndpointConflicts_ThenListensOnlyAtSelectedUrl(bool useEnvironment)
    {
        var ct = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("sharpsense-ui-binding-");
        var previousDirectory = Environment.CurrentDirectory;
        const string endpointVariable = "Kestrel__Endpoints__Ambient__Url";
        var previousEndpoint = Environment.GetEnvironmentVariable(endpointVariable);
        using var occupiedEndpoint = new TcpListener(IPAddress.Loopback, 0);
        occupiedEndpoint.Start();
        var ambientUrl = $"http://127.0.0.1:{((IPEndPoint)occupiedEndpoint.LocalEndpoint).Port}";
        var selectedUrl = $"http://127.0.0.1:{GetAvailablePort()}";
        var fileSystem = new MockFileSystem();
        var catalog = new WorkspaceCatalog(fileSystem, "/workspace-home");
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task<int>? runTask = null;

        try
        {
            Environment.CurrentDirectory = directory.FullName;
            Environment.SetEnvironmentVariable(endpointVariable, useEnvironment ? ambientUrl : null);
            if (!useEnvironment)
            {
                await File.WriteAllTextAsync(
                    Path.Combine(directory.FullName, "appsettings.json"),
                    JsonSerializer.Serialize(
                        new { Kestrel = new { Endpoints = new { Ambient = new { Url = ambientUrl } } } }),
                    ct);
            }

            var app = Cli.Program.CreateCommandApp(
                configureServices: services =>
                {
                    services.AddSingleton<IFileSystem>(fileSystem);
                    services.AddSingleton<IWorkspaceCatalog>(catalog);
                },
                enableFileLogging: false);

            runTask = app.RunAsync(["ui", "--url", selectedUrl], shutdown.Token);
            await WaitForServer(runTask, selectedUrl, ct);

            using var client = new HttpClient();
            using var response = await client.GetAsync($"{selectedUrl}/api/workspaces", ct);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            using var catalogResponse = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            catalogResponse.RootElement.GetProperty("workspaces")
                .EnumerateArray()
                .Should()
                .BeEmpty();
        }
        finally
        {
            try
            {
                await shutdown.CancelAsync();
                if (runTask is not null)
                {
                    // Cleanup must finish even when the test is cancelled.
                    await runTask.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
                }
            }
            finally
            {
                Environment.CurrentDirectory = previousDirectory;
                Environment.SetEnvironmentVariable(endpointVariable, previousEndpoint);
                directory.Delete(recursive: true);
            }
        }
    }

    private static async Task WaitForServer(
        Task<int> runTask,
        string url,
        CancellationToken ct)
    {
        using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };

        var startedAtUtc = DateTime.UtcNow;
        while (DateTime.UtcNow - startedAtUtc < TimeSpan.FromSeconds(30))
        {
            if (runTask.IsCompleted)
            {
                throw new InvalidOperationException(
                    $"The UI command exited before it became ready at '{url}'. Exit code: {await runTask}.");
            }

            try
            {
                using var response = await httpClient.GetAsync(url, ct);
                if (response.IsSuccessStatusCode && !runTask.IsCompleted)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
                // Server not listening yet; retry until readiness deadline.
            }
            catch (TaskCanceledException)
            {
                // Per-attempt probe timed out; retry until readiness deadline.
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
        }

        throw new TimeoutException($"The UI command did not become ready at '{url}'.");
    }

    private static int GetAvailablePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [Fact]
    public async Task WhenMemoryEndpointsAreCalled_ThenTheyAttachListFetchAndDelete()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await UiCommandTestDatabase.Create(ct);
        var baseUrl = $"http://127.0.0.1:{GetAvailablePort()}";
        var fileSystem = new MockFileSystem(
            new Dictionary<string, MockFileData> { ["/repo/.git/HEAD"] = new("ref: refs/heads/main") },
            RepositoryRoot);
        var catalog = new WorkspaceCatalog(fileSystem, "/workspace-home");
        var selection = catalog.Create("fixture", RepositoryRoot, []);
        var app = Cli.Program.CreateCommandApp(
            configureServices: services =>
            {
                services.AddSingleton<IFileSystem>(fileSystem);
                services.AddSingleton<IWorkspaceCatalog>(catalog);
                database.ConfigureServices(services);
            },
            enableFileLogging: false);
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var runTask = app.RunAsync(
            ["ui", "--url", baseUrl, "--repo-root", RepositoryRoot],
            shutdown.Token);

        try
        {
            await WaitForServer(
                runTask,
                $"{baseUrl}/",
                ct);

            using var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            httpClient.DefaultRequestHeaders.Add("X-SharpSense-Workspace", selection.Definition.Id.ToString());

            const int nodeId = 200;
            var content = "Always greet politely: invariant the team expects.";

            using (var invalidTags = await httpClient.PostAsJsonAsync(
                       $"{baseUrl}/api/memory/node/{nodeId}",
                       new
                       {
                           content,
                           tags = new string?[] { null }
                       },
                       ct))
            {
                invalidTags.StatusCode.Should().Be(HttpStatusCode.BadRequest);
                invalidTags.Content.Headers.ContentType?.MediaType.Should().Be("application/problem+json");
            }

            string addedMemoryId;
            using (var addContent = new StringContent(
                       $"{{\"content\":\"{content}\",\"tags\":[\"convention\"],\"intent\":\"Invariant\"}}",
                       System.Text.Encoding.UTF8,
                       "application/json"))
            using (var addResponse = await httpClient.PostAsync(
                       $"{baseUrl}/api/memory/node/{nodeId}",
                       addContent,
                       ct))
            {
                addResponse.StatusCode.Should().Be(HttpStatusCode.OK);
                using var addDocument = JsonDocument.Parse(await addResponse.Content.ReadAsStringAsync(ct));
                addedMemoryId = addDocument.RootElement.GetProperty("memoryId").GetString()!;
                Guid.TryParse(addedMemoryId, out var parsedId).Should().BeTrue();
                parsedId.Should().NotBe(Guid.Empty);
                addDocument.RootElement.GetProperty("isStale").GetBoolean().Should().BeFalse();
            }

            var workspaceListJson = await httpClient.GetStringAsync(
                $"{baseUrl}/api/memory/list?intents=Invariant&tags=convention&searchText=Always",
                ct);
            using (var workspaceListDoc = JsonDocument.Parse(workspaceListJson))
            {
                workspaceListDoc.RootElement.GetProperty("totalCount").GetInt32().Should().Be(1);
                workspaceListDoc.RootElement.GetProperty("staleCount").GetInt32().Should().Be(0);
                workspaceListDoc.RootElement.GetProperty("hasMore").GetBoolean().Should().BeFalse();
                var item = workspaceListDoc.RootElement.GetProperty("items")
                    .EnumerateArray()
                    .Should()
                    .ContainSingle()
                    .Which;
                item.GetProperty("id").GetString().Should().Be(addedMemoryId);
                item.GetProperty("targetCodeNodeId").GetInt32().Should().Be(nodeId);
            }

            var listJson = await httpClient.GetStringAsync(
                $"{baseUrl}/api/memory/node/{nodeId}",
                ct);
            using var listDocument = JsonDocument.Parse(listJson);
            var memories = listDocument.RootElement.EnumerateArray()
                .ToArray();
            memories.Should().ContainSingle();
            var memoryId = memories[0]
                .GetProperty("id")
                .GetString()!;
            memories[0]
                .GetProperty("intent")
                .GetString()
                .Should()
                .Be("Invariant");

            var singleJson = await httpClient.GetStringAsync(
                $"{baseUrl}/api/memory/{memoryId}",
                ct);
            using var singleDocument = JsonDocument.Parse(singleJson);
            singleDocument.RootElement.GetProperty("content")
                .GetString()
                .Should()
                .Be(content);

            var batchJson = await httpClient.GetStringAsync(
                $"{baseUrl}/api/memory?ids={memoryId}",
                ct);
            using var batchDocument = JsonDocument.Parse(batchJson);
            batchDocument.RootElement.GetArrayLength().Should().Be(1);

            using var invalidIntent = await httpClient.GetAsync(
                $"{baseUrl}/api/memory/node/{nodeId}?intents=Unknown",
                ct);
            invalidIntent.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (invalidIntent.Content.Headers.ContentType?.MediaType).Should().Be("application/problem+json");

            var filteredJson = await httpClient.GetStringAsync(
                $"{baseUrl}/api/memory/node/{nodeId}?intents=Invariant",
                ct);
            using var filteredDocument = JsonDocument.Parse(filteredJson);
            filteredDocument.RootElement.GetArrayLength().Should().Be(1);

            var noneJson = await httpClient.GetStringAsync(
                $"{baseUrl}/api/memory/node/{nodeId}?intents=Warning",
                ct);
            using var noneDocument = JsonDocument.Parse(noneJson);
            noneDocument.RootElement.GetArrayLength().Should().Be(0);

            using (var deleteResponse = await httpClient.DeleteAsync(
                       $"{baseUrl}/api/memory/{memoryId}",
                       ct))
            {
                deleteResponse.StatusCode.Should().Be(HttpStatusCode.OK);
            }

            var afterJson = await httpClient.GetStringAsync(
                $"{baseUrl}/api/memory/node/{nodeId}",
                ct);
            using var afterDocument = JsonDocument.Parse(afterJson);
            afterDocument.RootElement.GetArrayLength().Should().Be(0);
        }
        finally
        {
            await shutdown.CancelAsync();
            try
            {
                // Cleanup must finish even when the test is cancelled.
                await runTask.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                // expected
            }
        }
    }

    private static void AssertWorkspaceHeaderContract(JsonElement pathItem, bool scoped)
    {
        foreach (var operation in pathItem.EnumerateObject()
                     .Where(static property =>
                         property.Name is "get" or "post" or "put" or "patch" or "delete"))
        {
            var headers = operation.Value.TryGetProperty("parameters", out var parameters)
                ? parameters.EnumerateArray()
                    .Where(static parameter => parameter.TryGetProperty("name", out var name) &&
                        name.GetString() == "X-SharpSense-Workspace")
                    .ToArray()
                : [];
            if (!scoped)
            {
                headers.Should().BeEmpty();
                continue;
            }

            var header = headers.Should().ContainSingle().Which;
            header.GetProperty("in")
                .GetString()
                .Should()
                .Be("header");
            header.GetProperty("required")
                .GetBoolean()
                .Should()
                .BeTrue();
            header.GetProperty("schema")
                .GetProperty("type")
                .GetString()
                .Should()
                .Be("string");
            header.GetProperty("schema")
                .GetProperty("format")
                .GetString()
                .Should()
                .Be("uuid");
        }
    }

    private sealed class UiHost : IAsyncDisposable
    {
        private readonly UiCommandTestDatabase _database = new();
        private readonly CancellationTokenSource _shutdown;
        private Task<int>? _runTask;

        private UiHost(string baseUrl, CancellationToken ct)
        {
            BaseUrl = baseUrl;
            _shutdown = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Client = new HttpClient
            {
                BaseAddress = new Uri(baseUrl),
                Timeout = TimeSpan.FromSeconds(5)
            };
        }

        public string BaseUrl { get; }
        public HttpClient Client { get; }

        public static async Task<UiHost> Start(CancellationToken ct)
        {
            var baseUrl = $"http://127.0.0.1:{GetAvailablePort()}";
            var host = new UiHost(baseUrl, ct);
            try
            {
                await host.InitializeAndStart(ct);

                return host;
            }
            catch
            {
                await host.DisposeAsync();
                throw;
            }
        }

        private async Task InitializeAndStart(CancellationToken ct)
        {
            await _database.Initialize(ct);
            var fileSystem = new MockFileSystem(
                new Dictionary<string, MockFileData> { ["/repo/.git/HEAD"] = new("ref: refs/heads/main") },
                RepositoryRoot);
            var catalog = new WorkspaceCatalog(fileSystem, "/workspace-home");
            var selection = catalog.Create("fixture", RepositoryRoot, []);
            var app = Cli.Program.CreateCommandApp(
                configureServices: services =>
                {
                    services.AddSingleton<IFileSystem>(fileSystem);
                    services.AddSingleton<IWorkspaceCatalog>(catalog);
                    _database.ConfigureServices(services);
                },
                enableFileLogging: false);
            _runTask = app.RunAsync(["ui", "--url", BaseUrl, "--repo-root", RepositoryRoot], _shutdown.Token);
            Client.DefaultRequestHeaders.Add("X-SharpSense-Workspace", selection.Definition.Id.ToString());
            await WaitForServer(_runTask, BaseUrl + "/", ct);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await _shutdown.CancelAsync();
                if (_runTask is not null)
                {
                    // Cleanup must finish even when the test is cancelled.
                    await _runTask.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
                }
            }
            finally
            {
                Client.Dispose();
                _shutdown.Dispose();
                await _database.DisposeAsync();
            }
        }
    }

    private sealed class UiCommandTestDatabase : IAsyncDisposable
    {
        public const string AppProjectId = "project:src/Fixture.App/Fixture.App.csproj";
        public const string CoreProjectId = "project:src/Fixture.Core/Fixture.Core.csproj";

        public const string CallerCanonicalId =
            "code:project:src/Fixture.App/Fixture.App.csproj:Fixture.App.HttpEndpoint.Handle()";

        public const string CalleeCanonicalId =
            "code:project:src/Fixture.Core/Fixture.Core.csproj:Fixture.Core.MessageProvider.GetMessage()";

        private readonly InMemoryContextFactory<SharpSenseDbContext> _contextFactory = new(
            options => new SharpSenseDbContext(options),
            new InMemoryContextFactoryOptions(UseMigrations: true, LoadVectorExtension: true));

        public static async Task<UiCommandTestDatabase> Create(CancellationToken ct)
        {
            var database = new UiCommandTestDatabase();
            try
            {
                await database.Initialize(ct);

                return database;
            }
            catch
            {
                await database.DisposeAsync();
                throw;
            }
        }

        public void ConfigureServices(IServiceCollection services)
            => _contextFactory.ConfigureServices(services);

        public IDbContextFactory<SharpSenseDbContext> GetFactory() => _contextFactory.CreateDbContextFactory();

        public async ValueTask DisposeAsync()
        {
            await _contextFactory.DisposeAsync();
        }

        public async Task AddStructuralRelationships(CancellationToken ct)
        {
            await using var context = await _contextFactory.GetContext(ct);
            context.GraphNodes.Add(
                new GraphNodeRecord
                {
                    Id = 202,
                    CanonicalId = "code:Fixture.App:Fixture.App.HttpEndpoint",
                    Kind = GraphNodeKind.Code
                });
            context.CodeNodes.Add(
                new CodeNodeRecord
                {
                    Id = 202,
                    ProjectNodeId = 100,
                    DocumentId = 12,
                    FullyQualifiedName = "Fixture.App.HttpEndpoint",
                    DisplayName = "HttpEndpoint",
                    NodeType = NodeType.Class,
                    StartLine = 1,
                    EndLine = 15,
                    Summary = "Owns endpoint handler."
                });
            context.DependencyEdges.AddRange(
                new DependencyEdgeRecord
                {
                    CallerNodeId = 100,
                    CalleeNodeId = 202,
                    EdgeType = EdgeType.ParentOf
                },
                new DependencyEdgeRecord
                {
                    CallerNodeId = 202,
                    CalleeNodeId = 200,
                    EdgeType = EdgeType.ParentOf
                },
                new DependencyEdgeRecord
                {
                    CallerNodeId = 200,
                    CalleeNodeId = 202,
                    EdgeType = EdgeType.Instantiates
                });
            await context.SaveChangesAsync(ct);
        }

        public async Task Initialize(CancellationToken ct)
        {
            await using var dbContext = await _contextFactory.GetContext(ct: ct);

            dbContext.Directories.AddRange(
                new DirectoryRecord
                {
                    Id = 1,
                    Path = string.Empty,
                    Name = "/"
                },
                new DirectoryRecord
                {
                    Id = 2,
                    ParentId = 1,
                    Path = "src",
                    Name = "src"
                },
                new DirectoryRecord
                {
                    Id = 3,
                    ParentId = 2,
                    Path = AppFolderPath,
                    Name = "Fixture.App"
                },
                new DirectoryRecord
                {
                    Id = 4,
                    ParentId = 2,
                    Path = CoreFolderPath,
                    Name = "Fixture.Core"
                });
            dbContext.DirectoryClosures.AddRange(
                new DirectoryClosureRecord
                {
                    AncestorDirectoryId = 1,
                    DescendantDirectoryId = 1,
                    Depth = 0
                },
                new DirectoryClosureRecord
                {
                    AncestorDirectoryId = 2,
                    DescendantDirectoryId = 2,
                    Depth = 0
                },
                new DirectoryClosureRecord
                {
                    AncestorDirectoryId = 3,
                    DescendantDirectoryId = 3,
                    Depth = 0
                },
                new DirectoryClosureRecord
                {
                    AncestorDirectoryId = 4,
                    DescendantDirectoryId = 4,
                    Depth = 0
                },
                new DirectoryClosureRecord
                {
                    AncestorDirectoryId = 1,
                    DescendantDirectoryId = 2,
                    Depth = 1
                },
                new DirectoryClosureRecord
                {
                    AncestorDirectoryId = 1,
                    DescendantDirectoryId = 3,
                    Depth = 2
                },
                new DirectoryClosureRecord
                {
                    AncestorDirectoryId = 1,
                    DescendantDirectoryId = 4,
                    Depth = 2
                },
                new DirectoryClosureRecord
                {
                    AncestorDirectoryId = 2,
                    DescendantDirectoryId = 3,
                    Depth = 1
                },
                new DirectoryClosureRecord
                {
                    AncestorDirectoryId = 2,
                    DescendantDirectoryId = 4,
                    Depth = 1
                });
            dbContext.Documents.AddRange(
                new DocumentRecord
                {
                    Id = 10,
                    DirectoryId = 3,
                    FileName = "Fixture.App.csproj",
                    Extension = ".csproj",
                    RelativePath = $"{AppFolderPath}/Fixture.App.csproj",
                    Kind = DocumentKind.ProjectFile
                },
                new DocumentRecord
                {
                    Id = 11,
                    DirectoryId = 4,
                    FileName = "Fixture.Core.csproj",
                    Extension = ".csproj",
                    RelativePath = $"{CoreFolderPath}/Fixture.Core.csproj",
                    Kind = DocumentKind.ProjectFile
                },
                new DocumentRecord
                {
                    Id = 12,
                    DirectoryId = 3,
                    FileName = "HttpEndpoint.cs",
                    Extension = ".cs",
                    RelativePath = $"{AppFolderPath}/HttpEndpoint.cs",
                    Kind = DocumentKind.Source
                },
                new DocumentRecord
                {
                    Id = 13,
                    DirectoryId = 4,
                    FileName = "MessageProvider.cs",
                    Extension = ".cs",
                    RelativePath = $"{CoreFolderPath}/MessageProvider.cs",
                    Kind = DocumentKind.Source
                });
            dbContext.GraphNodes.AddRange(
                new GraphNodeRecord
                {
                    Id = 100,
                    CanonicalId = AppProjectId,
                    Kind = GraphNodeKind.Project
                },
                new GraphNodeRecord
                {
                    Id = 101,
                    CanonicalId = CoreProjectId,
                    Kind = GraphNodeKind.Project
                },
                new GraphNodeRecord
                {
                    Id = 200,
                    CanonicalId = CallerCanonicalId,
                    Kind = GraphNodeKind.Code
                },
                new GraphNodeRecord
                {
                    Id = 201,
                    CanonicalId = CalleeCanonicalId,
                    Kind = GraphNodeKind.Code
                });
            dbContext.ProjectNodes.Add(
                new ProjectNodeRecord
                {
                    Id = 100,
                    Name = "Fixture.App",
                    ProjectDocumentId = 10,
                    ContentHash = "project-hash"
                });
            dbContext.ProjectNodes.Add(
                new ProjectNodeRecord
                {
                    Id = 101,
                    Name = "Fixture.Core",
                    ProjectDocumentId = 11,
                    ContentHash = "project-core-hash"
                });

            dbContext.CodeNodes.AddRange(
                new CodeNodeRecord
                {
                    Id = 200,
                    ProjectNodeId = 100,
                    DocumentId = 12,
                    FullyQualifiedName = "Fixture.App.HttpEndpoint.Handle()",
                    DisplayName = "HttpEndpoint.Handle()",
                    NodeType = NodeType.Method,
                    StartLine = 5,
                    EndLine = 12,
                    Summary = "Handles the HTTP endpoint."
                },
                new CodeNodeRecord
                {
                    Id = 201,
                    ProjectNodeId = 101,
                    DocumentId = 13,
                    FullyQualifiedName = "Fixture.Core.MessageProvider.GetMessage()",
                    DisplayName = "MessageProvider.GetMessage()",
                    NodeType = NodeType.Method,
                    StartLine = 7,
                    EndLine = 11,
                    Summary = "Gets a message."
                });

            dbContext.DependencyEdges.Add(
                new DependencyEdgeRecord
                {
                    CallerNodeId = 100,
                    CalleeNodeId = 101,
                    EdgeType = EdgeType.ProjectReference
                });
            dbContext.DependencyEdges.Add(
                new DependencyEdgeRecord
                {
                    CallerNodeId = 200,
                    CalleeNodeId = 201,
                    EdgeType = EdgeType.MethodCall
                });

            await dbContext.SaveChangesAsync(ct);
            await dbContext.Database.ExecuteSqlRawAsync(
                """
                INSERT INTO CodeNodeSearch (Id, CanonicalId, DisplayName, FullyQualifiedName, SearchText, RelativeFilePath)
                SELECT CodeNodes.Id, GraphNodes.CanonicalId, CodeNodes.DisplayName,
                       CodeNodes.FullyQualifiedName, CodeNodes.SearchText, Documents.RelativePath
                FROM CodeNodes
                JOIN GraphNodes ON GraphNodes.Id = CodeNodes.Id
                JOIN Documents ON Documents.Id = CodeNodes.DocumentId;
                """,
                ct);
        }
    }
}
