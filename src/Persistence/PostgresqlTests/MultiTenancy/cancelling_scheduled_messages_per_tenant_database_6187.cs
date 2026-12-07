using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Postgresql;
using Wolverine.Tracking;
using Xunit;

// The samples read as application code, which has no test cancellation token
#pragma warning disable xUnit1051

namespace PostgresqlTests.MultiTenancy;

/// <summary>
/// GH-6187. With a database per tenant, a message scheduled by a bus with a tenant is stored in that tenant's
/// database, and the same tenant's bus cancels and reschedules it there without touching any other tenant
/// </summary>
public class cancelling_scheduled_messages_per_tenant_database_6187 : MultiTenancyContext
{
    protected override void configureWolverine(WolverineOptions opts)
    {
        opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "cancel_6187_tenants")
            .RegisterStaticTenants(tenants =>
            {
                tenants.Register("red", tenant1ConnectionString);
                tenants.Register("blue", tenant2ConnectionString);
            });

        opts.Durability.Mode = DurabilityMode.Solo;
        opts.Durability.ScheduledJobFirstExecution = 1.Hours();
        opts.Durability.ScheduledJobPollingTime = 1.Hours();

        opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(TenantReminderHandler));
        opts.Policies.UseDurableLocalQueues();

        opts.Services.AddResourceSetupOnStartup();
    }

    protected override async Task onStartup()
    {
        await theHost.ResetResourceState();
    }

    private async Task scheduleAsync(string tenantId, string bookingId)
    {
        var bus = theHost.MessageBus();
        bus.TenantId = tenantId;
        await bus.ScheduleAsync(new TenantReminder(bookingId), 1.Hours(),
            new DeliveryOptions { GroupId = $"booking/{bookingId}" });
    }

    private async Task<int> waitingAsync(string tenantId, string bookingId)
    {
        var results = await theHost.GetRuntime().Storage.ScheduledMessages.QueryAsync(
            new ScheduledMessageQuery { TenantId = tenantId, GroupId = $"booking/{bookingId}" },
            CancellationToken.None);
        return results.TotalCount;
    }

    #region sample_cancel_scheduled_messages_for_a_tenant

    [Fact]
    public async Task the_tenants_bus_cancels_in_the_tenants_database()
    {
        await scheduleAsync("red", "1");
        await scheduleAsync("blue", "1");

        var red = theHost.MessageBus();
        red.TenantId = "red";

        var result = await red.CancelScheduledGroupAsync("booking/1");

        result.Cancelled.ShouldBe(1);
        (await waitingAsync("red", "1")).ShouldBe(0);
        (await waitingAsync("blue", "1")).ShouldBe(1);
    }

    #endregion

    [Fact]
    public async Task the_tenants_bus_reschedules_in_the_tenants_database()
    {
        await scheduleAsync("red", "2");
        await scheduleAsync("blue", "2");

        var blue = theHost.MessageBus();
        blue.TenantId = "blue";

        (await blue.RescheduleScheduledGroupAsync("booking/2", DateTimeOffset.UtcNow.AddDays(3))).Rescheduled
            .ShouldBe(1);

        var bluesMessages = await theHost.GetRuntime().Storage.ScheduledMessages.QueryAsync(
            new ScheduledMessageQuery { TenantId = "blue", GroupId = "booking/2" }, CancellationToken.None);
        bluesMessages.Messages.Single().ScheduledTime!.Value.ShouldBeGreaterThan(DateTimeOffset.UtcNow.AddDays(2));

        var redsMessages = await theHost.GetRuntime().Storage.ScheduledMessages.QueryAsync(
            new ScheduledMessageQuery { TenantId = "red", GroupId = "booking/2" }, CancellationToken.None);
        redsMessages.Messages.Single().ScheduledTime!.Value.ShouldBeLessThan(DateTimeOffset.UtcNow.AddDays(1));
    }

    // GH-6222. Listing routes to the tenant's database like the store query does
    [Fact]
    public async Task the_tenants_bus_lists_from_the_tenants_database()
    {
        await scheduleAsync("red", "4");
        await scheduleAsync("blue", "4");
        await scheduleAsync("blue", "5");

        var blue = theHost.MessageBus();
        blue.TenantId = "blue";

        var listed = await blue.QueryScheduledAsync(new ScheduledMessageQuery());
        listed.TotalCount.ShouldBe(2);
        listed.Messages.ShouldAllBe(x => x.TenantId == "blue" && x.Source == ScheduledMessageSource.Store);

        // Outside a message context, the query names the tenant
        var red = await theHost.GetRuntime().QueryScheduledAsync(new ScheduledMessageQuery { TenantId = "red" });
        red.Messages.Single().GroupId.ShouldBe("booking/4");

        // And without one, the main database, as the store query does
        (await theHost.GetRuntime().QueryScheduledAsync(new ScheduledMessageQuery())).TotalCount.ShouldBe(0);
    }

    [Fact]
    public async Task a_handle_remembers_its_tenant()
    {
        var bus = theHost.MessageBus();
        bus.TenantId = "red";
        var scheduled = await bus.ScheduleWithCancellationAsync(new TenantReminder("3"), 1.Hours());

        // Cancelled later, from anywhere, and still against red's database
        (await scheduled.CancelAsync()).Cancelled.ShouldBe(1);
    }
}

public record TenantReminder(string BookingId);

public static class TenantReminderHandler
{
    public static void Handle(TenantReminder reminder)
    {
    }
}
