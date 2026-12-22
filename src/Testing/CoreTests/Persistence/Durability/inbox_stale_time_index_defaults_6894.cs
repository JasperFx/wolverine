using Shouldly;
using Xunit;

namespace CoreTests.Persistence.Durability;

/// <summary>
/// GH-6894. The relational stores create the inbox stale index by default only under ServerlessWithOutbox, whose
/// durability pass reads through it. An explicit setting always wins, and RestoreV6Defaults() leaves it out
/// </summary>
public class inbox_stale_time_index_defaults_6894
{
    [Fact]
    public void on_by_default_only_under_serverless_with_outbox()
    {
        foreach (var mode in Enum.GetValues<DurabilityMode>())
        {
            new DurabilitySettings { Mode = mode }.ProvisionInboxStaleTimeIndex
                .ShouldBe(mode == DurabilityMode.ServerlessWithOutbox, mode.ToString());
        }
    }

    [Fact]
    public void an_explicit_value_wins_in_any_mode()
    {
        new DurabilitySettings { Mode = DurabilityMode.Balanced, ProvisionInboxStaleTimeIndex = true }
            .ProvisionsIncomingStaleTimeIndex.ShouldBeTrue();

        new DurabilitySettings { Mode = DurabilityMode.ServerlessWithOutbox, ProvisionInboxStaleTimeIndex = false }
            .ProvisionsIncomingStaleTimeIndex.ShouldBeFalse();
    }

    [Fact]
    public void restoring_the_v6_defaults_leaves_it_out_unless_set()
    {
        var options = new WolverineOptions();
        options.Durability.Mode = DurabilityMode.ServerlessWithOutbox;
        options.RestoreV6Defaults();

        options.Durability.ProvisionInboxStaleTimeIndex.ShouldBeFalse();

        options.Durability.ProvisionInboxStaleTimeIndex = true;
        options.Durability.ProvisionsIncomingStaleTimeIndex.ShouldBeTrue();
    }

    [Fact]
    public void never_without_the_timestamp_column()
    {
        // No InboxStaleTime outside ServerlessWithOutbox under the 6.x layout, so no timestamp column to index
        new DurabilitySettings
            {
                Mode = DurabilityMode.Balanced, AlwaysProvisionOptionalSchemaObjects = false, InboxStaleTime = null,
                ProvisionInboxStaleTimeIndex = true
            }
            .ProvisionsIncomingStaleTimeIndex.ShouldBeFalse();
    }
}
