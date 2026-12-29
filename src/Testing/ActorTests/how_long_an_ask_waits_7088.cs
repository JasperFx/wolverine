using JasperFx.Core;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Local;
using Wolverine.Transports.Sending;

namespace ActorTests;

// GH-7088. A quiet node reads the database control queue every 5 seconds, as long as an ask waits by default, so an answer
// from another node could come too late. Only the default changes, and only over a control queue like that
public class how_long_an_ask_waits_7088
{
    private static readonly TimeSpan Default = 5.Seconds();
    private static readonly Uri ControlQueue = new("dbcontrol://two");

    private readonly Endpoint _polled = new PolledControlEndpoint(5.Seconds());
    private readonly Endpoint _broker = new LocalQueue("control");

    [Fact]
    public void leaves_time_for_a_poll_at_each_end()
        => ActorAskExtensions.WaitFor(null, Default, ControlQueue, _polled).ShouldBe(15.Seconds());

    [Fact]
    public void adds_to_a_default_the_application_chose()
        => ActorAskExtensions.WaitFor(null, 20.Seconds(), ControlQueue, _polled).ShouldBe(30.Seconds());

    [Fact]
    public void a_timeout_the_caller_gave_is_never_changed()
        => ActorAskExtensions.WaitFor(2.Seconds(), Default, ControlQueue, _polled).ShouldBe(2.Seconds());

    [Fact]
    public void an_actor_on_this_node_answers_without_the_control_queue()
        => ActorAskExtensions.WaitFor(null, Default, TransportConstants.RepliesUri, _polled).ShouldBe(Default);

    [Fact]
    public void a_control_queue_that_does_not_poll_needs_no_longer_wait()
        => ActorAskExtensions.WaitFor(null, Default, new Uri("rabbitmq://queue/control"), _broker).ShouldBe(Default);

    private class PolledControlEndpoint(TimeSpan delay) : Endpoint(ControlQueue, EndpointRole.System), IPolledControlEndpoint
    {
        public TimeSpan MaximumPollDelay => delay;

        public override ValueTask<IListener> BuildListenerAsync(IWolverineRuntime runtime, IReceiver receiver)
            => throw new NotSupportedException();

        protected override ISender CreateSender(IWolverineRuntime runtime) => throw new NotSupportedException();
    }
}
