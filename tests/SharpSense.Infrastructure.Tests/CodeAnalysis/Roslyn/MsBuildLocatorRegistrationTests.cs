using AwesomeAssertions;
using Microsoft.Build.Locator;
using SharpSense.Infrastructure.CodeAnalysis.Roslyn;

namespace SharpSense.Infrastructure.Tests.CodeAnalysis.Roslyn;

public sealed class MsBuildLocatorRegistrationTests
{
    public sealed record CandidateSpec(
        int Version,
        string Name,
        DiscoveryType Discovery,
        string Path)
    {
        internal MsBuildInstanceCandidate ToCandidate()
            => new(Name, Path, new Version(Version, 0), Discovery);
    }

    public static TheoryData<CandidateSpec, CandidateSpec> TieBreakerCases()
        => new()
        {
            {
                new CandidateSpec(9, "Zulu", DiscoveryType.DotNetSdk, "/sdk/z"),
                new CandidateSpec(8, "Alpha", DiscoveryType.DeveloperConsole, "/sdk/a")
            },
            {
                new CandidateSpec(8, "Alpha", DiscoveryType.DotNetSdk, "/sdk/z"),
                new CandidateSpec(8, "Zulu", DiscoveryType.DeveloperConsole, "/sdk/a")
            },
            {
                new CandidateSpec(8, "Alpha", DiscoveryType.DeveloperConsole, "/sdk/z"),
                new CandidateSpec(8, "Alpha", DiscoveryType.DotNetSdk, "/sdk/a")
            },
            {
                new CandidateSpec(8, "Alpha", DiscoveryType.DotNetSdk, "/sdk/a"),
                new CandidateSpec(8, "Alpha", DiscoveryType.DotNetSdk, "/sdk/b")
            }
        };

    [Theory]
    [MemberData(nameof(TieBreakerCases))]
    public void WhenSelectingPreferredInstance_ThenAppliesEachTieBreakerInOrder(
        CandidateSpec preferredSpec,
        CandidateSpec otherSpec)
    {
        var preferred = preferredSpec.ToCandidate();
        var other = otherSpec.ToCandidate();

        var selected = MsBuildLocatorRegistration.SelectPreferredInstance([other, preferred]);

        selected.Should().Be(preferred);
    }

    [Fact]
    public void WhenNoMsBuildInstancesAreAvailable_ThenThrowsInvalidOperationException()
    {
        var act = () => MsBuildLocatorRegistration.SelectPreferredInstance([]);

        act.Should().ThrowExactly<InvalidOperationException>();
    }
}
