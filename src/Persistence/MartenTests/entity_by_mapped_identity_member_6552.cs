using Alba;
using IntegrationTests;
using JasperFx;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;
using Wolverine.Tracking;

namespace MartenTests;

// GH-6552, from the HotelManagement review: [Entity] tried the attribute's name, then {Type}Id, then Id, and never the
// member the store maps as the identity, so a document keyed by [Identity] public Guid BookingId had to have its name
// spelled out on every load. The store's identity member name is now the last name tried, and like the others it
// counts only for a value of the identity type. Mirrored in PolecatTests, FisherTests and EfCoreTests.
public class entity_by_mapped_identity_member_6552 : IAsyncLifetime
{
    private IAlbaHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(MappedIdentityBookingReview));
        });

        builder.Services.AddMarten(m =>
            {
                m.Connection(Servers.PostgresConnectionString);
                m.DatabaseSchemaName = "entity_mapped_identity";
                m.DisableNpgsqlLogging = true;
            })
            .UseLightweightSessions()
            .IntegrateWithWolverine();

        builder.Services.AddWolverineHttp();

        theHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Excludes.WithCondition("Not the GH-6552 endpoint", type => type != typeof(MappedIdentityBookingEndpoint));
                q.Includes.WithCondition("The GH-6552 endpoint", type => type == typeof(MappedIdentityBookingEndpoint));
            });
        }));

        await theHost.Services.GetRequiredService<IDocumentStore>().Storage.ApplyAllConfiguredChangesToDatabaseAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.DisposeAsync();
    }

    private async Task<Guid> storeBooking(string guest)
    {
        var booking = new MappedIdentityBooking { BookingId = Guid.NewGuid(), Guest = guest };
        await using var session = theHost.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        session.Store(booking);
        await session.SaveChangesAsync();
        return booking.BookingId;
    }

    [Fact]
    public async Task a_message_handler_loads_the_entity_by_the_mapped_identity_member_name()
    {
        var id = await storeBooking("Ann");
        MappedIdentityBookingReview.Reviewed = null;

        await theHost.InvokeMessageAndWaitAsync(new ReviewMappedIdentityBooking(id));

        MappedIdentityBookingReview.Reviewed.ShouldBe("Ann");
    }

    [Fact]
    public async Task an_http_endpoint_loads_the_entity_by_the_mapped_identity_member_name()
    {
        var id = await storeBooking("Bea");

        var result = await theHost.Scenario(x => x.Get.Url($"/gh-6552/marten/bookings/{id}"));

        (await result.ReadAsTextAsync()).ShouldBe("Bea");
    }

    [Fact]
    public async Task an_http_endpoint_still_answers_404_for_an_unknown_identity()
    {
        await theHost.Scenario(x =>
        {
            x.Get.Url($"/gh-6552/marten/bookings/{Guid.NewGuid()}");
            x.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task a_value_of_the_wrong_type_is_not_used()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(MismatchedIdentityBookingReview));
                opts.Services.AddMarten(m =>
                {
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = "entity_mapped_identity";
                    m.DisableNpgsqlLogging = true;
                }).IntegrateWithWolverine();
            }).StartAsync(TestContext.Current.CancellationToken);

        var ex = await Should.ThrowAsync<InvalidEntityLoadUsageException>(
            () => host.InvokeMessageAndWaitAsync(new ReviewMappedIdentityBookingByName("Ann")));

        ex.Message.ShouldContain("'BookingId', the member the store maps as the identity of MappedIdentityBooking");
    }
}

public class MappedIdentityBooking
{
    [Identity] public Guid BookingId { get; set; }
    public string Guest { get; set; } = string.Empty;
}

public record ReviewMappedIdentityBooking(Guid BookingId);

// The member has the identity's name but not its type
public record ReviewMappedIdentityBookingByName(string BookingId);

// Not named *Handler, so conventional discovery in other hosts of this assembly passes them by
public static class MappedIdentityBookingReview
{
    public static string? Reviewed { get; set; }

    public static void Handle(ReviewMappedIdentityBooking message, [Entity] MappedIdentityBooking booking)
        => Reviewed = booking.Guest;
}

public static class MismatchedIdentityBookingReview
{
    public static void Handle(ReviewMappedIdentityBookingByName message, [Entity] MappedIdentityBooking booking)
    {
    }
}

[WolverineIgnore]
public static class MappedIdentityBookingEndpoint
{
    [WolverineGet("/gh-6552/marten/bookings/{bookingId}")]
    public static string Get([Entity] MappedIdentityBooking booking) => booking.Guest;
}
