using AwesomeAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;
using SharpSense.Application.Trace.GetCognitiveContext.Models;
using SharpSense.Application.Trace.Models;
using SharpSense.Infrastructure.Persistence;
using SharpSense.Infrastructure.Persistence.Records;
using SharpSense.Infrastructure.Tests.TestData;
using SharpSense.Infrastructure.Trace;
using System.Data.Common;

namespace SharpSense.Infrastructure.Tests.Trace;

public sealed class CognitiveContextConcurrencyTests
{
    [Fact]
    public async Task WhenWriterCommitsDuringInvestigation_ThenRevisionAndEvidenceStayInOneSnapshot()
    {
        var directory = Directory.CreateTempSubdirectory("sharpsense-investigation-");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(directory.FullName, "index.db"),
            Pooling = false
        }.ToString();
        var writerOptions = new DbContextOptionsBuilder<SharpSenseDbContext>()
            .UseSqlite(connectionString)
            .Options;
        var pause = new PauseBeforeLeads();
        const int anchorId = KnowledgeGraphFixture.TargetNodeId;
        const int callerId = KnowledgeGraphFixture.DirectCallerNodeId;
        try
        {
            await using var writer = new SharpSenseDbContext(writerOptions);
            await writer.Database.EnsureCreatedAsync(ct);
            await writer.Database.ExecuteSqlRawAsync("PRAGMA journal_mode = WAL", ct);
            await KnowledgeGraphFixture.Seed(writer, ct);
            writer.IndexRunState.Add(new IndexRunStateRecord { GraphRevision = "before" });
            writer.DependencyEdges.Add(
                new DependencyEdgeRecord
                {
                    CallerNodeId = callerId,
                    CalleeNodeId = anchorId,
                    EdgeType = Domain.KnowledgeGraph.Enums.EdgeType.Implements
                });
            await writer.SaveChangesAsync(ct);
            var readerOptions = new DbContextOptionsBuilder<SharpSenseDbContext>()
                .UseSqlite(connectionString)
                .AddInterceptors(pause)
                .Options;
            var factory = new Mock<IDbContextFactory<SharpSenseDbContext>>();
            factory.Setup(candidate => candidate.CreateDbContextAsync(ct))
                .ReturnsAsync(() => new SharpSenseDbContext(readerOptions));
            var repository = new CognitiveContextRepository(factory.Object);
            var read = repository.GetCognitiveContext(
                new GetCognitiveContextQuery(anchorId, TraceDirection.Caller),
                ct);

            try
            {
                await pause.Reached.Task.WaitAsync(ct);
                await using var replacement = await writer.Database.BeginTransactionAsync(ct);
                await writer.GraphNodes.Where(node => node.Id == callerId).ExecuteDeleteAsync(ct);
                await writer.IndexRunState.ExecuteUpdateAsync(
                    properties => properties.SetProperty(state => state.GraphRevision, "after"),
                    ct);
                await replacement.CommitAsync(ct);
            }
            finally
            {
                pause.Continue.TrySetResult();
            }

            var result = await read;

            result.IsSuccess.Should().BeTrue();
            result.Value.GraphRevision.Should().Be("before");
            result.Value.Reached.Should().ContainKey(callerId);
            result.Value.Contracts!.Sample.Should().ContainSingle(lead => lead.SourceId == callerId);
            result.Value.Symbols.Should().Contain(symbol => symbol.NodeId == callerId);
            (await writer.GraphNodes.AnyAsync(node => node.Id == callerId, ct)).Should().BeFalse();
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class PauseBeforeLeads : DbCommandInterceptor
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("'Implements'", StringComparison.Ordinal) && Reached.TrySetResult())
            {
                await Continue.Task.WaitAsync(cancellationToken);
            }

            return result;
        }
    }
}
