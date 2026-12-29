using Bobcat;
using IntegrationTests;
using JasperFx.Core;
using Marten;
using Microsoft.Extensions.Hosting;
using Wolverine.ErrorHandling;
using Wolverine.Kafka;
using Wolverine.Marten;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports.Sending;

namespace Wolverine.Bobcat.Tests.PausedSends;

// GH-6708. Found in the Wolverine 7.2 HotelManagement rehearsal: a specification of a sending-failure rule ending in
// PauseSending left the topic's sending agent paused for the rule's 30 seconds. Neither RestoreSends nor the reset
// between specifications resumed it, so every later specification that published to the topic saw "0 sent".

public record PublishRoom(Guid RoomId);

public record RoomPublished(Guid RoomId);

public static class PublishRoomHandler
{
    public static RoomPublished Handle(PublishRoom command) => new(command.RoomId);
}

public sealed class PausedSendsHost : IAsyncLifetime
{
    public static readonly Uri Rooms = new("kafka://topic/rooms");

    public IHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Services.AddMarten(m =>
                    {
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = "bobcat_paused_sends";
                        m.DisableNpgsqlLogging = true;
                    })
                    .IntegrateWithWolverine();

                opts.Policies.AutoApplyTransactions();
                opts.Durability.Mode = DurabilityMode.Solo;

                opts.UseKafka("localhost:9092");

                // The rehearsal's rule: one quick retry, then stop sending to the topic for half a minute
                opts.PublishMessage<RoomPublished>()
                    .ToKafkaTopic("rooms")
                    .UseDurableOutbox()
                    .ConfigureSending(s => s.OnException<Exception>()
                        .RetryWithCooldown(50.Milliseconds())
                        .Then.PauseSending(30.Seconds()));

                opts.StubAllExternalTransports();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(PublishRoomHandler));
            })
            .StartAsync();

        await Host.CleanAllMartenDataAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await Host.StopAsync();
        Host.Dispose();
    }

    public ISendingAgent RoomsAgent => Host.GetRuntime().Endpoints.GetOrBuildSendingAgent(Rooms);

    // The rule pauses the agent just after the last failed attempt, on the sending agent's own thread
    public async Task WaitUntilPausedAsync()
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (!RoomsAgent.Latched && stopwatch.Elapsed < 10.Seconds())
        {
            await Task.Delay(25);
        }

        RoomsAgent.Latched.ShouldBeTrue("the PauseSending rule should have paused the agent");
    }
}

[CollectionDefinition(nameof(PausedSendsCollection))]
public class PausedSendsCollection : ICollectionFixture<PausedSendsHost>;

[Collection(nameof(PausedSendsCollection))]
public class paused_sends_6708 : WolverineSpec, IAsyncLifetime
{
    private readonly PausedSendsHost _app;

    public paused_sends_6708(PausedSendsHost app) : base(app.Host)
    {
        _app = app;
        // The stubbed brokers never deliver back, so an act must not wait for them
        IncludeExternalTransports = false;
    }

    public async ValueTask InitializeAsync() => await ResetAsync(TestContext.Current.CancellationToken);

    public ValueTask DisposeAsync()
    {
        _app.Host.RestoreAllSends();
        return ValueTask.CompletedTask;
    }

    // The specification of the failure, as the rehearsal wrote it: the sends fail, the rule retries once and pauses
    private async Task theTopicIsPausedBySendingFailures()
    {
        _app.Host.SimulateSendFailures(PausedSendsHost.Rooms);

        await WhenReceived(new PublishRoom(Guid.NewGuid()));

        await ThenSendAttempts(PausedSendsHost.Rooms, 2);
        await _app.WaitUntilPausedAsync();
    }

    // The next specification: a healthy publish to the same topic is sent at once
    private async Task aLaterPublishIsSent()
    {
        var room = Guid.NewGuid();
        await WhenReceived(new PublishRoom(room));

        ThenMessageSent(new RoomPublished(room));
        await ThenSendAttempts(PausedSendsHost.Rooms, 1);
        await ThenNoOutgoingEnvelopesFor(PausedSendsHost.Rooms);
    }

    [Fact]
    public async Task restoring_the_sends_resumes_the_agent_a_PauseSending_rule_paused()
    {
        await theTopicIsPausedBySendingFailures();

        // The first specification's dispose
        _app.Host.RestoreSends(PausedSendsHost.Rooms);

        // Unlatched at once, not after the rule's 30 seconds
        _app.RoomsAgent.Latched.ShouldBeFalse();

        // The second specification's set up, then its steps
        await ResetAsync(TestContext.Current.CancellationToken);
        await aLaterPublishIsSent();
    }

    [Fact]
    public async Task the_reset_between_specifications_resumes_an_agent_a_simulated_failure_paused()
    {
        await theTopicIsPausedBySendingFailures();

        // The failure is still simulated: only the reset stands between this specification and the next
        await ResetAsync(TestContext.Current.CancellationToken);
        _app.RoomsAgent.Latched.ShouldBeFalse();

        // What the destination does is the specification's to restore, never the reset's
        _app.Host.RestoreSends(PausedSendsHost.Rooms);

        await aLaterPublishIsSent();
    }

    [Fact]
    public async Task resume_sending_waits_for_the_agent_and_leaves_the_sends_as_they_are()
    {
        await theTopicIsPausedBySendingFailures();

        await _app.Host.ResumeSendingAsync(PausedSendsHost.Rooms);
        _app.RoomsAgent.Latched.ShouldBeFalse();

        // Still set to fail: the next send fails, is retried once and pauses the topic again
        await ResetAsync(TestContext.Current.CancellationToken);
        await WhenReceived(new PublishRoom(Guid.NewGuid()));
        await ThenSendAttempts(PausedSendsHost.Rooms, 2);
        await _app.WaitUntilPausedAsync();

        _app.Host.RestoreSends(PausedSendsHost.Rooms);
        await ResetAsync(TestContext.Current.CancellationToken);
        await aLaterPublishIsSent();
    }

    [Fact]
    public async Task resuming_calls_off_the_pending_pause_so_it_cannot_unlatch_the_agent_later()
    {
        var agent = (SendingAgent)_app.RoomsAgent;

        // A short pause, called off by hand
        await agent.PauseAsync(300.Milliseconds());
        await agent.ResumeSendingAsync();
        agent.Latched.ShouldBeFalse();

        // Latched again with no timer of its own: had the short pause's timer survived, it would have unlatched it by now
        await agent.LatchAndDrainAsync();
        (await SpecAssert.ContinuallyAsync(() => agent.Latched, 1.Seconds(), cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("agent.Latched stays true for 1.Seconds()");

        await _app.Host.ResumeSendingAsync();
        agent.Latched.ShouldBeFalse();
    }
}
