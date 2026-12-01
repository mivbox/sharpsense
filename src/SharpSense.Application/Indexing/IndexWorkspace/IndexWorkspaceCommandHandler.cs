using FluentResults;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SharpSense.Application.GraphStats.Abstractions;
using SharpSense.Application.Indexing.Abstractions;
using SharpSense.Application.Indexing.IndexWorkspace.Models;
using SharpSense.Application.Indexing.Models;
using SharpSense.Application.Indexing.Notifications;
using SharpSense.Application.Shared.Abstractions;
using SharpSense.Application.Shared.Diagnostics;
using SharpSense.Application.Shared.Errors;
using SharpSense.Application.Shared.Models;
using SharpSense.Application.Shared.Options;
using SharpSense.Domain.KnowledgeGraph.Enums;

namespace SharpSense.Application.Indexing.IndexWorkspace;

internal sealed class IndexWorkspaceCommandHandler(
    IEmbeddingGenerator embeddingGenerator,
    IKnowledgeGraphRepository knowledgeGraphRepository,
    IIndexingWorkspacePaths workspacePaths,
    IOptions<WorkspaceExecutionOptions> executionOptions,
    WorkspaceExtractionCoordinator workspaceExtraction,
    IIndexRunStore indexRunStore,
    ILogger<IndexWorkspaceCommandHandler> logger)
    : ICommandHandler<IndexWorkspaceCommand, Result<IndexWorkspaceOutcome>>
{
    private readonly WorkspaceExecutionOptions _options = executionOptions.Value;

    public async Task<Result<IndexWorkspaceOutcome>> Handle(IndexWorkspaceCommand command, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);

        var operationKind = command.ChangedFiles is null
            ? AnalysisOperationKind.Full
            : AnalysisOperationKind.Incremental;
        var analysis = command.Notifier is null
            ? null
            : new AnalysisOperation(command.Notifier, operationKind);

        if (_options.WorkspaceSources.Count == 0)
        {
            analysis?.Failed(
                "Workspace has no selected sources. Add projects, TypeScript sources, or documentation before indexing.");

            return Result.Fail(
                new ServiceError(
                    ServiceErrorCode.FailedPrecondition,
                    "Workspace has no selected sources. Add projects, TypeScript sources, or documentation before indexing."));
        }

        var absoluteTargetPath = workspacePaths.RootPath;

        using var trace = SharpSenseTraceSpan.Start("index.workspace");
        trace.AddTag("target.path", absoluteTargetPath);
        trace.AddTag("repository.root", workspacePaths.RootPath);
        trace.AddTag("index.include_embeddings", !_options.SkipEmbeddings);
        await using var run = new IndexingRunDiagnostics(
            indexRunStore,
            command.ChangedFiles is null ? "full" : "incremental",
            absoluteTargetPath,
            logger);

        try
        {
            analysis?.Phase(AnalysisPhase.Discovery, "Preparing workspace sources...");
            using var extractionLease = await workspaceExtraction.Acquire(ct);
            var extractionResult = await ExtractWorkspace(
                command,
                absoluteTargetPath,
                run,
                analysis,
                trace,
                ct);
            if (extractionResult.IsFailed)
            {
                return Result.Fail(extractionResult.Errors);
            }

            return await EmbedAndPersistWorkspace(command, extractionResult.Value, run, analysis, trace, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            trace.SetError();
            run.Cancelled();
            analysis?.Cancelled();

            return Result.Fail(
                new ServiceError(
                    ServiceErrorCode.FailedPrecondition,
                    $"Indexing of '{absoluteTargetPath}' was cancelled."));
        }
        catch (Exception exception)
        {
            trace.RecordExceptionAndErrorStatus(exception);
            run.Failed(exception);
            analysis?.Failed(exception.Message);

            return Result.Fail(
                new ServiceError(
                    ServiceErrorCode.InternalError,
                    $"Indexing of '{absoluteTargetPath}' failed: {exception.Message}"));
        }
    }

    private async Task<Result<IndexWorkspaceOutcome>> EmbedAndPersistWorkspace(
        IndexWorkspaceCommand command,
        WorkspaceExtractionBatch workspaceBatch,
        IndexingRunDiagnostics run,
        AnalysisOperation? analysis,
        SharpSenseTraceSpan trace,
        CancellationToken ct)
    {
        var extractedNodes = await PopulateEmbeddings(command, workspaceBatch.Graph, run, analysis, ct);
        var documentNodeCount =
            extractedNodes.CodeNodes.Count(static codeNode => codeNode.NodeType == NodeType.Document);

        analysis?.Phase(AnalysisPhase.Persistence, "Saving graph...");
        command.Progress?.Report(
            new IndexingProgress(
                "Persisting index...",
                extractedNodes.Projects.Count,
                extractedNodes.Projects.Count));

        using (run.Measure("persistence"))
        {
            await knowledgeGraphRepository.ReplaceWorkspace(extractedNodes, ct);
        }

        workspaceExtraction.Commit(workspaceBatch);
        run.Succeeded();
        analysis?.Committed(extractedNodes);
        RecordGraphTags(trace, extractedNodes, documentNodeCount);

        return Result.Ok(
            new IndexWorkspaceOutcome(
                ProjectsIndexed: extractedNodes.Projects.Count,
                CodeNodesPersisted: extractedNodes.CodeNodes.Count,
                DependencyEdgesPersisted: extractedNodes.Edges.Count,
                DocumentNodesPersisted: documentNodeCount));
    }

    private async Task<Result<WorkspaceExtractionBatch>> ExtractWorkspace(
        IndexWorkspaceCommand command,
        string absoluteTargetPath,
        IndexingRunDiagnostics run,
        AnalysisOperation? analysis,
        SharpSenseTraceSpan trace,
        CancellationToken ct)
    {
        using var extractActivity = SharpSenseTraceSpan.Start("index.extract");
        Result<WorkspaceExtractionBatch> extractionResult;
        using (run.Measure("extraction"))
        {
            analysis?.Phase(AnalysisPhase.Extraction, "Analyzing workspace sources...");
            var context = new ExtractionContext(absoluteTargetPath, command.Progress, command.ChangedFiles);
            extractionResult = await workspaceExtraction.Extract(
                _options.WorkspaceId,
                _options.WorkspaceSources,
                context,
                ct,
                analysis);
        }

        if (extractionResult.IsFailed)
        {
            ct.ThrowIfCancellationRequested();
            trace.SetError();
            run.Failed(extractionResult.Errors);
            analysis?.Failed(
                string.Join(
                    Environment.NewLine,
                    extractionResult.Errors.Take(20)
                        .Select(error => error.Message)));

            return Result.Fail(extractionResult.Errors);
        }

        var extractedNodes = extractionResult.Value.Graph;
        run.Extracted(extractedNodes);
        analysis?.Diagnostics(extractedNodes.Diagnostics);
        var documentNodeCount =
            extractedNodes.CodeNodes.Count(static codeNode => codeNode.NodeType == NodeType.Document);
        RecordGraphTags(extractActivity, extractedNodes, documentNodeCount);

        return extractionResult;
    }

    private async Task<ExtractedNodes> PopulateEmbeddings(
        IndexWorkspaceCommand command,
        ExtractedNodes extractedNodes,
        IndexingRunDiagnostics run,
        AnalysisOperation? analysis,
        CancellationToken ct)
    {
        if (extractedNodes.CodeNodes.Count == 0)
        {
            return extractedNodes;
        }

        using var embeddingTiming = run.Measure("embeddings");
        analysis?.Phase(
            AnalysisPhase.Embeddings,
            _options.SkipEmbeddings
                ? "Reusing available embeddings..."
                : "Preparing embeddings...");
        if (!_options.SkipEmbeddings)
        {
            var projectCount = extractedNodes.Projects.Count;
            command.Progress?.Report(new IndexingProgress("Embedding phase...", projectCount, projectCount));
        }

        var persistedCodeNodes = _options.DisableEmbeddingCache
            ? []
            : await knowledgeGraphRepository.GetPersistedCodeNodes(ct);
        var populatedEmbeddings = await CodeNodeEmbeddingCoordinator.Populate(
            extractedNodes.CodeNodes,
            persistedCodeNodes,
            _options,
            embeddingGenerator,
            analysis?.EmbeddingProgress(command.EmbeddingProgress) ?? command.EmbeddingProgress,
            ct);
        run.Embeddings(populatedEmbeddings.ReusedCount, populatedEmbeddings.GeneratedCount);
        analysis?.Embeddings(populatedEmbeddings.ReusedCount, populatedEmbeddings.GeneratedCount);

        return extractedNodes with { CodeNodes = populatedEmbeddings.CodeNodes };
    }

    private static void RecordGraphTags(
        SharpSenseTraceSpan activity,
        ExtractedNodes extractedNodes,
        int documentNodeCount)
    {
        activity.AddTag("index.project.count", extractedNodes.Projects.Count);
        activity.AddTag("index.code_node.count", extractedNodes.CodeNodes.Count);
        activity.AddTag("index.document_node.count", documentNodeCount);
        activity.AddTag("index.dependency.count", extractedNodes.Edges.Count);
        activity.AddTag("index.diagnostic.count", extractedNodes.Diagnostics.Count);
    }
}
