using AwesomeAssertions;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace SharpSense.IntegrationTests;

public sealed partial class UiCommandIntegrationTests
{
    [Fact]
    public async Task WhenInvestigatingATraceAnchor_ThenRequiresTheSameIndexedDeclaration()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await UiHost.Start(ct);
        var request = new
        {
            nodeId = 200,
            expectedAnchorCanonicalId = UiCommandTestDatabase.CallerCanonicalId,
            direction = "CALLEE",
            maxDepth = 1
        };

        using var matched = await host.Client.PostAsJsonAsync("/api/tools/cognitive-context", request, ct);
        using var mismatched = await host.Client.PostAsJsonAsync(
            "/api/tools/cognitive-context",
            request with { expectedAnchorCanonicalId = UiCommandTestDatabase.CalleeCanonicalId },
            ct);
        using var missing = await host.Client.PostAsJsonAsync(
            "/api/tools/cognitive-context",
            request with { nodeId = 99999 },
            ct);
        using var invalid = await host.Client.PostAsJsonAsync(
            "/api/tools/cognitive-context",
            request with { maxDepth = 11 },
            ct);

        matched.StatusCode.Should().Be(HttpStatusCode.OK, await matched.Content.ReadAsStringAsync(ct));
        using var brief = JsonDocument.Parse(await matched.Content.ReadAsStringAsync(ct));
        brief.RootElement.GetProperty("reach").GetProperty("direct").GetInt32().Should().Be(1);
        brief.RootElement.GetProperty("coverage").GetProperty("dataFlow").GetString().Should().Be("Not analyzed");
        mismatched.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await mismatched.Content.ReadAsStringAsync(ct)).Should().Contain("Run Trace again");
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
