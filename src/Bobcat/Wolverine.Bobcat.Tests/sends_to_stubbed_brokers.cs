using Bobcat.Engine;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Wolverine.Transports.Tcp;
using Wolverine.Util;

namespace Wolverine.Bobcat.Tests.StubbedBrokers;

// GH-6517. A specification host stubs its brokers, so nothing a broker would deliver ever comes back. These specs set
// IncludeExternalTransports = false (GH-6543: the default works too, see below). What the act sent to a broker is judged
// by ThenMessageSent and ThenMessageSentExternally, and what it scheduled for one by ThenMessageScheduled. Up to 7.1.1
// the tracked session recorded every send to a broker as scheduled: the sent steps did not see it, ThenMessageScheduled
// and ThenNoMessageSent passed on it, and WhenScheduledMessagesAreExecuted sent it again. A message scheduled for a
// broker that cannot schedule it was not seen by ThenMessageScheduled at all

public record DispatchOrder(Guid OrderId);

public record NotifyCarrier(Guid OrderId);

public record ChaseOrder(Guid OrderId);

public record ArmCarrierReminder(Guid OrderId);

public record RemindCarrier(Guid OrderId);

public static class DispatchOrderHandler
{
    // Sent to the carrier's broker at once, and a local follow-up scheduled for an hour from now
    public static (NotifyCarrier, DeliveryMessage<ChaseOrder>) Handle(DispatchOrder command)
        => (new NotifyCarrier(command.OrderId), new ChaseOrder(command.OrderId).DelayedFor(1.Hours()));

    public static void Handle(ChaseOrder message)
    {
    }

    // Scheduled for the carrier's broker, which cannot schedule it natively
    public static DeliveryMessage<RemindCarrier> Handle(ArmCarrierReminder command)
        => new RemindCarrier(command.OrderId).DelayedFor(1.Hours());
}

public sealed class StubbedBrokersHost : IAsyncLifetime
{
    public IHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var port = PortFinder.GetAvailablePort();

        Host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(DispatchOrderHandler));

                // The carrier's broker: any external transport. TCP needs no package
                opts.PublishMessage<NotifyCarrier>().ToPort(port);
                opts.PublishMessage<RemindCarrier>().ToPort(port);

                opts.StubAllExternalTransports();
            })
            .StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await Host.StopAsync();
        Host.Dispose();
    }
}

[CollectionDefinition(nameof(StubbedBrokersCollection))]
public class StubbedBrokersCollection : ICollectionFixture<StubbedBrokersHost>;

[Collection(nameof(StubbedBrokersCollection))]
public class sends_to_stubbed_brokers : WolverineSpec
{
    public sends_to_stubbed_brokers(StubbedBrokersHost app) : base(app.Host)
    {
        // The brokers are stubbed out, so an act must not wait for what it sends to them to come back
        IncludeExternalTransports = false;
    }

    [Fact]
    public async Task a_message_sent_to_a_broker_is_sent()
    {
        var id = Guid.NewGuid();
        await WhenReceived(new DispatchOrder(id));

        ThenMessageSent<NotifyCarrier>();
        ThenMessageSent<NotifyCarrier>("tcp://");
        ThenMessageSentExternally<NotifyCarrier>();
        ThenMessageSent(new NotifyCarrier(id));
        TheMessagesSent.ShouldContain(new NotifyCarrier(id));
    }

    [Fact]
    public async Task a_message_sent_to_a_broker_is_not_scheduled()
    {
        await WhenReceived(new DispatchOrder(Guid.NewGuid()));

        ThenNoMessageScheduled<NotifyCarrier>();
        Should.Throw<SpecificationFailedException>(() => ThenMessageScheduled<NotifyCarrier>())
            .Message.ShouldContain("Expected a NotifyCarrier to be scheduled, but none was (one was SENT within the act: use ThenMessageSent).");
        Should.Throw<SpecificationFailedException>(() => ThenNoMessageSent<NotifyCarrier>())
            .Message.ShouldContain("Expected no NotifyCarrier but 1 were sent, to tcp://localhost:");
    }

