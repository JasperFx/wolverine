using IntegrationTests;
using Marten;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Wolverine.Marten;

namespace MartenTests.Bugs;

// The Wolverine 7.2 release rehearsal (finding F15): `wolverine scaffold` reads whether the event store forwards appended
// events to Wolverine handlers, without starting the host, so it can say that an automation reacting to one of the
// application's own events would never run.
public class scaffold_reads_event_forwarding : PostgresqlContext
{
    private static IHost buildHost(bool? fastEventForwarding)
        => Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                if (fastEventForwarding is null) return;

                opts.Services.AddMarten(m =>
                    {
                        m.DisableNpgsqlLogging = true;
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = "scaffold_forwarding";
                    })
                    .IntegrateWithWolverine(m => m.UseFastEventForwarding = fastEventForwarding.Value);
            })
            .Build();

    [Fact]
    public void forwarding_on()
    {
        using var host = buildHost(fastEventForwarding: true);
        ScaffoldCommand.ForwardsEventsOnCommitOf(host.Services).ShouldBe(true);
    }

    [Fact]
    public void forwarding_off()
    {
        using var host = buildHost(fastEventForwarding: false);
        ScaffoldCommand.ForwardsEventsOnCommitOf(host.Services).ShouldBe(false);
    }

    [Fact]
    public void no_event_store_integration_is_not_known()
    {
        using var host = buildHost(fastEventForwarding: null);
        ScaffoldCommand.ForwardsEventsOnCommitOf(host.Services).ShouldBeNull();
    }
}
