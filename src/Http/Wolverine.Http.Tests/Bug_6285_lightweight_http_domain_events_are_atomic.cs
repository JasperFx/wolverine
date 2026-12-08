using Alba;
using IntegrationTests;
using JasperFx.Resources;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.EntityFrameworkCore;
using Wolverine.Persistence;
using Wolverine.Postgresql;
using Wolverine.Tracking;

namespace Wolverine.Http.Tests.LightweightDomainEvents;

// GH-6285. lightweight_domain_events_are_atomic_5262 for a Lightweight HTTP endpoint, including one that
// persists through a storage action.
public class Bug_6285_lightweight_http_domain_events_are_atomic
{
    private static readonly Type[] EndpointTypes = [typeof(CreateOrderEndpoint), typeof(InsertOrderEndpoint)];

    [Theory]
    [InlineData(TransactionMiddlewareMode.Eager, "/lightweight-events/orders")]
    [InlineData(TransactionMiddlewareMode.Lightweight, "/lightweight-events/orders")]
    [InlineData(TransactionMiddlewareMode.Eager, "/lightweight-events/orders/insert")]
    [InlineData(TransactionMiddlewareMode.Lightweight, "/lightweight-events/orders/insert")]
    public async Task a_scraped_domain_event_is_published(TransactionMiddlewareMode mode, string url)
    {
        await using var host = await startHostAsync(mode);
        var id = Guid.NewGuid();

        await host.TrackActivity().ExecuteAndWaitAsync(_ => host.Scenario(x =>
        {
            x.Post.Json(new CreateOrder(id)).ToUrl(url);
            x.StatusCodeShouldBe(204);
        }));

        await using var db = openDatabase();
        (await db.Orders.AnyAsync(x => x.Id == id, TestContext.Current.CancellationToken)).ShouldBeTrue();
        (await db.Receipts.AnyAsync(x => x.Id == id, TestContext.Current.CancellationToken)).ShouldBeTrue();
    }

    [Theory]
    [InlineData(TransactionMiddlewareMode.Eager, "/lightweight-events/orders")]
    [InlineData(TransactionMiddlewareMode.Lightweight, "/lightweight-events/orders")]
    [InlineData(TransactionMiddlewareMode.Eager, "/lightweight-events/orders/insert")]
    [InlineData(TransactionMiddlewareMode.Lightweight, "/lightweight-events/orders/insert")]
    public async Task a_failed_event_envelope_write_rolls_back_the_entity(TransactionMiddlewareMode mode, string url)
    {
        await using var host = await startHostAsync(mode);
        var id = Guid.NewGuid();

        await using var db = openDatabase();

        await using (await InboxInsertsRejected.StartAsync(db, MessageSchema))
        {
            var result = await host.Scenario(x =>
            {
                x.Post.Json(new CreateOrder(id)).ToUrl(url);
                x.StatusCodeShouldBe(500);
            });

            // The request has to have failed on the envelope write, not on anything else
            var failure = await result.ReadAsTextAsync();
            failure.ShouldContain(typeof(DbUpdateException).FullName!);
            failure.ShouldContain("Synthetic inbox failure");
        }

        (await db.Orders.AnyAsync(x => x.Id == id, TestContext.Current.CancellationToken)).ShouldBeFalse();
    }

    private const string MessageSchema = "lightweight_http_events_messages";

    private static async Task<IAlbaHost> startHostAsync(TransactionMiddlewareMode mode)
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.ApplicationAssembly = typeof(CreateOrderEndpoint).Assembly;
            opts.Durability.Mode = DurabilityMode.Solo;

            opts.Discovery.DisableConventionalDiscovery()
                .IncludeType<OrderPlacedHandler>();

            opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, MessageSchema);
            opts.Services.AddDbContextWithWolverineIntegration<OrderContext>(x =>
                x.UseNpgsql(Servers.PostgresConnectionString));

            opts.UseEntityFrameworkCoreTransactions(mode);
            opts.PublishDomainEventsFromEntityFrameworkCore<Order, OrderPlaced>(order => order.DequeueEvents());

            opts.Policies.AutoApplyTransactions();
            opts.Policies.UseDurableLocalQueues();
            opts.PublishMessage<OrderPlaced>().ToLocalQueue("lightweight-http-events-receipts");

            opts.UseEntityFrameworkCoreWolverineManagedMigrations();
            opts.Services.AddResourceSetupOnStartup();
        });

        builder.Services.AddWolverineHttp();

        return await AlbaHost.For(builder, app =>
        {
            // What an unhandled exception looks like from outside depends on ASPNETCORE_ENVIRONMENT: the
            // developer exception page turns it into a 500 under Development (the http workflow sets it),
            // otherwise it escapes the TestServer. Report it the same way in every environment.
            app.Use(async (context, next) =>
            {
                try
                {
                    await next(context);
                }
                catch (Exception e)
                {
                    context.Response.StatusCode = 500;
                    await context.Response.WriteAsync($"{e.GetType().FullName}: {e.InnerException?.Message ?? e.Message}");
                }
            });

            app.MapWolverineEndpoints(opts =>
                opts.CustomizeHttpEndpointDiscovery(q =>
                    q.Excludes.WithCondition("Not a lightweight domain events endpoint", type => !EndpointTypes.Contains(type))));
        });
    }

    private static OrderContext openDatabase()
    {
        var options = new DbContextOptionsBuilder<OrderContext>()
            .UseNpgsql(Servers.PostgresConnectionString)
            .Options;

        return new OrderContext(options);
    }
}

public class Order
{
    private readonly List<OrderPlaced> _events = [];

    public Guid Id { get; set; }

    public void Place() => _events.Add(new OrderPlaced(Id));

    public OrderPlaced[] DequeueEvents()
    {
        var events = _events.ToArray();
        _events.Clear();
        return events;
    }
}

public class Receipt
{
    public Guid Id { get; set; }
}

public class OrderContext(DbContextOptions<OrderContext> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<Receipt> Receipts => Set<Receipt>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("lightweight_http_events_data");
    }
}

public record CreateOrder(Guid Id);

public record OrderPlaced(Guid Id);

public static class CreateOrderEndpoint
{
    [WolverinePost("/lightweight-events/orders")]
    public static void Post(CreateOrder command, OrderContext db)
    {
        var order = new Order { Id = command.Id };
        order.Place();
        db.Orders.Add(order);
    }
}

public static class InsertOrderEndpoint
{
    [WolverinePost("/lightweight-events/orders/insert")]
    public static Insert<Order> Post(CreateOrder command)
    {
        var order = new Order { Id = command.Id };
        order.Place();
        return Storage.Insert(order);
    }
}

[WolverineIgnore]
public class OrderPlacedHandler
{
    public static void Handle(OrderPlaced message, OrderContext db) => db.Receipts.Add(new Receipt { Id = message.Id });
}

public class InboxInsertsRejected : IAsyncDisposable
{
    private readonly DbContext _db;
    private readonly string _schema;

    private InboxInsertsRejected(DbContext db, string schema)
    {
        _db = db;
        _schema = schema;
    }

    public static async Task<InboxInsertsRejected> StartAsync(DbContext db, string schema)
    {
        var sql = $"""
            CREATE OR REPLACE FUNCTION {schema}.reject_envelope() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'Synthetic inbox failure'; END; $$;
            CREATE TRIGGER reject_envelope BEFORE INSERT ON {schema}.wolverine_incoming_envelopes
            FOR EACH ROW EXECUTE FUNCTION {schema}.reject_envelope();
            """;

        await db.Database.ExecuteSqlRawAsync(sql, TestContext.Current.CancellationToken);

        return new InboxInsertsRejected(db, schema);
    }

    public async ValueTask DisposeAsync()
    {
        var sql = $"""
            DROP TRIGGER reject_envelope ON {_schema}.wolverine_incoming_envelopes;
            DROP FUNCTION {_schema}.reject_envelope();
            """;

        await _db.Database.ExecuteSqlRawAsync(sql);
    }
}
