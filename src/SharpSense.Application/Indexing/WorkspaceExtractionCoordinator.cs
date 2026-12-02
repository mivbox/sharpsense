using FluentResults;
using Serilog;
using SharpSense.Application.Indexing.Abstractions;
using SharpSense.Application.Indexing.Models;
using SharpSense.Application.Indexing.Notifications;

namespace SharpSense.Application.Indexing;

/// <summary>
/// Owns one indexing session's successful source contributions. Language workers only
/// extract; the caller merges, embeds and publishes one complete graph before committing this cache.
/// Watch batches are supplied serially by the session; cancelling a session ends its cache lifetime.
/// </summary>
internal sealed class WorkspaceExtractionCoordinator(
    IEnumerable<ILanguageExtractor> extractors,
    IIndexingWorkspacePaths paths,
    IWorkspaceChangeFilter changeFilter) : IDisposable
{
    private static readonly ILogger _logger = Log.ForContext<WorkspaceExtractionCoordinator>();
    private readonly SemaphoreSlim _sessionGate = new(1, 1);
    private CommittedContributions? _committed;

    internal async Task<IDisposable> Acquire(CancellationToken ct)
    {
        await _sessionGate.WaitAsync(ct);

        return new SessionLease(_sessionGate);
    }

    internal async Task<Result<WorkspaceExtractionBatch>> Extract(
        string? workspaceId,
        IReadOnlyList<WorkspaceSource> sources,
        ExtractionContext context,
        CancellationToken ct,
        AnalysisOperation? analysis = null)
    {
        var key = WorkspaceExtractionReusePolicy.BuildSessionKey(workspaceId, paths.RootPath, sources);
        var previous = _committed?.Key == key &&
            WorkspaceExtractionReusePolicy.IsDocumentationOnly(context.ChangedFiles)
                ? _committed
                : null;

        // A failed extraction, merge, embedding or commit must not make a later docs edit
        // reuse contributions from before an unsuccessful code/configuration change.
        _committed = null;
        var progress = context.Progress is null ? null : new SerialProgress(context.Progress);
        var plan = WorkspaceExtractionPlan.Create(
            sources,
            extractors,
            paths,
            context with { Progress = progress });
        var contributions = new ExtractedNodes[plan.Count];
        var results = new Result<ExtractedNodes>?[plan.Count];
        using var workers = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var state = new ExtractionRunState(
            previous,
            context.ChangedFiles,
            progress,
            analysis,
            contributions,
            results,
            workers);
        var groups = plan
            .Select((step, index) => (Step: step, Index: index))
            .GroupBy(item => item.Step.Source.Kind);

        try
        {
            // Independent languages overlap even when discovery/parsing runs synchronously.
            // Each language stays serial: Roslyn and TypeScript own mutable session caches.
            // ForEachAsync joins every worker before returning, including cancellation/failure.
            await Parallel.ForEachAsync(
                groups,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = 3,
                    CancellationToken = workers.Token
                },
                (group, token) => WorkspaceExtractionReusePolicy.ExtractLanguageGroup(group, state, paths, token));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested &&
                                                 (state.WorkerFailure is not null ||
                                                     results.Any(result => result?.IsFailed == true)))
        {
            // Another language failed and cancelled its siblings. Preserve its actual errors.
        }

        ct.ThrowIfCancellationRequested();
        state.WorkerFailure?.Throw();
        var errors = results
            .Where(result => result?.IsFailed == true)
            .SelectMany(result => result!.Errors)
            .ToArray();
        if (errors.Length > 0)
        {
            return Result.Fail(errors);
        }

        TrackContributions(plan, results);
        var merged = WorkspaceGraphMerger.Merge(contributions);

        return merged.IsFailed
            ? Result.Fail(merged.Errors)
            : Result.Ok(new WorkspaceExtractionBatch(key, contributions, merged.Value));
    }

    private void TrackContributions(
        IReadOnlyList<WorkspaceExtractionStep> plan,
        Result<ExtractedNodes>?[] results)
    {
        // Keep shared change-filter dictionaries outside workers. Unfiltered semantic inputs
        // from referenced C# projects must still be tracked even when their declarations aren't selected.
        for (var index = 0; index < plan.Count; index++)
        {
            _logger.Debug(
                "Workspace source {SourceKind} '{SourcePath}': {Action}.",
                plan[index].Source.Kind,
                plan[index].Source.Path,
                results[index] is null ? "reused" : "extracted");
            if (results[index] is { IsSuccess: true } result)
            {
                changeFilter.TrackSource(plan[index].Source, result.Value);
            }
        }
    }

    internal void Commit(WorkspaceExtractionBatch batch)
    {
        _committed = new CommittedContributions(batch.Key, batch.Contributions);
    }

    public void Dispose() => _sessionGate.Dispose();
}
