using JasperFx.Core;
using JasperFx.MultiTenancy;
using Microsoft.Extensions.Hosting;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Runtime.Partitioning;

// GH-7007. A tenant id given in DeliveryOptions is corrected through TenantIdStyle before the message is routed, as a
// tenant id set on the bus already was. The envelope's tenant id was only corrected later, when the message was
// handled, so a rule that groups by tenant id saw the caller's casing and one tenant got two group ids
public class delivery_options_tenant_id_is_corrected_before_routing_7007 : IAsyncLifetime
{
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(PlaceTenantOrderHandler));
                opts.Durability.TenantIdStyle = TenantIdStyle.ForceLowerCase;

                opts.MessagePartitioning
                    .ByTenantId()
                    .PublishToPartitionedLocalMessaging("tenant-orders-7007", 5,
                        topology => topology.Message<PlaceTenantOrder>());
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private async Task<Envelope> handledAsync(Func<IMessageContext, Task> action)
    {
        var tracked = await _host.TrackActivity().Timeout(30.Seconds()).ExecuteAndWaitAsync(action);
        return tracked.Executed.SingleEnvelope<PlaceTenantOrder>();
    }

    [Fact]
    public async Task send_groups_by_the_corrected_tenant_id()
    {
        var envelope = await handledAsync(c =>
            c.SendAsync(new PlaceTenantOrder("options"), new DeliveryOptions { TenantId = "Contoso" }).AsTask());

        envelope.TenantId.ShouldBe("contoso");
        envelope.GroupId.ShouldBe("contoso");
    }

    [Fact]
    public async Task publish_groups_by_the_corrected_tenant_id()
    {
        var envelope = await handledAsync(c =>
            c.PublishAsync(new PlaceTenantOrder("options"), new DeliveryOptions { TenantId = "Contoso" }).AsTask());

        envelope.TenantId.ShouldBe("contoso");
        envelope.GroupId.ShouldBe("contoso");
    }

    [Fact]
    public async Task a_tenant_from_options_and_the_same_tenant_from_the_bus_reach_the_same_slot()
    {
        var fromOptions = await handledAsync(c =>
            c.SendAsync(new PlaceTenantOrder("options"), new DeliveryOptions { TenantId = "Contoso" }).AsTask());

        var fromBus = await handledAsync(c =>
        {
            c.TenantId = "Contoso";
            return c.SendAsync(new PlaceTenantOrder("bus")).AsTask();
        });

        fromOptions.GroupId.ShouldBe(fromBus.GroupId);
        fromOptions.Destination.ShouldBe(fromBus.Destination);
    }

    [Fact]
    public async Task a_message_with_no_tenant_stays_untenanted()
    {
        var envelope = await handledAsync(c => c.SendAsync(new PlaceTenantOrder("none"), new DeliveryOptions()).AsTask());

        envelope.TenantId.ShouldBeNull();
    }
}

public record PlaceTenantOrder(string TenantFrom);

public static class PlaceTenantOrderHandler
{
    public static void Handle(PlaceTenantOrder message)
    {
    }
}
