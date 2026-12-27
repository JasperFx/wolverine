using Shouldly;
using Wolverine.Runtime.Agents;
using Xunit;

namespace CoreTests.Runtime.Agents;

/// <summary>
///     Node persistence reads every stored restriction on every heartbeat and assignment evaluation. A row this version
///     can't read, such as a restriction type a newer node wrote during a rolling deploy, is skipped instead of failing
///     the whole read.
/// </summary>
public class reading_a_stored_agent_restriction
{
    private static readonly Guid Id = Guid.NewGuid();

    [Theory]
    [InlineData("Paused", AgentRestrictionType.Paused)]
    [InlineData("Pinned", AgentRestrictionType.Pinned)]
    [InlineData("paused", AgentRestrictionType.Paused)]
    public void a_known_type_is_read(string stored, AgentRestrictionType expected)
    {
        var restriction = AgentRestriction.TryRead(Id, "fake://one", stored, 3).ShouldNotBeNull();

        restriction.ShouldBe(new AgentRestriction(Id, new Uri("fake://one"), expected, 3));
    }

    [Theory]
    [InlineData("SomethingNewer")]
    [InlineData("17")]
    [InlineData("")]
    [InlineData(null)]
    public void a_type_this_version_does_not_know_is_skipped(string? stored)
    {
        AgentRestriction.TryRead(Id, "fake://one", stored, 0).ShouldBeNull();
    }

    [Theory]
    [InlineData("not a uri")]
    [InlineData("")]
    [InlineData(null)]
    public void an_agent_uri_that_does_not_parse_is_skipped(string? stored)
    {
        AgentRestriction.TryRead(Id, stored, "Paused", 0).ShouldBeNull();
    }
}