    [Fact]
    public async Task the_message_activity_shows_it_as_sent()
    {
        var recording = await Recordings.RecordAsync(async () => await WhenReceived(new DispatchOrder(Guid.NewGuid())));

        var report = recording.Reports.OfType<MessageActivityReport>().Single();
        var rows = report.Cells.Chunk(report.Columns.Count)
            .Select(row => row.ToDictionary(x => x.Name, x => x.DisplayText))
            .ToList();

        rows.Single(x => x["message"] == nameof(NotifyCarrier))["event"].ShouldBe("Sent");
    }

    [Fact]
    public async Task executing_the_scheduled_messages_does_not_send_it_again()
    {
        var id = Guid.NewGuid();
        await WhenReceived(new DispatchOrder(id));
        await WhenScheduledMessagesAreExecuted();

        ThenHandled<ChaseOrder>();
        LastAct.Session!.Sent.MessagesOf<NotifyCarrier>().ShouldBeEmpty();
    }

    [Fact]
    public async Task time_passing_does_not_send_it_again()
    {
        await WhenReceived(new DispatchOrder(Guid.NewGuid()));

        // Up to 7.1.1 this never returned: each replay of the send was recorded as a new scheduled message, due at once.
        // It looped without yielding, so it runs on its own thread, and a regression fails the test instead of hanging
        var cancellation = TestContext.Current.CancellationToken;
        await Task.Run(() => WhenTimePasses(2.Hours()), cancellation).WaitAsync(30.Seconds(), cancellation);

        ThenHandled<ChaseOrder>();
        LastAct.Session!.Sent.MessagesOf<NotifyCarrier>().ShouldBeEmpty();
    }

    [Fact]
    public async Task a_message_scheduled_for_a_broker_is_scheduled()
    {
        var id = Guid.NewGuid();
        await WhenReceived(new ArmCarrierReminder(id));

        ThenMessageScheduled<RemindCarrier>();
        ThenMessageScheduled<RemindCarrier>(1.Hours());
        ThenMessageScheduled(new RemindCarrier(id));
        ThenMessagesScheduled(new RemindCarrier(id));
        Should.Throw<SpecificationFailedException>(() => ThenMessageSentExternally<RemindCarrier>());
        Should.Throw<SpecificationFailedException>(() => ThenMessageSent<RemindCarrier>())
            .Message.ShouldContain("Expected a RemindCarrier to be sent, but none was (one was SCHEDULED for later: use ThenMessageScheduled).");
    }
}

// GH-6543. On the default settings (IncludeExternalTransports = true) a send to a stubbed broker is complete as soon as it
// is sent, so the act does not wait out its Timeout for a delivery that never comes
[Collection(nameof(StubbedBrokersCollection))]
public class sends_to_stubbed_brokers_on_the_default_settings : WolverineSpec
{
    public sends_to_stubbed_brokers_on_the_default_settings(StubbedBrokersHost app) : base(app.Host)
    {
    }

    [Fact]
    public async Task a_message_sent_to_a_broker_is_sent()
    {
        IncludeExternalTransports.ShouldBeTrue();

        var id = Guid.NewGuid();
        await WhenReceived(new DispatchOrder(id));

        ThenHandled<DispatchOrder>();
        ThenMessageSent<NotifyCarrier>();
        ThenMessageSentExternally<NotifyCarrier>();
        ThenMessageSent(new NotifyCarrier(id));
        ThenNoMessageScheduled<NotifyCarrier>();
        ThenMessageScheduled<ChaseOrder>(1.Hours());
    }

    [Fact]
    public async Task a_message_scheduled_for_a_broker_is_scheduled()
    {
        var id = Guid.NewGuid();
        await WhenReceived(new ArmCarrierReminder(id));

        ThenMessageScheduled<RemindCarrier>(1.Hours());
        ThenMessageScheduled(new RemindCarrier(id));
    }
}
