using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Transports.Sending;
using Xunit;

namespace CoreTests.Tracking;

// GH-6542. A message scheduled for a transport that schedules natively (Azure Service Bus, SQS, stub://) is sent at
// once, and its ScheduledTime is on the application's clock (GH-6174). The tracked session judged that time against the
// real clock, so under a clock pinned in the real past -- as a spec's GivenTheTimeIs(...) often is -- a send whose
// sending agent marks it Outgoing, as every broker's does, was recorded as Sent only: it was missing from Scheduled and
// never played. It is judged on the session's clock now, which is the application's clock when the application reads
// one. The stub transport is its own sending agent and leaves the envelope Scheduled, so it was right already; the
// "nativebroker" transport below sends the way a broker does
public class native_scheduled_send_on_the_application_clock_6542 : IAsyncLifetime
{
    // A date in the real past
    private static readonly DateTimeOffset Start = new(2025, 1, 15, 12, 0, 0, TimeSpan.Zero);

    private static readonly Uri Stub = new("stub://courier");
    private static readonly Uri Broker = new("nativebroker://courier");

    private readonly FakeTimeProvider _clock = new(Start);
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();

                opts.Transports.Add(new NativeSchedulingBrokerTransport());

                opts.PublishMessage<CollectTheParcel>().To(Stub);
                opts.PublishMessage<CollectTheParcelLater>().To(Broker);

                opts.Services.AddSingleton<TimeProvider>(_clock);
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private TrackedSessionConfiguration track(bool crossApplication)
    {
        var tracking = _host.TrackActivity().DoNotAssertOnExceptionsDetected();

        // The fake broker never delivers, and a session that tracks external transports waits for a broker to deliver
        // even a natively scheduled message, so that session completes once the message is sent
        return crossApplication
            ? tracking.IncludeExternalTransports().WaitForCondition(new SentCondition<CollectTheParcelLater>())
            : tracking;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_native_scheduled_send_to_a_broker_is_scheduled_on_the_application_clock(bool crossApplication)
    {
        var session = await track(crossApplication)
            .ExecuteAndWaitAsync(c => c.ScheduleAsync(new CollectTheParcelLater(3), 1.Hours()).AsTask());

        var record = session.AllRecordsInOrder(MessageEventType.Sent).Single(x => x.Message is CollectTheParcelLater);
        record.Envelope!.Destination.ShouldBe(Broker);

        // Natively scheduled, on the application's clock, and marked Outgoing by the sending agent
        record.Envelope.ScheduledTime.ShouldBe(Start.AddHours(1));
        record.Envelope.Status.ShouldBe(EnvelopeStatus.Outgoing);

        record.WasScheduled.ShouldBeTrue();
        session.Scheduled.SingleMessage<CollectTheParcelLater>().ParcelId.ShouldBe(3);
    }

    [Fact]
    public async Task a_native_scheduled_send_to_a_broker_is_played_when_the_session_clock_reaches_it()
    {
        var session = await _host.TrackActivity()
            .ExecuteAndWaitAsync(c => c.ScheduleAsync(new CollectTheParcelLater(4), 1.Hours()).AsTask());

        var early = await session.PlayScheduledMessagesAsync(advanceBy: 30.Minutes());
        early.Sent.MessagesOf<CollectTheParcelLater>().ShouldBeEmpty();

        var due = await early.PlayScheduledMessagesAsync(advanceBy: 30.Minutes());
        due.Sent.SingleMessage<CollectTheParcelLater>().ParcelId.ShouldBe(4);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_native_scheduled_send_to_a_stub_endpoint_is_scheduled_on_the_application_clock(bool crossApplication)
    {
        var tracking = _host.TrackActivity().DoNotAssertOnExceptionsDetected();
        if (crossApplication) tracking = tracking.IncludeExternalTransports();

        var session = await tracking.ExecuteAndWaitAsync(c => c.ScheduleAsync(new CollectTheParcel(5), 1.Hours()).AsTask());

        var record = session.AllRecordsInOrder(MessageEventType.Sent).Single(x => x.Message is CollectTheParcel);
        record.Envelope!.Destination.ShouldBe(Stub);
        record.Envelope.ScheduledTime.ShouldBe(Start.AddHours(1));

        record.WasScheduled.ShouldBeTrue();
        session.Scheduled.MessagesOf<CollectTheParcel>().ShouldContain(new CollectTheParcel(5));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_send_due_now_on_the_application_clock_is_not_scheduled(bool crossApplication)
    {
        // GH-5676 holds on the application's clock: a time already passed there is sent right away
        var session = await track(crossApplication)
            .ExecuteAndWaitAsync(c => c.ScheduleAsync(new CollectTheParcelLater(6), Start.AddMinutes(-1)).AsTask());

        var record = session.AllRecordsInOrder(MessageEventType.Sent).Single(x => x.Message is CollectTheParcelLater);
        record.WasScheduled.ShouldBeFalse();
        session.Scheduled.MessagesOf<CollectTheParcelLater>().ShouldBeEmpty();
    }
}

public record CollectTheParcel(int ParcelId);

public record CollectTheParcelLater(int ParcelId);

internal class SentCondition<T> : ITrackedCondition
{
    private bool _sent;

    public void Record(EnvelopeRecord record)
    {
        if (record.MessageEventType == MessageEventType.Sent && record.Message is T) _sent = true;
    }

    public bool IsCompleted() => _sent;
}

// A broker that schedules natively, as Azure Service Bus and SQS do: its endpoint sends through an ordinary sending
// agent, which marks each envelope Outgoing. Nothing it is sent is ever delivered
internal class NativeSchedulingBrokerTransport : TransportBase<NativeSchedulingBrokerEndpoint>
{
    private readonly Dictionary<Uri, NativeSchedulingBrokerEndpoint> _endpoints = new();

    public NativeSchedulingBrokerTransport() : base("nativebroker", "Native scheduling broker", [])
    {
    }

    protected override IEnumerable<NativeSchedulingBrokerEndpoint> endpoints() => _endpoints.Values;

    protected override NativeSchedulingBrokerEndpoint findEndpointByUri(Uri uri)
    {
        if (!_endpoints.TryGetValue(uri, out var endpoint))
        {
            endpoint = new NativeSchedulingBrokerEndpoint(uri);
            _endpoints[uri] = endpoint;
        }

        return endpoint;
    }
}

internal class NativeSchedulingBrokerEndpoint : Endpoint
{
    public NativeSchedulingBrokerEndpoint(Uri uri) : base(uri, EndpointRole.Application)
    {
        EndpointName = uri.Host;
        Mode = EndpointMode.Inline;
    }

    public override ValueTask<IListener> BuildListenerAsync(IWolverineRuntime runtime, IReceiver receiver)
        => throw new NotSupportedException();

    protected override ISender CreateSender(IWolverineRuntime runtime) => new NativeSchedulingSender(Uri);
}

internal class NativeSchedulingSender(Uri destination) : ISender
{
    public bool SupportsNativeScheduledSend => true;
    public Uri Destination { get; } = destination;
    public Task<bool> PingAsync() => Task.FromResult(true);
    public ValueTask SendAsync(Envelope envelope) => ValueTask.CompletedTask;
}
