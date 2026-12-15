using IntegrationTests;
using JasperFx;
using JasperFx.Resources;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.Persistence;
using Wolverine.SqlServer;
using Wolverine.Tracking;
using Xunit;

namespace EfCoreTests;

// GH-6552, the EF Core half for messages: [Entity] now also looks for a value named after the property EF Core maps as
// the entity's primary key, here BookingId through HasKey(), with the key's type. The HTTP half is
// Wolverine.Http.Tests.Persistence.entity_by_mapped_identity_member_on_ef_core_6552. Mirrors the Marten, Polecat and
// Fisher suites of the same name.
[Collection("sqlserver")]
public class entity_by_mapped_identity_member_6552 : IAsyncLifetime
{
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(MappedKeyBookingReview));

                opts.Services.AddDbContextWithWolverineIntegration<MappedKeyDbContext>(o =>
                {
                    o.UseSqlServer(Servers.SqlServerConnectionString);
                });

                opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, "mapped_key");
                opts.UseEntityFrameworkCoreTransactions();
                opts.UseEntityFrameworkCoreWolverineManagedMigrations();
                opts.Policies.AutoApplyTransactions();
                opts.Services.AddResourceSetupOnStartup(StartupAction.ResetState);
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task a_message_handler_loads_the_entity_by_the_mapped_key_property_name()
    {
        var booking = new MappedKeyBooking { BookingId = Guid.NewGuid(), Guest = "Ann" };
        using (var scope = _host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MappedKeyDbContext>();
            db.Bookings.Add(booking);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        MappedKeyBookingReview.Reviewed = null;

        await _host.InvokeMessageAndWaitAsync(new ReviewMappedKeyBooking(booking.BookingId));

        MappedKeyBookingReview.Reviewed.ShouldBe("Ann");
    }

    [Fact]
    public async Task a_value_of_the_wrong_type_is_not_used()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(MismatchedKeyBookingReview));

                opts.Services.AddDbContextWithWolverineIntegration<MappedKeyDbContext>(o =>
                {
                    o.UseSqlServer(Servers.SqlServerConnectionString);
                });

                opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, "mapped_key");
                opts.UseEntityFrameworkCoreTransactions();
            }).StartAsync(TestContext.Current.CancellationToken);

        var ex = await Should.ThrowAsync<InvalidEntityLoadUsageException>(
            () => host.InvokeMessageAndWaitAsync(new ReviewMappedKeyBookingByName("Ann")));

        ex.Message.ShouldContain("'BookingId', the member the store maps as the identity of MappedKeyBooking");
    }
}

public class MappedKeyDbContext : DbContext
{
    public MappedKeyDbContext(DbContextOptions<MappedKeyDbContext> options) : base(options)
    {
    }

    public DbSet<MappedKeyBooking> Bookings { get; set; } = null!;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.MapWolverineEnvelopeStorage();

        modelBuilder.Entity<MappedKeyBooking>(map =>
        {
            map.ToTable("mapped_key_bookings");

            // Neither Id nor MappedKeyBookingId, so only the mapping knows the key
            map.HasKey(x => x.BookingId);
            map.Property(x => x.Guest);
        });
    }
}

public class MappedKeyBooking
{
    public Guid BookingId { get; set; }
    public string Guest { get; set; } = string.Empty;
}

public record ReviewMappedKeyBooking(Guid BookingId);

// The member has the key's name but not its type
public record ReviewMappedKeyBookingByName(string BookingId);

// Not named *Handler, so conventional discovery in other hosts of this assembly passes them by
public static class MappedKeyBookingReview
{
    public static string? Reviewed { get; set; }

    public static void Handle(ReviewMappedKeyBooking message, [Entity] MappedKeyBooking booking)
        => Reviewed = booking.Guest;
}

public static class MismatchedKeyBookingReview
{
    public static void Handle(ReviewMappedKeyBookingByName message, [Entity] MappedKeyBooking booking)
    {
    }
}
