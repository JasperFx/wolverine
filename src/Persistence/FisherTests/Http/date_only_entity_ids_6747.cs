using Alba;
using Fisher;
using IntegrationTests;
using JasperFx;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Fisher;
using Wolverine.Http;
using Wolverine.Persistence;
using Wolverine.Tracking;

namespace FisherTests.Http;

// GH-6747. A Fisher document whose id is a raw DateOnly (Fisher 2.2) loads through [Entity] from a {day} route value and
// from a message, and a strong-typed wrapper around the day binds from the route. The Fisher port of
// Wolverine.Http.Tests.Marten.date_only_entity_ids_6747.
public class date_only_entity_ids_6747 : IAsyncLifetime
{
    private IAlbaHost theHost = null!;
    private FisherTestDatabase theDatabase = null!;

    public async ValueTask InitializeAsync()
    {
        theDatabase = Servers.CreateDatabase("date_only_entity_ids");

        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(FisherDailyRateReview));
        });

        builder.Services.AddFisher(m =>
            {
                m.Connection(theDatabase.ConnectionString);
                m.AutoCreateSchemaObjects = AutoCreate.All;
            })
            .ApplyAllDatabaseChangesOnStartup()
            .IntegrateWithWolverine();

        builder.Services.AddWolverineHttp();

        theHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Excludes.WithCondition("Not the GH-6747 endpoints", type => type != typeof(FisherDailyRateEndpoints));
                q.Includes.WithCondition("The GH-6747 endpoints", type => type == typeof(FisherDailyRateEndpoints));
            });
        }));
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.DisposeAsync();
        theDatabase.Dispose();
    }

    private async Task<DateOnly> storeRateAsync(decimal rate)
    {
        // A day no other test uses, so the document is this test's own
        var day = DateOnly.FromDateTime(DateTime.Today).AddDays(Random.Shared.Next(1000, 100_000));

        await using var session = theHost.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        session.Store(new FisherDailyRate { Id = day, Rate = rate });
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);

        return day;
    }

    [Fact]
    public async Task entity_loads_by_a_date_only_route_value()
    {
        var day = await storeRateAsync(125.50m);

        var rate = await theHost.GetAsJson<FisherDailyRate>($"/gh-6747/fisher/daily-rates/{day:yyyy-MM-dd}");

        rate.ShouldNotBeNull();
        rate.Id.ShouldBe(day);
        rate.Rate.ShouldBe(125.50m);
    }

    [Fact]
    public async Task missing_date_only_entity_is_404()
    {
        await theHost.Scenario(x =>
        {
            x.Get.Url("/gh-6747/fisher/daily-rates/1901-01-01");
            x.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task unparseable_date_only_route_value_is_404()
    {
        await theHost.Scenario(x =>
        {
            x.Get.Url("/gh-6747/fisher/daily-rates/not-a-day");
            x.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task a_date_only_wrapper_binds_from_the_route()
    {
        var day = await storeRateAsync(99m);

        var rate = await theHost.GetAsJson<FisherDailyRate>($"/gh-6747/fisher/daily-rates/by-wrapper/{day:yyyy-MM-dd}");

        rate.ShouldNotBeNull();
        rate.Id.ShouldBe(day);
        rate.Rate.ShouldBe(99m);
    }

    [Fact]
    public async Task a_message_handler_loads_the_entity_by_a_date_only_id()
    {
        var day = await storeRateAsync(42m);
        FisherDailyRateReview.Reviewed = null;

        await theHost.InvokeMessageAndWaitAsync(new ReviewFisherDailyRate(day));

        FisherDailyRateReview.Reviewed.ShouldBe(42m);
    }
}

public class FisherDailyRate
{
    public DateOnly Id { get; set; }
    public decimal Rate { get; set; }
}

// A strong-typed wrapper around the day, bound from the route through its single value
public readonly record struct FisherRateDay(DateOnly Value);

public record ReviewFisherDailyRate(DateOnly Id);

// Not named *Handler, so conventional discovery in other hosts of this assembly passes it by
public static class FisherDailyRateReview
{
    public static decimal? Reviewed { get; set; }

    public static void Handle(ReviewFisherDailyRate message, [Entity] FisherDailyRate rate) => Reviewed = rate.Rate;
}

[WolverineIgnore]
public static class FisherDailyRateEndpoints
{
    // GET /gh-6747/fisher/daily-rates/2026-12-24
    [WolverineGet("/gh-6747/fisher/daily-rates/{day}")]
    public static FisherDailyRate Get([Entity("day")] FisherDailyRate rate) => rate;

    // GET /gh-6747/fisher/daily-rates/by-wrapper/2026-12-24
    [WolverineGet("/gh-6747/fisher/daily-rates/by-wrapper/{day}")]
    public static async Task<FisherDailyRate?> GetByWrapper(FisherRateDay day, IQuerySession session)
    {
        return await session.LoadAsync<FisherDailyRate>(day.Value);
    }
}
