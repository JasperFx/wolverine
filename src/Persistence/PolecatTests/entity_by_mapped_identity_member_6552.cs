using Alba;
using IntegrationTests;
using JasperFx;
using Polecat;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Http;
using Wolverine.Polecat;
using Wolverine.Persistence;
using Wolverine.Tracking;

namespace PolecatTests;

// GH-6552, from the HotelManagement review: [Entity] tried the attribute's name, then {Type}Id, then Id, and never the
// member the store maps as the identity, so a document keyed by [Identity] public Guid BookingId had to have its name
// spelled out on every load. The store's identity member name is now the last name tried, and like the others it
// counts only for a value of the identity type. The Polecat port of MartenTests.entity_by_mapped_identity_member_6552.
public class entity_by_mapped_identity_member_6552 : IAsyncLifetime
{
    private IAlbaHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(PolecatMappedIdentityBookingReview));
        });

        builder.Services.AddPolecat(m =>
            {
                m.ConnectionString = Servers.SqlServerConnectionString;
                m.DatabaseSchemaName = "entity_mapped_identity";
            })
            .UseLightweightSessions()
            .IntegrateWithWolverine();

        builder.Services.AddWolverineHttp();

        theHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Excludes.WithCondition("Not the GH-6552 endpoint", type => type != typeof(PolecatMappedIdentityBookingEndpoint));
                q.Includes.WithCondition("The GH-6552 endpoint", type => type == typeof(PolecatMappedIdentityBookingEndpoint));
            });
        }));

        await ((DocumentStore)theHost.Services.GetRequiredService<IDocumentStore>()).Database.ApplyAllConfiguredChangesToDatabaseAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.DisposeAsync();
    }

    private async Task<Guid> storeBooking(string guest)
    {
        var booking = new PolecatMappedIdentityBooking { BookingId = Guid.NewGuid(), Guest = guest };
        await using var session = theHost.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        session.Store(booking);
        await session.SaveChangesAsync();
        return booking.BookingId;
    }

    [Fact]
    public async Task a_message_handler_loads_the_entity_by_the_mapped_identity_member_name()
    {
        var id = await storeBooking("Ann");
        PolecatMappedIdentityBookingReview.Reviewed = null;

        await theHost.InvokeMessageAndWaitAsync(new ReviewPolecatMappedIdentityBooking(id));

        PolecatMappedIdentityBookingReview.Reviewed.ShouldBe("Ann");
    }

    [Fact]
    public async Task an_http_endpoint_loads_the_entity_by_the_mapped_identity_member_name()
    {
        var id = await storeBooking("Bea");

        var result = await theHost.Scenario(x => x.Get.Url($"/gh-6552/polecat/bookings/{id}"));

        (await result.ReadAsTextAsync()).ShouldBe("Bea");
    }

    [Fact]
    public async Task an_http_endpoint_still_answers_404_for_an_unknown_identity()
    {
        await theHost.Scenario(x =>
        {
            x.Get.Url($"/gh-6552/polecat/bookings/{Guid.NewGuid()}");
            x.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task a_value_of_the_wrong_type_is_not_used()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(PolecatMismatchedIdentityBookingReview));
                opts.Services.AddPolecat(m =>
                {
                    m.ConnectionString = Servers.SqlServerConnectionString;
                    m.DatabaseSchemaName = "entity_mapped_identity";
                    }).IntegrateWithWolverine();
            }).StartAsync(TestContext.Current.CancellationToken);

        var ex = await Should.ThrowAsync<InvalidEntityLoadUsageException>(
            () => host.InvokeMessageAndWaitAsync(new ReviewPolecatMappedIdentityBookingByName("Ann")));

        ex.Message.ShouldContain("'BookingId', the member the store maps as the identity of PolecatMappedIdentityBooking");
    }
}

public class PolecatMappedIdentityBooking
{
    [JasperFx.Identity] public Guid BookingId { get; set; }
    public string Guest { get; set; } = string.Empty;
}

public record ReviewPolecatMappedIdentityBooking(Guid BookingId);

// The member has the identity's name but not its type
public record ReviewPolecatMappedIdentityBookingByName(string BookingId);

// Not named *Handler, so conventional discovery in other hosts of this assembly passes them by
public static class PolecatMappedIdentityBookingReview
{
    public static string? Reviewed { get; set; }

    public static void Handle(ReviewPolecatMappedIdentityBooking message, [Entity] PolecatMappedIdentityBooking booking)
        => Reviewed = booking.Guest;
}

public static class PolecatMismatchedIdentityBookingReview
{
    public static void Handle(ReviewPolecatMappedIdentityBookingByName message, [Entity] PolecatMappedIdentityBooking booking)
    {
    }
}

[WolverineIgnore]
public static class PolecatMappedIdentityBookingEndpoint
{
    [WolverineGet("/gh-6552/polecat/bookings/{bookingId}")]
    public static string Get([Entity] PolecatMappedIdentityBooking booking) => booking.Guest;
}
