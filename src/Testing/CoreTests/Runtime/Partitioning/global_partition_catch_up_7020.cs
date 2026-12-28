using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Wolverine;
using Wolverine.Runtime;
using Wolverine.Runtime.Partitioning;
using Wolverine.Transports.Local;
using Wolverine.Transports.Sending;
using Xunit;

namespace CoreTests.Runtime.Partitioning;

// GH-7020. The rules of a slot's catch-up, without a database: when the node that has just taken a slot may turn the
// local shortcut on
public class global_partition_catch_up_7020
{
    private readonly IWolverineRuntime theRuntime = Substitute.For<IWolverineRuntime>();
    private readonly LocalQueue theSlot = new("slot1");
    private readonly ISendingAgent theSendingAgent = Substitute.For<ISendingAgent, ISendingQueueDepth>();
    private readonly GlobalPartitionCatchUp theCatchUp;

    public global_partition_catch_up_7020()
    {
        theRuntime.LoggerFactory.Returns(NullLoggerFactory.Instance);
        theRuntime.Endpoints.GetOrBuildSendingAgent(theSlot.Uri).Returns(theSendingAgent);
        theCatchUp = new GlobalPartitionCatchUp(theSlot, theRuntime);
    }

    private void sendingAgentHolds(int count) => ((ISendingQueueDepth)theSendingAgent).QueueDepth.Returns(count);

    private void anEmptyRead()
    {
        var started = theCatchUp.StartRead(20);
        theCatchUp.FinishRead(started, 0);
    }

    private Envelope routeThroughQueue()
    {
        theCatchUp.TryRouteThroughQueue(() => new Envelope(new object()), out var envelope).ShouldBeTrue();
        return envelope;
    }

    [Fact]
    public void caught_up_until_a_node_begins_listening()
    {
        theCatchUp.IsCaughtUp.ShouldBeTrue();

        theCatchUp.Begin(recoversSlot: true, recoversCompanion: true);

        theCatchUp.IsCaughtUp.ShouldBeFalse();
    }

    [Fact]
    public void an_empty_read_and_clean_recoveries_catch_it_up_in_either_order()
    {
        theCatchUp.Begin(recoversSlot: true, recoversCompanion: true);

        anEmptyRead();
        theCatchUp.IsCaughtUp.ShouldBeFalse();

        theCatchUp.RecoveryFoundNothing(companion: false);
        theCatchUp.IsCaughtUp.ShouldBeFalse();

        theCatchUp.RecoveryFoundNothing(companion: true);
        theCatchUp.IsCaughtUp.ShouldBeTrue();
    }

    [Fact]
    public void no_recovery_loop_leaves_only_the_read()
    {
        theCatchUp.Begin(recoversSlot: false, recoversCompanion: false);

        anEmptyRead();

        theCatchUp.IsCaughtUp.ShouldBeTrue();
    }

    [Fact]
    public void a_read_that_reads_nothing_by_design_does_not_count()
    {
        theCatchUp.Begin(recoversSlot: false, recoversCompanion: false);

        // MaximumMessagesToReceive = 0, a queue held still
        var started = theCatchUp.StartRead(0);
        theCatchUp.FinishRead(started, 0);

        theCatchUp.IsCaughtUp.ShouldBeFalse();
    }

    [Fact]
    public void a_read_that_took_messages_does_not_count()
    {
        theCatchUp.Begin(recoversSlot: false, recoversCompanion: false);

        var started = theCatchUp.StartRead(20);
        theCatchUp.FinishRead(started, 5);

        theCatchUp.IsCaughtUp.ShouldBeFalse();
    }

    [Fact]
    public void a_read_that_started_before_the_last_write_does_not_count()
    {
        theCatchUp.Begin(recoversSlot: false, recoversCompanion: false);

        var started = theCatchUp.StartRead(20);
        theCatchUp.Written(new Envelope(new object()));
        theCatchUp.FinishRead(started, 0);
        theCatchUp.IsCaughtUp.ShouldBeFalse();

        anEmptyRead();
        theCatchUp.IsCaughtUp.ShouldBeTrue();
    }

    [Fact]
    public void a_message_routed_through_the_queue_holds_the_switch_until_it_is_written()
    {
        theCatchUp.Begin(recoversSlot: false, recoversCompanion: false);

        var envelope = routeThroughQueue();

        anEmptyRead();
        theCatchUp.IsCaughtUp.ShouldBeFalse();

        theCatchUp.Written(envelope);

        // The read has to start after that write
        theCatchUp.IsCaughtUp.ShouldBeFalse();
        anEmptyRead();
        theCatchUp.IsCaughtUp.ShouldBeTrue();
    }

    [Fact]
    public void what_the_sending_agent_still_holds_holds_the_switch()
    {
        theCatchUp.Begin(recoversSlot: false, recoversCompanion: false);
        sendingAgentHolds(2);

        anEmptyRead();
        theCatchUp.IsCaughtUp.ShouldBeFalse();

        sendingAgentHolds(0);
        anEmptyRead();
        theCatchUp.IsCaughtUp.ShouldBeTrue();
    }

    [Fact]
    public void once_caught_up_the_route_takes_the_shortcut()
    {
        theCatchUp.Begin(recoversSlot: false, recoversCompanion: false);
        anEmptyRead();

        theCatchUp.TryRouteThroughQueue(() => throw new InvalidOperationException("not through the queue"), out _)
            .ShouldBeFalse();
    }

    [Fact]
    public void a_message_that_is_never_written_stops_holding_the_switch_after_the_timeout()
    {
        theCatchUp.UnwrittenSendTimeout = TimeSpan.Zero;
        theCatchUp.Begin(recoversSlot: false, recoversCompanion: false);
        routeThroughQueue();

        anEmptyRead();

        theCatchUp.IsCaughtUp.ShouldBeTrue();
    }

    [Fact]
    public void beginning_again_forgets_the_last_catch_up()
    {
        theCatchUp.Begin(recoversSlot: false, recoversCompanion: false);
        anEmptyRead();
        theCatchUp.IsCaughtUp.ShouldBeTrue();

        theCatchUp.Begin(recoversSlot: false, recoversCompanion: false);
        theCatchUp.IsCaughtUp.ShouldBeFalse();

        anEmptyRead();
        theCatchUp.IsCaughtUp.ShouldBeTrue();
    }
}
