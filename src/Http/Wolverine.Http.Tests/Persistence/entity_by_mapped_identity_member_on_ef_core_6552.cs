using Alba;
using IntegrationTests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.EntityFrameworkCore;
using Wolverine.Persistence;
using Wolverine.Postgresql;

namespace Wolverine.Http.Tests.Persistence;

// GH-6552, the EF Core half over HTTP: an [Entity] endpoint loads by the route value named after the property EF Core
// maps as the primary key (BookingId, through HasKey()), with no name spelled out. The message half is
// EfCoreTests.entity_by_mapped_identity_member_6552; the Marten, Polecat and Fisher suites of the same name cover both.
public class entity_by_mapped_identity_member_on_ef_core_6552 : IAsyncLifetime
{
    private IAlbaHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Services.AddDbContextWithWolverineIntegration<Gh6552DbContext>(x =>
            x.UseNpgsql(Servers.PostgresConnectionString));

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.ApplicationAssembly = typeof(entity_by_mapped_identity_member_on_ef_core_6552).Assembly;
            opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "gh6552");
            opts.UseEntityFrameworkCoreTransactions();
            opts.Discovery.DisableConventionalDiscovery();
        });

        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddWolverineHttp();

        theHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Excludes.WithCondition("Not the GH-6552 endpoint", type => type != typeof(Gh6552BookingEndpoint));
                q.Includes.WithCondition("The GH-6552 endpoint", type => type == typeof(Gh6552BookingEndpoint));
            });
        }));

        using var scope = theHost.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Gh6552DbContext>();
        await db.Database.ExecuteSqlRawAsync(
            """
            create schema if not exists gh6552;
            create table if not exists gh6552.bookings ("BookingId" uuid primary key, "Guest" varchar(200) not null);
            """, TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.DisposeAsync();
    }

    [Fact]
    public async Task an_http_endpoint_loads_the_entity_by_the_mapped_key_property_name()
    {
        var booking = new Gh6552Booking { BookingId = Guid.NewGuid(), Guest = "Bea" };
        using (var scope = theHost.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Gh6552DbContext>();
            db.Bookings.Add(booking);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var result = await theHost.Scenario(x => x.Get.Url($"/gh-6552/ef/bookings/{booking.BookingId}"));

        (await result.ReadAsTextAsync()).ShouldBe("Bea");
    }

    [Fact]
    public void the_api_description_carries_the_route_value_as_the_key_type_and_the_404()
    {
        var description = theHost.Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>()
            .ApiDescriptionGroups.Items.SelectMany(x => x.Items)
            .Single(x => x.RelativePath == "gh-6552/ef/bookings/{bookingId}");

        var parameter = description.ParameterDescriptions.Single(x => x.Name == "bookingId");
        parameter.Type.ShouldBe(typeof(Guid));
        description.SupportedResponseTypes.ShouldContain(x => x.StatusCode == 404);
    }

    [Fact]
    public async Task an_unknown_key_is_still_a_404()
    {
        await theHost.Scenario(x =>
        {
            x.Get.Url($"/gh-6552/ef/bookings/{Guid.NewGuid()}");
            x.StatusCodeShouldBe(404);
        });
    }
}

public class Gh6552DbContext : DbContext
{
    public Gh6552DbContext(DbContextOptions<Gh6552DbContext> options) : base(options)
    {
    }

    public DbSet<Gh6552Booking> Bookings => Set<Gh6552Booking>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Gh6552Booking>(map =>
        {
            map.ToTable("bookings", "gh6552");

            // Neither Id nor Gh6552BookingId, so only the mapping knows the key
            map.HasKey(x => x.BookingId);
        });
    }
}

public class Gh6552Booking
{
    public Guid BookingId { get; set; }
    public string Guest { get; set; } = string.Empty;
}

// [WolverineIgnore]d so other hosts scanning this assembly, which map no Gh6552Booking, never build it
[WolverineIgnore]
public static class Gh6552BookingEndpoint
{
    [WolverineGet("/gh-6552/ef/bookings/{bookingId}")]
    public static string Get([Entity] Gh6552Booking booking) => booking.Guest;
}
