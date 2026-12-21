using Marten;
using Wolverine.Http;
using Wolverine.Persistence;

namespace WolverineWebApi.Marten;

// GH-6747: a document identified by a raw DateOnly (Marten 10.5), loaded by [Entity] from a {day} route value

public class DailyRate
{
    public DateOnly Id { get; set; }
    public decimal Rate { get; set; }
}

// A strong-typed wrapper around the day, bound from the route through its single value
public readonly record struct RateDay(DateOnly Value);

public static class DailyRateEndpoints
{
    // GET /daily-rates/2026-12-24
    [WolverineGet("/daily-rates/{day}")]
    public static DailyRate Get([Entity("day")] DailyRate rate) => rate;

    // GET /daily-rates/by-wrapper/2026-12-24
    [WolverineGet("/daily-rates/by-wrapper/{day}")]
    public static async Task<DailyRate?> GetByWrapper(RateDay day, IQuerySession session)
    {
        return await session.LoadAsync<DailyRate>(day.Value);
    }
}
