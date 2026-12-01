using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using SharpSense.Application.Shared.Abstractions;
using SharpSense.Application.Shared.Models;
using SharpSense.Domain.KnowledgeGraph.Enums;
using SharpSense.Infrastructure.Persistence;
using SharpSense.Infrastructure.Persistence.Records;
using SharpSense.Testkit;
using PersistedDocumentKind = SharpSense.Infrastructure.Persistence.Records.DocumentKind;

namespace SharpSense.IntegrationTests;

public sealed partial class CliCommandTests
{
    private static async Task<Guid> GetSingleMemoryId(CliCommandTestDatabase database, CancellationToken ct)
    {
        await using var context = await database.GetDbContext(ct);

        return await context.MemoryNodes
            .Select(static memory => memory.Id)
            .SingleAsync(ct);
    }

    private sealed class NoopEmbeddingGenerator : IEmbeddingGenerator
    {
        public Task<TextEmbedding> Generate(string text, CancellationToken ct)
            => Task.FromResult(new TextEmbedding(text, Array.Empty<float>()));

        public Task<IReadOnlyList<TextEmbedding>> GenerateBatch(
            IEnumerable<string> texts,
            IProgress<EmbeddingGenerationProgress>? progress,
            CancellationToken ct)
            => Task.FromResult<IReadOnlyList<TextEmbedding>>(
                texts
                    .Select(text => new TextEmbedding(text, Array.Empty<float>()))
                    .ToArray());
    }

