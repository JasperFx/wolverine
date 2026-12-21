using Alba;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Raven.Client.Documents;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Http;
using Wolverine.Persistence;
using Wolverine.RavenDb;

namespace RavenDbTests;

[Collection("raven")]
public class entity_by_mapped_identity_member_6552(DatabaseFixture fixture) : IAsyncLifetime
{
    private IDocumentStore _store = null!;
    private IAlbaHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        // RavenDB conventions must be set before the store is initialized.
        var database = fixture.StartRavenStore();
        var store = new DocumentStore { Urls = database.Urls, Database = database.Database };
        var defaultIdentity = store.Conventions.FindIdentityProperty;
        store.Conventions.FindIdentityProperty = member => member.DeclaringType == typeof(RavenBooking)
            ? member.Name == nameof(RavenBooking.BookingNumber)
            : defaultIdentity(member);
        _store = store.Initialize();

        var builder = WebApplication.CreateBuilder([]);
        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.UseRavenDbPersistence();
            opts.Services.AddSingleton(_store);
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(RavenBookingHandler));
        });
        builder.Services.AddWolverineHttp();

        _host = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Excludes.WithCondition("Other endpoints", type => type != typeof(RavenBookingEndpoint));
                q.Includes.WithCondition("Booking endpoint", type => type == typeof(RavenBookingEndpoint));
            })));
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        _store.Dispose();
    }

    private async Task<string> storeBooking()
    {
        var booking = new RavenBooking { BookingNumber = Guid.NewGuid().ToString("N"), Guest = "Ann" };
        using var session = _store.OpenAsyncSession();
        await session.StoreAsync(booking, TestContext.Current.CancellationToken);
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        return booking.BookingNumber;
    }

    [Fact]
    public async Task a_handler_loads_by_the_mapped_identity_member_name()
    {
        var number = await storeBooking();
        var guest = await _host.MessageBus().InvokeAsync<string>(new ReadBooking(number), TestContext.Current.CancellationToken);
        guest.ShouldBe("Ann");
    }

    [Fact]
    public async Task a_conventional_id_still_takes_precedence_over_the_mapped_name()
    {
        var id = await storeBooking();
        var guest = await _host.MessageBus().InvokeAsync<string>(new ReadBookingById(id, "other"), TestContext.Current.CancellationToken);
        guest.ShouldBe("Ann");
    }

    [Fact]
    public async Task an_endpoint_loads_by_the_mapped_identity_member_name()
    {
        var number = await storeBooking();
        var result = await _host.Scenario(x => x.Get.Url($"/raven/bookings/{number}"));
        (await result.ReadAsTextAsync()).ShouldBe("Ann");
    }
}

public class RavenBooking
{
    public string BookingNumber { get; set; } = null!;
    public string Guest { get; set; } = null!;
}

public record ReadBooking(string BookingNumber);
public record ReadBookingById(string Id, string BookingNumber);

[WolverineIgnore]
public static class RavenBookingHandler
{
    public static string Handle(ReadBooking command, [Entity] RavenBooking booking) => booking.Guest;
    public static string Handle(ReadBookingById command, [Entity] RavenBooking booking) => booking.Guest;
}

[WolverineIgnore]
public static class RavenBookingEndpoint
{
    [WolverineGet("/raven/bookings/{bookingNumber}")]
    public static string Get([Entity] RavenBooking booking) => booking.Guest;
}
