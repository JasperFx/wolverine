using System.Diagnostics;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.ComplianceTests.DestinationIsolation;
using Wolverine.Configuration;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Postgresql;
using Wolverine.Tracking;
using Xunit;

namespace PostgresqlTests.MultiTenancy;

/// <summary>
/// GH-6200. With a database per tenant, a scheduled message bound for a broker that schedules natively waits in the
/// tenant's own outbox while the broker is down, and the tenant's bus cancels it there without touching any other
/// tenant's
/// </summary>
public class cancelling_scheduled_messages_in_the_tenant_outbox_6200 : MultiTenancyContext
{
    private const string DestinationName = "tenant-outbox-6200";
    private GatedEndpoint theDestination = null!;

    private static Uri destinationUri => GatedTransport.ToUri(DestinationName);

    protected override void configureWolverine(WolverineOptions opts)
    {
        opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "outbox_cancel_6200_tenants")
            .RegisterStaticTenants(tenants =>
            {
                tenants.Register("red", tenant1ConnectionString);
                tenants.Register("blue", tenant2ConnectionString);
            });

        opts.Durability.Mode = DurabilityMode.Solo;
        opts.Durability.ScheduledJobFirstExecution = 1.Hours();
        opts.Durability.ScheduledJobPollingTime = 1.Hours();

        opts.Discovery.DisableConventionalDiscovery();

        var transport = opts.Transports.GetOrCreate<GatedTransport>();
        theDestination = transport.Endpoints[DestinationName];
        theDestination.Mode = EndpointMode.Durable;
        theDestination.SupportsNativeScheduling = true;
        theDestination.Unavailable = true;

        opts.PublishMessage<OutboxReminder>().To(destinationUri);

        opts.Services.AddResourceSetupOnStartup();
    }

    protected override async Task onStartup()
    {
        await theHost.ResetResourceState();
    }

    private async Task<Guid> scheduleAsync(string tenantId, string bookingId)
    {
        var bus = theHost.MessageBus();
        bus.TenantId = tenantId;
        var scheduled = await bus.ScheduleWithCancellationAsync(new OutboxReminder(bookingId), 1.Hours(),
            new DeliveryOptions { GroupId = $"booking/{bookingId}" });

        var id = scheduled.EnvelopeIds.Single();
        var agent = (DurableSendingAgent)theHost.GetRuntime().Endpoints.GetOrBuildSendingAgent(destinationUri);

        var stopwatch = Stopwatch.StartNew();
        while (!agent.IsHeldForRetry(id))
        {
            if (stopwatch.Elapsed > 15.Seconds()) throw new TimeoutException("The message was never held for retry");
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        return id;
    }

    private async Task<IReadOnlyList<Envelope>> outboxOfAsync(string tenantId)
    {
        var tenanted = (MultiTenantedMessageStore)theHost.GetRuntime().Storage;
        var database = (IOutboxScheduledMessages)await tenanted.GetDatabaseAsync(tenantId);
        return await database.LoadOutgoingForScheduledChangesAsync(new ScheduledMessageQuery(),
            TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task the_tenants_bus_cancels_in_the_tenants_outbox()
    {
        var red = await scheduleAsync("red", "1");
        var blue = await scheduleAsync("blue", "1");

        // Each waits in its own tenant's outbox
        (await outboxOfAsync("red")).Single().Id.ShouldBe(red);
        (await outboxOfAsync("blue")).Single().Id.ShouldBe(blue);

        var bus = theHost.MessageBus();
        bus.TenantId = "red";
        var result = await bus.CancelScheduledGroupAsync("booking/1", TestContext.Current.CancellationToken);

        result.Cancelled.ShouldBe(1);
        result.NotCancellable.ShouldBe(0);

        (await outboxOfAsync("red")).ShouldBeEmpty();
        (await outboxOfAsync("blue")).Single().Id.ShouldBe(blue);
    }

    [Fact]
    public async Task the_tenants_bus_reschedules_in_the_tenants_outbox()
    {
        await scheduleAsync("red", "2");
        await scheduleAsync("blue", "2");

        var bus = theHost.MessageBus();
        bus.TenantId = "blue";
        var newTime = DateTimeOffset.UtcNow.AddDays(3);
        (await bus.RescheduleScheduledGroupAsync("booking/2", newTime, TestContext.Current.CancellationToken)).Rescheduled.ShouldBe(1);

        (await outboxOfAsync("blue")).Single().ScheduledTime!.Value.ShouldBe(newTime, 1.Seconds());
        (await outboxOfAsync("red")).Single().ScheduledTime!.Value.ShouldBeLessThan(DateTimeOffset.UtcNow.AddDays(1));
    }
}