    private sealed class CliCommandTestDatabase(InMemoryContextFactory<SharpSenseDbContext> contextFactory)
        : IAsyncDisposable
    {
        public const string ProjectId = "project-app";
        public const int SeedNodeId = 1;
        public const int CallerNodeId = 2;
        public const int CalleeNodeId = 3;
        public const int DocumentRootNodeId = 4;
        public const int LinkedDocumentRootNodeId = 5;
        public const int DocumentNodeId = 6;
        public const int InterfaceNodeId = 7;
        public const int HtmlRendererNodeId = 8;
        public const int TerminalRendererNodeId = 9;
        public const int BaseClassNodeId = 10;
        public const int DerivedClassNodeId = 11;
        public const string SeedCanonicalId = "code:project-app:Fixture.App.MessageConsumer.Render()";
        public const string CallerCanonicalId = "code:project-app:Fixture.App.HttpEndpoint.Handle()";
        public const string CalleeCanonicalId = "code:project-app:Fixture.App.MessageProvider.GetMessage()";
        public const string DocumentRootCanonicalId = "code:doc:docs/DocA.md#document-root";
        public const string LinkedDocumentRootCanonicalId = "code:doc:docs/Reference.md#document-root";
        public const string DocumentNodeCanonicalId = "code:doc:docs/Guide.md#getting-started";
        public const string InterfaceCanonicalId = "code:project-app:Fixture.App.IMessageRenderer";
        public const string HtmlRendererCanonicalId = "code:project-app:Fixture.App.HtmlRenderer";
        public const string TerminalRendererCanonicalId = "code:project-app:Fixture.App.TerminalRenderer";
        public const string BaseClassCanonicalId = "code:project-app:Fixture.App.BaseRenderer";
        public const string DerivedClassCanonicalId = "code:project-app:Fixture.App.FancyRenderer";

        public static async Task<CliCommandTestDatabase> Create(CancellationToken ct)
        {
            var contextFactory = new InMemoryContextFactory<SharpSenseDbContext>(
                options => new SharpSenseDbContext(options),
                new InMemoryContextFactoryOptions(UseMigrations: true, LoadVectorExtension: true));
            var database = new CliCommandTestDatabase(contextFactory);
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

        public void ConfigureServices(IServiceCollection services, bool useRealEmbeddings = false)
        {
            services.RemoveAll<IHostedService>();
            contextFactory.ConfigureServices(services);
            if (!useRealEmbeddings)
            {
                services.AddSingleton<IEmbeddingGenerator, NoopEmbeddingGenerator>();
            }
        }

        public async Task<SharpSenseDbContext> GetDbContext(CancellationToken ct)
            => await contextFactory.GetContext(ct: ct);

        public async ValueTask DisposeAsync()
        {
            await contextFactory.DisposeAsync();
        }

        private async Task Initialize(CancellationToken ct)
        {
            await using var dbContext = await contextFactory.GetContext(ct: ct);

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
                    Path = "src/Fixture.App",
                    Name = "Fixture.App"
                },
                new DirectoryRecord
                {
                    Id = 4,
                    ParentId = 1,
                    Path = "docs",
                    Name = "docs"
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
                    Depth = 1
                },
                new DirectoryClosureRecord
                {
                    AncestorDirectoryId = 2,
                    DescendantDirectoryId = 3,
                    Depth = 1
                });
            dbContext.Documents.AddRange(
                new DocumentRecord
                {
                    Id = 10,
                    DirectoryId = 3,
                    FileName = "Fixture.App.csproj",
                    Extension = ".csproj",
                    RelativePath = "src/Fixture.App/Fixture.App.csproj",
                    Kind = PersistedDocumentKind.ProjectFile
                },
                new DocumentRecord
                {
                    Id = 11,
                    DirectoryId = 3,
                    FileName = "MessageConsumer.cs",
                    Extension = ".cs",
                    RelativePath = "src/Fixture.App/MessageConsumer.cs",
                    Kind = PersistedDocumentKind.Source
                },
                new DocumentRecord
                {
                    Id = 12,
                    DirectoryId = 3,
                    FileName = "HttpEndpoint.cs",
                    Extension = ".cs",
                    RelativePath = "src/Fixture.App/HttpEndpoint.cs",
                    Kind = PersistedDocumentKind.Source
                },
                new DocumentRecord
                {
                    Id = 13,
                    DirectoryId = 3,
                    FileName = "MessageProvider.cs",
                    Extension = ".cs",
                    RelativePath = "src/Fixture.App/MessageProvider.cs",
                    Kind = PersistedDocumentKind.Source
                },
                new DocumentRecord
                {
                    Id = 14,
                    DirectoryId = 4,
                    FileName = "DocA.md",
                    Extension = ".md",
                    RelativePath = "docs/DocA.md",
                    Kind = PersistedDocumentKind.Markdown
                },
                new DocumentRecord
                {
                    Id = 15,
                    DirectoryId = 4,
                    FileName = "Reference.md",
                    Extension = ".md",
                    RelativePath = "docs/Reference.md",
                    Kind = PersistedDocumentKind.Markdown
                },
                new DocumentRecord
                {
                    Id = 16,
                    DirectoryId = 4,
                    FileName = "Guide.md",
                    Extension = ".md",
                    RelativePath = "docs/Guide.md",
                    Kind = PersistedDocumentKind.Markdown
                },
                new DocumentRecord
                {
                    Id = 17,
                    DirectoryId = 3,
                    FileName = "IMessageRenderer.cs",
                    Extension = ".cs",
                    RelativePath = "src/Fixture.App/IMessageRenderer.cs",
                    Kind = PersistedDocumentKind.Source
                },
                new DocumentRecord
                {
                    Id = 18,
                    DirectoryId = 3,
                    FileName = "HtmlRenderer.cs",
                    Extension = ".cs",
                    RelativePath = "src/Fixture.App/HtmlRenderer.cs",
                    Kind = PersistedDocumentKind.Source
                },
                new DocumentRecord
                {
                    Id = 19,
                    DirectoryId = 3,
                    FileName = "TerminalRenderer.cs",
                    Extension = ".cs",
                    RelativePath = "src/Fixture.App/TerminalRenderer.cs",
                    Kind = PersistedDocumentKind.Source
                },
                new DocumentRecord
                {
                    Id = 20,
                    DirectoryId = 3,
                    FileName = "BaseRenderer.cs",
                    Extension = ".cs",
                    RelativePath = "src/Fixture.App/BaseRenderer.cs",
                    Kind = PersistedDocumentKind.Source
                },
                new DocumentRecord
                {
                    Id = 21,
                    DirectoryId = 3,
                    FileName = "FancyRenderer.cs",
                    Extension = ".cs",
                    RelativePath = "src/Fixture.App/FancyRenderer.cs",
                    Kind = PersistedDocumentKind.Source
                });
            dbContext.GraphNodes.AddRange(
                new GraphNodeRecord
                {
                    Id = 100,
                    CanonicalId = ProjectId,
                    Kind = GraphNodeKind.Project
                },
                new GraphNodeRecord
                {
                    Id = SeedNodeId,
                    CanonicalId = SeedCanonicalId,
                    Kind = GraphNodeKind.Code
                },
                new GraphNodeRecord
                {
                    Id = CallerNodeId,
                    CanonicalId = CallerCanonicalId,
                    Kind = GraphNodeKind.Code
                },
                new GraphNodeRecord
                {
                    Id = CalleeNodeId,
                    CanonicalId = CalleeCanonicalId,
                    Kind = GraphNodeKind.Code
                },
                new GraphNodeRecord
                {
                    Id = DocumentRootNodeId,
                    CanonicalId = DocumentRootCanonicalId,
                    Kind = GraphNodeKind.Code
                },
                new GraphNodeRecord
                {
                    Id = LinkedDocumentRootNodeId,
                    CanonicalId = LinkedDocumentRootCanonicalId,
                    Kind = GraphNodeKind.Code
                },
                new GraphNodeRecord
                {
                    Id = DocumentNodeId,
                    CanonicalId = DocumentNodeCanonicalId,
                    Kind = GraphNodeKind.Code
                },
                new GraphNodeRecord
                {
                    Id = InterfaceNodeId,
                    CanonicalId = InterfaceCanonicalId,
                    Kind = GraphNodeKind.Code
                },
                new GraphNodeRecord
                {
                    Id = HtmlRendererNodeId,
                    CanonicalId = HtmlRendererCanonicalId,
                    Kind = GraphNodeKind.Code
                },
                new GraphNodeRecord
                {
                    Id = TerminalRendererNodeId,
                    CanonicalId = TerminalRendererCanonicalId,
                    Kind = GraphNodeKind.Code
                },
                new GraphNodeRecord
                {
                    Id = BaseClassNodeId,
                    CanonicalId = BaseClassCanonicalId,
                    Kind = GraphNodeKind.Code
                },
                new GraphNodeRecord
                {
                    Id = DerivedClassNodeId,
                    CanonicalId = DerivedClassCanonicalId,
                    Kind = GraphNodeKind.Code
                });
            dbContext.ProjectNodes.Add(
                new ProjectNodeRecord
                {
                    Id = 100,
                    Name = "Fixture.App",
                    ProjectDocumentId = 10,
                    ContentHash = "fixture-app"
                });
            dbContext.CodeNodes.AddRange(
                new CodeNodeRecord
                {
                    Id = SeedNodeId,
                    ProjectNodeId = 100,
                    DocumentId = 11,
                    FullyQualifiedName = "Fixture.App.MessageConsumer.Render()",
                    DisplayName = "MessageConsumer.Render()",
                    NodeType = NodeType.Method,
                    StartLine = 20,
                    EndLine = 28,
                    Summary = "Renders the message.",
                    SearchText = "MessageConsumer.Render()\nRenders the message."
                },
                new CodeNodeRecord
                {
                    Id = CallerNodeId,
                    ProjectNodeId = 100,
                    DocumentId = 12,
                    FullyQualifiedName = "Fixture.App.HttpEndpoint.Handle()",
                    DisplayName = "HttpEndpoint.Handle()",
                    NodeType = NodeType.Method,
                    StartLine = 5,
                    EndLine = 12,
                    Summary = "Handles the HTTP endpoint.",
                    SearchText = "HttpEndpoint.Handle()\nHandles the HTTP endpoint."
                },
                new CodeNodeRecord
                {
                    Id = CalleeNodeId,
                    ProjectNodeId = 100,
                    DocumentId = 13,
                    FullyQualifiedName = "Fixture.App.MessageProvider.GetMessage()",
                    DisplayName = "MessageProvider.GetMessage()",
                    NodeType = NodeType.Method,
                    StartLine = 7,
                    EndLine = 11,
                    Summary = "Gets a message.",
                    SearchText = "MessageProvider.GetMessage()\nGets a message."
                },
                new CodeNodeRecord
                {
                    Id = DocumentRootNodeId,
                    ProjectNodeId = null,
                    DocumentId = 14,
                    FullyQualifiedName = "docs/DocA.md#document-root",
                    DisplayName = "DocA",
                    NodeType = NodeType.Document,
                    StartLine = 1,
                    EndLine = 1,
                    Summary = "See [Reference](./Reference.md).",
                    SearchText = "DocA\nSee [Reference](./Reference.md)."
                },
                new CodeNodeRecord
                {
                    Id = LinkedDocumentRootNodeId,
                    ProjectNodeId = null,
                    DocumentId = 15,
                    FullyQualifiedName = "docs/Reference.md#document-root",
                    DisplayName = "Reference",
                    NodeType = NodeType.Document,
                    StartLine = 1,
                    EndLine = 1,
                    Summary = "Reference document.",
                    SearchText = "Reference\nReference document."
                },
                new CodeNodeRecord
                {
                    Id = DocumentNodeId,
                    ProjectNodeId = null,
                    DocumentId = 16,
                    FullyQualifiedName = "docs/Guide.md#getting-started",
                    DisplayName = "Guide#getting-started",
                    NodeType = NodeType.Document,
                    StartLine = 1,
                    EndLine = 3,
                    Summary = "Getting Started guide.",
                    SearchText = "Guide#getting-started\nGetting Started guide."
                },
                new CodeNodeRecord
                {
                    Id = InterfaceNodeId,
                    ProjectNodeId = 100,
                    DocumentId = 17,
                    FullyQualifiedName = "Fixture.App.IMessageRenderer",
                    DisplayName = "IMessageRenderer",
                    NodeType = NodeType.Interface,
                    StartLine = 3,
                    EndLine = 8,
                    Summary = "Renderer contract.",
                    SearchText = "IMessageRenderer\nRenderer contract."
                },
                new CodeNodeRecord
                {
                    Id = HtmlRendererNodeId,
                    ProjectNodeId = 100,
                    DocumentId = 18,
                    FullyQualifiedName = "Fixture.App.HtmlRenderer",
                    DisplayName = "HtmlRenderer",
                    NodeType = NodeType.Class,
                    StartLine = 3,
                    EndLine = 16,
                    Summary = "HTML renderer.",
                    SearchText = "HtmlRenderer\nHTML renderer."
                },
                new CodeNodeRecord
                {
                    Id = TerminalRendererNodeId,
                    ProjectNodeId = 100,
                    DocumentId = 19,
                    FullyQualifiedName = "Fixture.App.TerminalRenderer",
                    DisplayName = "TerminalRenderer",
                    NodeType = NodeType.Class,
                    StartLine = 3,
                    EndLine = 15,
                    Summary = "Terminal renderer.",
                    SearchText = "TerminalRenderer\nTerminal renderer."
                },
                new CodeNodeRecord
                {
                    Id = BaseClassNodeId,
                    ProjectNodeId = 100,
                    DocumentId = 20,
                    FullyQualifiedName = "Fixture.App.BaseRenderer",
                    DisplayName = "BaseRenderer",
                    NodeType = NodeType.Class,
                    StartLine = 3,
                    EndLine = 14,
                    Summary = "Base renderer.",
                    SearchText = "BaseRenderer\nBase renderer."
                },
                new CodeNodeRecord
                {
                    Id = DerivedClassNodeId,
                    ProjectNodeId = 100,
                    DocumentId = 21,
                    FullyQualifiedName = "Fixture.App.FancyRenderer",
                    DisplayName = "FancyRenderer",
                    NodeType = NodeType.Class,
                    StartLine = 3,
                    EndLine = 18,
                    Summary = "Fancy renderer.",
                    SearchText = "FancyRenderer\nFancy renderer."
                });

            dbContext.DependencyEdges.AddRange(
                new DependencyEdgeRecord
                {
                    CallerNodeId = CallerNodeId,
                    CalleeNodeId = SeedNodeId,
                    EdgeType = EdgeType.MethodCall
                },
                new DependencyEdgeRecord
                {
                    CallerNodeId = SeedNodeId,
                    CalleeNodeId = CalleeNodeId,
                    EdgeType = EdgeType.MethodCall
                },
                new DependencyEdgeRecord
                {
                    CallerNodeId = DocumentRootNodeId,
                    CalleeNodeId = LinkedDocumentRootNodeId,
                    EdgeType = EdgeType.DocumentLink
                },
                new DependencyEdgeRecord
                {
                    CallerNodeId = HtmlRendererNodeId,
                    CalleeNodeId = InterfaceNodeId,
                    EdgeType = EdgeType.Implements
                },
                new DependencyEdgeRecord
                {
                    CallerNodeId = TerminalRendererNodeId,
                    CalleeNodeId = InterfaceNodeId,
                    EdgeType = EdgeType.Implements
                },
                new DependencyEdgeRecord
                {
                    CallerNodeId = DerivedClassNodeId,
                    CalleeNodeId = BaseClassNodeId,
                    EdgeType = EdgeType.Implements
                });

            await dbContext.SaveChangesAsync(ct);
            await dbContext.Database.ExecuteSqlRawAsync(
                """
                DELETE FROM CodeNodeSearch;
                INSERT INTO CodeNodeSearch (Id, CanonicalId, DisplayName, FullyQualifiedName, SearchText, RelativeFilePath)
                SELECT codeNode.Id, graphNode.CanonicalId, codeNode.DisplayName, codeNode.FullyQualifiedName, codeNode.SearchText, document.RelativePath
                FROM CodeNodes AS codeNode
                INNER JOIN GraphNodes AS graphNode ON graphNode.Id = codeNode.Id
                INNER JOIN Documents AS document ON document.Id = codeNode.DocumentId;
                """,
                ct);
        }
    }
}
