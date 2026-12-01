using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Polly;
using Polly.Retry;
using Serilog;
using SharpSense.Application.Indexing.Models;
using System.Collections.Concurrent;
using System.IO.Abstractions;

namespace SharpSense.Infrastructure.CodeAnalysis.Roslyn;

internal sealed class WorkspaceDocumentMutator(IFileSystem fileSystem)
{
    private static readonly ILogger _logger = Log.ForContext<WorkspaceDocumentMutator>();

    private static readonly ResiliencePipeline<SourceText> _documentReadPipeline =
        new ResiliencePipelineBuilder<SourceText>()
            .AddRetry(
                new RetryStrategyOptions<SourceText>
                {
                    ShouldHandle = new PredicateBuilder<SourceText>()
                        .Handle<IOException>()
                        .Handle<UnauthorizedAccessException>(),
                    MaxRetryAttempts = 5,
                    Delay = TimeSpan.FromMilliseconds(25),
                    BackoffType = DelayBackoffType.Exponential
                })
            .Build();

    public static bool IsStructuralChange(WorkspaceFileChange change)
        => change.GetAffectedPaths()
            .Any(CSharpIndexingPathRules.IsConfigurationPath);

    public async Task<Solution?> TryApplyChanges(
        WorkspaceSession session,
        IReadOnlyList<WorkspaceFileChange> changedFiles,
        string normalizedTargetPath,
        CancellationToken ct)
    {
        var readResults = await ReadDocumentMutations(changedFiles, normalizedTargetPath, ct);

        return ApplyFileMutations(session, session.ActiveSolution, changedFiles, readResults);
    }

    private async Task<(WorkspaceFileChange File, string Path, SourceText? Text)[]> ReadDocumentMutations(
        IReadOnlyList<WorkspaceFileChange> changedFiles,
        string normalizedTargetPath,
        CancellationToken ct)
    {
        var mutations = changedFiles
            .Where(static f => f.ActionType is not WorkspaceFileChangeAction.Deleted)
            .ToList();
        var readResults = new ConcurrentBag<(WorkspaceFileChange File, string Path, SourceText? Text)>();

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = Environment.ProcessorCount,
            CancellationToken = ct
        };

        await Parallel.ForEachAsync(
            mutations,
            parallelOptions,
            async (file, token) =>
            {
                var path = fileSystem.Path.GetFullPath(file.GetCurrentPath()!);
                var text = await ReadDocumentText(path, normalizedTargetPath, token);
                readResults.Add((File: file, Path: path, Text: text));
            });

        return readResults.ToArray();
    }

    private async Task<SourceText?> ReadDocumentText(
        string absoluteFilePath,
        string normalizedTargetPath,
        CancellationToken ct)
    {
        try
        {
            return await _documentReadPipeline.ExecuteAsync(
                async cancellationToken =>
                {
                    var documentContents = await fileSystem.File.ReadAllTextAsync(absoluteFilePath, cancellationToken);

                    return SourceText.From(documentContents);
                },
                ct);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.Warning(
                exception,
                "Workspace loader fell back to reloading target {TargetPath} after incremental document read failed for {DocumentPath}.",
                normalizedTargetPath,
                absoluteFilePath);

            return null;
        }
    }

    private Solution? ApplyFileMutations(
        WorkspaceSession session,
        Solution currentSolution,
        IReadOnlyList<WorkspaceFileChange> changedFiles,
        (WorkspaceFileChange File, string Path, SourceText? Text)[] readResults)
    {
        var updatedSolution = ApplyDeletions(session, currentSolution, changedFiles);
        if (updatedSolution is null)
        {
            return null;
        }

        foreach (var result in readResults)
        {
            if (result.Text is null)
            {
                return null;
            }

            updatedSolution = result.File.ActionType switch
            {
                WorkspaceFileChangeAction.Modified => ApplyModification(
                    session,
                    updatedSolution,
                    result.Path,
                    result.Text),
                WorkspaceFileChangeAction.Added => ApplyAddition(session, updatedSolution, result.Path, result.Text),
                _ => updatedSolution
            };
            if (updatedSolution is null)
            {
                return null;
            }
        }

        return updatedSolution;
    }

    private Solution? ApplyDeletions(
        WorkspaceSession session,
        Solution solution,
        IReadOnlyList<WorkspaceFileChange> changedFiles)
    {
        var updatedSolution = solution;
        foreach (var oldPath in changedFiles
                     .Where(static f => f.ActionType is WorkspaceFileChangeAction.Deleted)
                     .Select(static change => change.OldPath))
        {
            if (string.IsNullOrWhiteSpace(oldPath))
            {
                return null;
            }

            var pathToRemove = fileSystem.Path.GetFullPath(oldPath);
            if (!session.DocumentIndex.Remove(pathToRemove, out var documentIds) || documentIds.Count == 0)
            {
                return null;
            }

            updatedSolution = documentIds.Aggregate(updatedSolution, (current, id) => current.RemoveDocument(id));
        }

        return updatedSolution;
    }

    private static Solution? ApplyModification(
        WorkspaceSession session,
        Solution solution,
        string path,
        SourceText text)
    {
        if (!session.DocumentIndex.TryGetValue(path, out var documentIds) || documentIds.Count == 0)
        {
            return null;
        }

        var updatedSolution = solution;
        foreach (var id in documentIds)
        {
            updatedSolution = updatedSolution.WithDocumentText(id, text, PreservationMode.PreserveIdentity);
        }

        return updatedSolution;
    }

    private Solution? ApplyAddition(
        WorkspaceSession session,
        Solution solution,
        string path,
        SourceText text)
    {
        var projectId = FindOwningProjectId(solution, path);
        if (projectId is null)
        {
            return null;
        }

        var documentId = DocumentId.CreateNewId(projectId);
        var updatedSolution = solution.AddDocument(
            documentId,
            fileSystem.Path.GetFileName(path),
            text,
            filePath: path);

        if (!session.DocumentIndex.TryGetValue(path, out var ids))
        {
            ids = [];
            session.DocumentIndex[path] = ids;
        }

        ids.Add(documentId);

        return updatedSolution;
    }

    private ProjectId? FindOwningProjectId(Solution solution, string absoluteFilePath)
    {
        var fileDirectory = fileSystem.Path.GetDirectoryName(absoluteFilePath);
        if (string.IsNullOrWhiteSpace(fileDirectory))
        {
            return null;
        }

        var bestMatch = solution.Projects
            .Where(static p => !string.IsNullOrWhiteSpace(p.FilePath))
            .Select(p => new
            {
                Project = p,
                Directory = fileSystem.Path.GetDirectoryName(p.FilePath)!
            })
            .Where(p => absoluteFilePath.StartsWith(p.Directory, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(static p => p.Directory.Length)
            .FirstOrDefault();

        return bestMatch?.Project.Id;
    }
}
