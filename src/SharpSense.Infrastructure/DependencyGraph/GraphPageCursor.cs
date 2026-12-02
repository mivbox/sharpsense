using SharpSense.Application.DependencyGraph.Models;
using SharpSense.Domain.KnowledgeGraph.Enums;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SharpSense.Infrastructure.DependencyGraph;

internal sealed record GraphPageCursor(
    string Workspace,
    string Scope,
    string Revision,
    string Kind,
    int Phase = 0,
    int NodeId = 0,
    int CallerId = 0,
    int CalleeId = 0,
    string EdgeType = "")
{
    public string Encode()
        => Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(this))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    public static string ScopeHash(IEnumerable<int> directoryIds)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join(',', directoryIds))));

    public static GraphPageCursor? Decode(
        string? value,
        string? revision,
        string workspace,
        string scope,
        string kind)
    {
        if (value is null)
        {
            return null;
        }

        try
        {
            if (!IsValidBase64UrlToken(value))
            {
                throw new FormatException();
            }

            var encoded = value.Replace('-', '+')
                .Replace('_', '/');
            encoded = encoded.PadRight((encoded.Length + 3) / 4 * 4, '=');
            var cursor = JsonSerializer.Deserialize<GraphPageCursor>(Convert.FromBase64String(encoded));
            if (cursor is null ||
                !MatchesExpectedContext(cursor, workspace, scope, kind) ||
                !HasValidBounds(cursor, kind))
            {
                throw new FormatException();
            }

            if (revision is not null && revision != cursor.Revision)
            {
                throw new GraphRevisionChangedException();
            }

            return cursor;
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            throw new ArgumentException(
                "Graph cursor is invalid or belongs to another workspace, scope, or page type.",
                nameof(value),
                exception);
        }
    }

    private static bool IsValidBase64UrlToken(string value)
        => value.Length is > 0 and <= 2_048 &&
            value.All(static character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');

    private static bool MatchesExpectedContext(
        GraphPageCursor cursor,
        string workspace,
        string scope,
        string kind)
        => cursor.Workspace == workspace &&
            cursor.Scope == scope &&
            cursor.Kind == kind &&
            !string.IsNullOrWhiteSpace(cursor.Revision);

    private static bool HasValidBounds(GraphPageCursor cursor, string kind)
        => cursor.Phase is >= 0 and <= 1 &&
            cursor.NodeId >= 0 &&
            cursor.CallerId >= 0 &&
            cursor.CalleeId >= 0 &&
            (kind != "edges" || IsValidEdgeType(cursor.EdgeType));

    private static bool IsValidEdgeType(string edgeType)
        => Enum.TryParse<EdgeType>(edgeType, out var type) &&
            Enum.IsDefined(type) &&
            edgeType == type.ToString();
}
