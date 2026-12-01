using SharpSense.Application.GraphStats.Models;
using System.Text.Json;

namespace SharpSense.Infrastructure.GraphStats;

internal static class IndexRunSerialization
{
    internal const int MaximumJsonLength = 524_288;
    private static readonly JsonSerializerOptions _jsonOptions = new(JsonSerializerDefaults.Web);

    public static string Serialize(IndexRunSummary run)
        => JsonSerializer.Serialize(Bound(run), _jsonOptions);

    public static IndexRunSummary? Deserialize(string? json)
    {
        if (json is null)
        {
            return null;
        }

        if (json.Length > MaximumJsonLength)
        {
            throw new JsonException("Stored index history exceeds its size limit.");
        }

        var run = JsonSerializer.Deserialize<IndexRunSummary>(json, _jsonOptions) ??
            throw new JsonException("Stored index history is empty.");

        if (!HasValidCoreFields(run) || !HasValidPhases(run.Phases) || !HasValidDiagnostics(run.Diagnostics))
        {
            throw new JsonException("Stored index history has invalid fields.");
        }

        return Bound(run);
    }

    private static bool HasValidCoreFields(IndexRunSummary run)
        => run.Outcome is "succeeded" or "failed" or "cancelled" &&
            run.Kind is "full" or "incremental" &&
            !string.IsNullOrWhiteSpace(run.Scope) &&
            run.CompletedAt >= run.StartedAt &&
            double.IsFinite(run.DurationMs) &&
            run.DurationMs >= 0;

    private static bool HasValidPhases(IReadOnlyList<IndexPhaseTiming>? phases)
        => phases is null ||
            phases.All(static phase =>
                phase is not null &&
                phase.Name is not null &&
                double.IsFinite(phase.DurationMs) &&
                phase.DurationMs >= 0);

    private static bool HasValidDiagnostics(IReadOnlyList<IndexDiagnostic>? diagnostics)
        => diagnostics is null ||
            diagnostics.All(static diagnostic =>
                diagnostic is not null &&
                diagnostic.Code is not null &&
                diagnostic.Severity is not null &&
                diagnostic.Message is not null);

    private static IndexRunSummary Bound(IndexRunSummary run)
        => run with
        {
            Scope = Limit(run.Scope, 512),
            Phases = (run.Phases ?? [])
            .Take(16)
            .Select(phase => phase with { Name = Limit(phase.Name, 64) })
            .ToArray(),
            Diagnostics = BoundDiagnostics(run.Diagnostics ?? [])
        };

    private static int DiagnosticSortOrder(IndexDiagnostic diagnostic)
        => diagnostic switch
        {
            { Severity: "error" } => 0,
            { Code: "index-cancelled" } => 1,
            _ => 2
        };

    private static string Limit(string value, int length)
        => value.Length <= length ? value : value[..(length - 1)] + "…";

    private static IReadOnlyList<IndexDiagnostic> BoundDiagnostics(IReadOnlyList<IndexDiagnostic> diagnostics)
    {
        var retainedCount = diagnostics.Count > 20 ? 19 : 20;
        var bounded = diagnostics
            .OrderBy(static diagnostic => DiagnosticSortOrder(diagnostic))
            .Take(retainedCount)
            .Select(diagnostic => diagnostic with
            {
                Code = Limit(diagnostic.Code, 64),
                Severity = Limit(diagnostic.Severity, 16),
                Message = Limit(diagnostic.Message, 1024),
                FilePath = diagnostic.FilePath is null ? null : Limit(diagnostic.FilePath, 512),
                Suggestion = diagnostic.Suggestion is null ? null : Limit(diagnostic.Suggestion, 512)
            })
            .ToList();

        if (diagnostics.Count > 20)
        {
            bounded.Add(
                new IndexDiagnostic(
                    "diagnostics-truncated",
                    "info",
                    $"{diagnostics.Count - retainedCount} additional diagnostics were omitted from this bounded report."));
        }

        return bounded;
    }
}
