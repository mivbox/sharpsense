using SharpSense.Application.Indexing.Notifications;

namespace SharpSense.Cli.Shared;

/// <summary>
/// Reduces serialized operation notifications into bounded, immutable presentation state.
/// A language runs its selected sources serially, so only its current/last source is retained.
/// </summary>
internal sealed class AnalysisSnapshotStore : IAnalysisNotifier
{
    private readonly Lock _gate = new();
    private AnalysisSnapshot? _snapshot;

    public AnalysisSnapshot? Snapshot
    {
        get
        {
            lock (_gate)
            {
                return _snapshot;
            }
        }
    }

    public void Notify(AnalysisNotification notification) => Apply(notification);

    /// <returns>The updated snapshot, or null for an obsolete notification.</returns>
    public AnalysisSnapshot? Apply(AnalysisNotification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        lock (_gate)
        {
            if (notification.Kind == AnalysisNotificationKind.Started)
            {
                return StartOperation(notification);
            }

            if (_snapshot is not { State: "running" } current ||
                current.OperationId != notification.OperationId ||
                notification.Sequence <= current.Sequence)
            {
                return null;
            }

            var state = ResolveNextState(notification.Kind, current.State);
            var (completedItems, totalItems) = ResolveProgressCounts(current, notification);

            _snapshot = current with
            {
                Sequence = notification.Sequence,
                State = state,
                Phase = notification.Phase ?? current.Phase,
                UpdatedAt = notification.Timestamp,
                CompletedAt = state == "running" ? null : notification.Timestamp,
                Message = Limit(notification.Message) ?? current.Message,
                CompletedItems = completedItems,
                TotalItems = totalItems,
                Sources = UpdateSources(current.Sources, notification, state),
                Diagnostics = UpdateDiagnostics(current.Diagnostics, notification),
                Summary = notification.Summary ?? current.Summary,
                LastCommittedSummary = notification.Kind == AnalysisNotificationKind.Committed
                    ? notification.Summary
                    : current.LastCommittedSummary
            };

            return _snapshot;
        }
    }

    private AnalysisSnapshot? StartOperation(AnalysisNotification notification)
    {
        // Operation starts are delivered synchronously by the serialized runner.
        // Wall-clock timestamps are for display, never for deciding operation order.
        if (_snapshot?.OperationId == notification.OperationId)
        {
            return null;
        }

        _snapshot = new AnalysisSnapshot(
            notification.OperationId,
            notification.Sequence,
            notification.OperationKind,
            "running",
            notification.Phase,
            notification.Timestamp,
            notification.Timestamp,
            null,
            Limit(notification.Message),
            null,
            null,
            [],
            [],
            null,
            _snapshot?.LastCommittedSummary);

        return _snapshot;
    }

    private static string ResolveNextState(AnalysisNotificationKind kind, string currentState)
        => kind switch
        {
            AnalysisNotificationKind.Committed => "completed",
            AnalysisNotificationKind.Ignored => "ignored",
            AnalysisNotificationKind.Failed => "failed",
            AnalysisNotificationKind.Cancelled => "cancelled",
            _ => currentState
        };

    private static IReadOnlyList<AnalysisSourceStatus> UpdateSources(
        IReadOnlyList<AnalysisSourceStatus> currentSources,
        AnalysisNotification notification,
        string state)
    {
        var sources = currentSources;
        if (notification.Source is { } source)
        {
            var existing = sources.FirstOrDefault(row => row.Kind == source.Kind);
            if (notification.Kind != AnalysisNotificationKind.SourceProgress ||
                existing is null ||
                existing.Path == source.Path && existing.State == "running")
            {
                var sourceState = notification.Kind switch
                {
                    AnalysisNotificationKind.SourceCompleted => "completed",
                    AnalysisNotificationKind.SourceReused => "reused",
                    _ => "running"
                };
                sources =
                [
                    .. sources
                        .Where(row => row.Kind != source.Kind)
                        .Append(
                            new AnalysisSourceStatus(
                                source.Kind,
                                source.Path,
                                sourceState,
                                notification.CompletedItems,
                                notification.TotalItems,
                                Limit(notification.Message)))
                        .OrderBy(row => row.Kind)
                ];
            }
        }

        if (state is "failed" or "cancelled")
        {
            sources =
            [
                .. sources
                    .Select(row => row.State == "running"
                        ? row with { State = state }
                        : row)
            ];
        }

        return sources;
    }

    private static IReadOnlyList<string> UpdateDiagnostics(
        IReadOnlyList<string> currentDiagnostics,
        AnalysisNotification notification)
    {
        if (notification.Kind is not (AnalysisNotificationKind.Diagnostic or AnalysisNotificationKind.Failed) ||
            string.IsNullOrWhiteSpace(notification.Message))
        {
            return currentDiagnostics;
        }

        var message = Limit(notification.Message)!;

        return notification.Kind == AnalysisNotificationKind.Failed
            ?
            [
                .. currentDiagnostics.Prepend(message)
                    .Distinct(StringComparer.Ordinal)
                    .Take(20)
            ]
            :
            [
                .. currentDiagnostics.Append(message)
                    .Distinct(StringComparer.Ordinal)
                    .Take(20)
            ];
    }

    private static (int? CompletedItems, int? TotalItems) ResolveProgressCounts(
        AnalysisSnapshot current,
        AnalysisNotification notification)
    {
        // Source counters belong to individual rows, not a fictitious overall percentage.
        if (notification.Kind == AnalysisNotificationKind.EmbeddingProgress)
        {
            return (notification.CompletedItems, notification.TotalItems);
        }

        return notification.Kind == AnalysisNotificationKind.PhaseChanged
            ? (null, null)
            : (current.CompletedItems, current.TotalItems);
    }

    private static string? Limit(string? text) => text is { Length: > 2000 }
        ? text[..2000]
        : text;
}
