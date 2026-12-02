using FluentResults;
using SharpSense.Application.Indexing.Abstractions;
using SharpSense.Application.Indexing.Models;
using SharpSense.Application.Indexing.Notifications;
using SharpSense.Application.Shared.Models;
using System.Runtime.ExceptionServices;
using System.Text.Json;

namespace SharpSense.Application.Indexing;

internal sealed record CommittedContributions(string Key, IReadOnlyList<ExtractedNodes> Contributions);

internal sealed class ExtractionRunState(
    CommittedContributions? previous,
    IReadOnlyList<WorkspaceFileChange>? changedFiles,
    IProgress<IndexingProgress>? progress,
    AnalysisOperation? analysis,
    ExtractedNodes[] contributions,
    Result<ExtractedNodes>?[] results,
    CancellationTokenSource workers)
{
    private ExceptionDispatchInfo? _workerFailure;

    public CommittedContributions? Previous => previous;

    public IReadOnlyList<WorkspaceFileChange>? ChangedFiles => changedFiles;

    public IProgress<IndexingProgress>? Progress => progress;

    public AnalysisOperation? Analysis => analysis;

    public ExtractedNodes[] Contributions => contributions;

    public Result<ExtractedNodes>?[] Results => results;

    public CancellationTokenSource Workers => workers;

    public ExceptionDispatchInfo? WorkerFailure => Volatile.Read(ref _workerFailure);

    public void TryRecordFailure(ExceptionDispatchInfo failure)
        => Interlocked.CompareExchange(ref _workerFailure, failure, null);
}

internal sealed class SessionLease(SemaphoreSlim gate) : IDisposable
{
    public void Dispose() => gate.Release();
}

internal sealed class SerialProgress(IProgress<IndexingProgress> progress) : IProgress<IndexingProgress>
{
    private readonly Lock _gate = new();

    public void Report(IndexingProgress value)
    {
        lock (_gate)
        {
            progress.Report(value);
        }
    }
}

internal static class WorkspaceExtractionReusePolicy
{
    public static string BuildSessionKey(
        string? workspaceId,
        string rootPath,
        IReadOnlyList<WorkspaceSource> sources)
        => JsonSerializer.Serialize(
            new
            {
                workspaceId,
                RootPath = rootPath,
                sources
            });

    public static async ValueTask ExtractLanguageGroup(
        IGrouping<WorkspaceSourceKind, (WorkspaceExtractionStep Step, int Index)> group,
        ExtractionRunState state,
        IIndexingWorkspacePaths paths,
        CancellationToken token)
    {
        try
        {
            foreach (var (step, index) in group)
            {
                token.ThrowIfCancellationRequested();
                var source = new AnalysisSource(step.Source.Kind, step.Source.Path);
                if (state.Previous is not null &&
                    CanReuse(step, state.Previous.Contributions[index], state.ChangedFiles!, paths))
                {
                    state.Contributions[index] = state.Previous.Contributions[index];
                    state.Progress?.Report(
                        new IndexingProgress(
                            $"Reusing {step.Source.Kind} source '{step.Source.Path}'...",
                            0,
                            1));
                    state.Analysis?.SourceCompleted(source, reused: true);
                    continue;
                }

                state.Analysis?.SourceStarted(source);
                var result = await step.Extractor.Extract(
                    step.Context with
                    {
                        Progress = state.Analysis?.SourceProgress(source, step.Context.Progress) ??
                        step.Context.Progress
                    },
                    token);
                state.Results[index] = result;
                if (result.IsFailed)
                {
                    await state.Workers.CancelAsync();

                    return;
                }

                state.Contributions[index] = Normalize(
                    WorkspaceExtractionPlan.SelectEmittedProjects(step, result.Value, paths),
                    paths);
                state.Analysis?.SourceCompleted(source);
            }
        }
        catch (Exception exception)
        {
            if (exception is not OperationCanceledException || !token.IsCancellationRequested)
            {
                state.TryRecordFailure(ExceptionDispatchInfo.Capture(exception));
            }

            await state.Workers.CancelAsync();
            throw;
        }
    }

    public static bool CanReuse(
        WorkspaceExtractionStep step,
        ExtractedNodes contribution,
        IReadOnlyList<WorkspaceFileChange> changes,
        IIndexingWorkspacePaths paths)
    {
        if (step.Source.Kind == WorkspaceSourceKind.Markdown || !contribution.CanReuseForDocumentationChanges)
        {
            return false;
        }

        // A new/renamed Markdown file could match an AdditionalFiles glob that had no
        // previous matches. Reevaluate C# rather than guessing MSBuild's item membership.
        if (step.Source.Kind == WorkspaceSourceKind.CSharp &&
            changes
                .Any(change => change.ActionType is WorkspaceFileChangeAction.Added or
                    WorkspaceFileChangeAction.Renamed))
        {
            return false;
        }

        var inputs = (contribution.InputPaths ?? [])
            .Select(path => paths.TryToRepositoryRelativePath(path, out var relativePath) ? relativePath : null)
            .OfType<string>()
            // Declared MSBuild paths can differ in casing from native watcher paths on
            // case-insensitive macOS volumes. Extra invalidation is safe on other volumes.
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return changes
            .SelectMany(change => change.GetAffectedPaths())
            .All(path => paths.TryToRepositoryRelativePath(
                    path,
                    out var relativePath) &&
                !inputs.Contains(relativePath));
    }

    public static bool IsDocumentationOnly(IReadOnlyList<WorkspaceFileChange>? changes)
        => changes is { Count: > 0 } &&
            changes.All(change =>
                change.ActionType is WorkspaceFileChangeAction.Added or
                    WorkspaceFileChangeAction.Modified or
                    WorkspaceFileChangeAction.Deleted or
                    WorkspaceFileChangeAction.Renamed &&
                change.GetAffectedPaths()
                    .Any() &&
                change.GetAffectedPaths()
                    .All(path =>
                        Path.GetExtension(path)
                            .ToLowerInvariant() is ".md" or ".markdown" or ".mdown" or ".mkd"));

    public static ExtractedNodes Normalize(ExtractedNodes contribution, IIndexingWorkspacePaths paths)
        => contribution with
        {
            Projects =
            [
                .. contribution.Projects
                    .Select(project => project with
                    {
                        RelativeFilePath = paths.ToRepositoryRelativePath(project.RelativeFilePath)
                    })
            ],
            CodeNodes =
            [
                .. contribution.CodeNodes
                    .Select(node => node with
                    {
                        RelativeFilePath = paths.ToRepositoryRelativePath(node.RelativeFilePath)
                    })
            ],
            Edges = [.. contribution.Edges],
            Diagnostics = [.. contribution.Diagnostics],
            InputPaths = contribution.InputPaths is null ? null : [.. contribution.InputPaths]
        };
}
