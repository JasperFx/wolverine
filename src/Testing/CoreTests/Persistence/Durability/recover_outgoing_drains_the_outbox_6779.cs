using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports.Sending;
using Xunit;

namespace CoreTests.Persistence.Durability;

/// <summary>
///     GH-6779, superseding #6768 (from tiz-sharp, whose test this grew out of). One recovery pass used to send a single
///     page of the outbox for each destination and then wait for the next poll, which held whatever an interruption had
///     left there to about 20 messages a second at the default settings. A pass now drains the destination page after
///     page, but never puts more into the sending agent's memory than
///     <see cref="DurabilitySettings.OutboxRecoveryMaxInFlight" /> and a page
/// </summary>
public class recover_outgoing_drains_the_outbox_6779 : IAsyncLifetime
{
    private const int PageSize = 10;
    private static readonly Uri TheDestination = "stub://outbox-backlog".ToUri();

    private readonly ISendingAgent theAgent = Substitute.For<ISendingAgent, ISendingQueueDepth>();
    private readonly IMessageStore theStore = Substitute.For<IMessageStore>();
    private readonly Queue<Envelope> theOutbox = new();
    private readonly List<Envelope> theSent = [];
    private IHost _host = null!;

    // What the sending agent has handed on to the destination so far. QueueDepth is the rest of what it was given
    private int theDelivered;
    private int thePeakDepth;

    private int depth => theSent.Count - Volatile.Read(ref theDelivered);

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.Durability.RecoveryBatchSize = PageSize;

                // Bounds how long a pass waits for the sending agent to have room
                opts.Durability.ScheduledJobPollingTime = 500.Milliseconds();
                opts.PublishMessage<OutboxBacklogMessage>().To(TheDestination);
            }).StartAsync();

        var endpoint = _host.GetRuntime().Endpoints.GetOrBuildSendingAgent(TheDestination).Endpoint;
        theAgent.Destination.Returns(TheDestination);
        theAgent.Endpoint.Returns(endpoint);
        theAgent.IsDurable.Returns(true);
        theAgent.EnqueueOutgoingAsync(Arg.Do<Envelope>(e =>
        {
            lock (theSent) theSent.Add(e);
            thePeakDepth = Math.Max(thePeakDepth, depth);
        })).Returns(ValueTask.CompletedTask);

        // Everything handed over is delivered at once unless a test says otherwise
        ((ISendingQueueDepth)theAgent).QueueDepth.Returns(_ => 0);

        var outbox = Substitute.For<IMessageOutbox>();
        theStore.Outbox.Returns(outbox);
        outbox.LoadOutgoingAsync(TheDestination).Returns(_ =>
        {
            var page = new List<Envelope>();
            lock (theOutbox)
            {
                while (page.Count < PageSize && theOutbox.TryDequeue(out var envelope)) page.Add(envelope);
            }

            return page;
        });
        outbox.DiscardAndReassignOutgoingAsync(Arg.Any<Envelope[]>(), Arg.Any<Envelope[]>(), Arg.Any<int>())
            .Returns(Task.CompletedTask);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private DurabilitySettings theSettings => _host.GetRuntime().Options.Durability;

    private void store(int count)
    {
        for (var i = 0; i < count; i++)
            theOutbox.Enqueue(new Envelope(new OutboxBacklogMessage()) { Destination = TheDestination });
    }

    private async Task recoverOnce()
    {
        var runtime = _host.GetRuntime();
        await new RecoverOutgoingMessagesCommand(theAgent, theStore, NullLogger.Instance)
            .ExecuteAsync(runtime, CancellationToken.None);
        await runtime.RecoveryLanes.WaitForIdleAsync().WaitAsync(30.Seconds(), TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(PageSize)]
    [InlineData(57)]
    public async Task one_pass_sends_everything_that_is_waiting(int stored)
    {
        store(stored);

        await recoverOnce();

        theSent.Count.ShouldBe(stored);
        theSent.Distinct().Count().ShouldBe(stored);
        theOutbox.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_destination_that_stops_accepting_gets_no_more_pages()
    {
        store(57);
        theAgent.Latched.Returns(_ => theSent.Count >= 20);

        await recoverOnce();

        theSent.Count.ShouldBe(20);
        theOutbox.Count.ShouldBe(37);
    }

    [Fact]
    public async Task a_pass_takes_no_more_than_the_page_cap()
    {
        store(57);
        theSettings.OutboxRecoveryMaxPagesPerPass = 2;

        await recoverOnce();

        theSent.Count.ShouldBe(PageSize * 2);
    }

    [Fact]
    public async Task restoring_the_6x_defaults_brings_back_one_page_per_pass()
    {
        store(57);
        _host.GetRuntime().Options.RestoreV6Defaults();
        theSettings.OutboxRecoveryMaxPagesPerPass.ShouldBe(1);

        await recoverOnce();

        theSent.Count.ShouldBe(PageSize);
    }

    [Fact]
    public async Task a_sending_agent_at_its_in_flight_limit_gets_nothing_until_it_has_sent_some()
    {
        store(57);
        theSettings.OutboxRecoveryMaxInFlight = 25;
        ((ISendingQueueDepth)theAgent).QueueDepth.Returns(_ => 25);

        // It waits out the polling time for room, and claims nothing
        await recoverOnce();

        theSent.ShouldBeEmpty();
        theOutbox.Count.ShouldBe(57);

        // Once the agent has sent what it had, the next pass drains the rest
        ((ISendingQueueDepth)theAgent).QueueDepth.Returns(_ => 0);
        await recoverOnce();

        theSent.Count.ShouldBe(57);
    }

    [Fact]
    public async Task a_slow_destination_never_holds_more_than_the_in_flight_limit_and_a_page()
    {
        store(200);
        theSettings.OutboxRecoveryMaxInFlight = 25;
        theSettings.ScheduledJobPollingTime = 10.Seconds();
        ((ISendingQueueDepth)theAgent).QueueDepth.Returns(_ => depth);

        // The destination takes five envelopes every 10ms, far slower than the recovery can claim them
        using var stop = new CancellationTokenSource();
        var destination = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(10, CancellationToken.None);
                lock (theSent)
                {
                    theDelivered = Math.Min(theSent.Count, theDelivered + 5);
                }
            }
        }, CancellationToken.None);

        await recoverOnce();
        await stop.CancelAsync();
        await destination;

        // One pass took it all, waiting for room as it went...
        theSent.Count.ShouldBe(200);
        theSent.Distinct().Count().ShouldBe(200);

        // ...and claimed a page only while the agent held fewer than 25, so it never held a page more than that
        thePeakDepth.ShouldBeLessThan(25 + PageSize);
        thePeakDepth.ShouldBeGreaterThanOrEqualTo(25);
    }

    [Fact]
    public async Task an_agent_that_cannot_say_how_deep_it_is_is_only_held_back_by_the_latch()
    {
        var agent = Substitute.For<ISendingAgent>();
        agent.Destination.Returns(TheDestination);

        DestinationRecovery.OutgoingRoom(agent, theSettings).ShouldBe(RecoveryRoom.Available);

        agent.Latched.Returns(true);
        DestinationRecovery.OutgoingRoom(agent, theSettings).ShouldBe(RecoveryRoom.Closed);
    }
}

public record OutboxBacklogMessage;
