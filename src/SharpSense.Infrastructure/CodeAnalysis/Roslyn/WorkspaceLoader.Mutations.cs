using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using SharpSense.Application.Indexing.Models;

namespace SharpSense.Infrastructure.CodeAnalysis.Roslyn;

internal sealed partial class WorkspaceLoader
{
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

            var pathToRemove = _fileSystem.Path.GetFullPath(oldPath);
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
            _fileSystem.Path.GetFileName(path),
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
}
