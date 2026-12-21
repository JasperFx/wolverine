using Alba;
using Shouldly;
using WolverineWebApi.Marten;

namespace Wolverine.Http.Tests.Marten;

/// <summary>
///     GH-6747. A Marten document whose id is a raw <see cref="DateOnly" /> (Marten 10.5) loads through <c>[Entity]</c>
///     from a <c>{day}</c> route value, and a strong-typed wrapper around the day binds from the route
/// </summary>
public class date_only_entity_ids_6747 : IntegrationContext
{
    public date_only_entity_ids_6747(AppFixture fixture) : base(fixture)
    {
    }

    private async Task<DateOnly> storeRateAsync(decimal rate)
    {
        // A day no other test uses, so the document is this test's own
        var day = DateOnly.FromDateTime(DateTime.Today).AddDays(Random.Shared.Next(1000, 100_000));

        await using var session = Store.LightweightSession();
        session.Store(new DailyRate { Id = day, Rate = rate });
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);

        return day;
    }

    [Fact]
    public async Task entity_loads_by_a_date_only_route_value()
    {
        var day = await storeRateAsync(125.50m);

        var rate = await Host.GetAsJson<DailyRate>($"/daily-rates/{day:yyyy-MM-dd}");

        rate.ShouldNotBeNull();
        rate.Id.ShouldBe(day);
        rate.Rate.ShouldBe(125.50m);
    }

    [Fact]
    public async Task missing_date_only_entity_is_404()
    {
        await Scenario(x =>
        {
            x.Get.Url("/daily-rates/1901-01-01");
            x.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task unparseable_date_only_route_value_is_404()
    {
        await Scenario(x =>
        {
            x.Get.Url("/daily-rates/not-a-day");
            x.StatusCodeShouldBe(404);
        });
    }

    [Fact]
    public async Task a_date_only_wrapper_binds_from_the_route()
    {
        var day = await storeRateAsync(99m);

        var rate = await Host.GetAsJson<DailyRate>($"/daily-rates/by-wrapper/{day:yyyy-MM-dd}");

        rate.ShouldNotBeNull();
        rate.Id.ShouldBe(day);
        rate.Rate.ShouldBe(99m);
    }
}
