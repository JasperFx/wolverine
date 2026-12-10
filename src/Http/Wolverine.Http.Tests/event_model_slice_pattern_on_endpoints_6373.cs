using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Http.Diagnostics;
using Wolverine.Persistence.EventSourcing;

namespace Wolverine.Http.Tests;

// GH-6373: [SlicePattern] on a Wolverine.HTTP endpoint method used to be ignored, so the HotelManagement sample's
// stand-in endpoints for its outside feeds (the weekly clock, the guests' phones) claimed Command against the
// Translation slices they feed. A route says how a request arrives, not why: the declaration wins on an endpoint
// as it does on a message handler.
public class event_model_slice_pattern_on_endpoints_6373
{
    [Fact]
    public void a_declaration_on_the_endpoint_method_is_the_slice_pattern()
    {
        var slice = HttpEventModelSource.ForChain(HttpChain.ChainFor<OutsideFeedEndpoints>(x => OutsideFeedEndpoints.TickTheClock(null!)));

        slice.Name.ShouldBe(nameof(ClockTicked));
        slice.Pattern.ShouldBe(SlicePattern.Translation);
        slice.TriggerKind.ShouldBe(TriggerKind.Http);
    }

    [Fact]
    public void a_declaration_on_the_endpoint_type_applies_to_its_methods_and_the_method_wins()
    {
        HttpEventModelSource.ForChain(HttpChain.ChainFor<NightlyJobEndpoints>(x => x.RunNightly(null!)))
            .Pattern.ShouldBe(SlicePattern.Automation);

        HttpEventModelSource.ForChain(HttpChain.ChainFor<NightlyJobEndpoints>(x => x.ImportPartnerFeed(null!)))
            .Pattern.ShouldBe(SlicePattern.Translation);
    }

    [Fact]
    public void without_a_declaration_a_route_is_still_a_command()
    {
        HttpEventModelSource.ForChain(HttpChain.ChainFor<OutsideFeedEndpoints>(x => OutsideFeedEndpoints.ReportPosition(null!)))
            .Pattern.ShouldBe(SlicePattern.Command);
    }
}

public record ClockTicked(DateOnly OccurredAt);
public record PositionReported(string Guest, bool AtTheHotel);
public record RunNightlyJob(DateOnly Night);
public record PartnerFeedArrived(string Partner);

public class OutsideFeedEndpoints
{
    // Stands in for a clock outside the domain: the request is handed straight to the handler that translates it
    [WolverinePost("/api/outside-6373/clock")]
    [EmptyResponse]
    [SlicePattern(SlicePattern.Translation)]
    public static ClockTicked TickTheClock(ClockTicked tick) => tick;

    [WolverinePost("/api/outside-6373/positions")]
    [EmptyResponse]
    public static PositionReported ReportPosition(PositionReported position) => position;
}

[SlicePattern(SlicePattern.Automation)]
public class NightlyJobEndpoints
{
    [WolverinePost("/api/jobs-6373/nightly")]
    public string RunNightly(RunNightlyJob command) => "started";

    [WolverinePost("/api/jobs-6373/partner-feed")]
    [SlicePattern(SlicePattern.Translation)]
    public string ImportPartnerFeed(PartnerFeedArrived feed) => "imported";
}
