using JasperFx.Events;
using Shouldly;
using Wolverine;
using Wolverine.Persistence.Sagas;
using Xunit;

namespace CoreTests.Persistence.Sagas;

// GH-6842: an F# event-sourced saga is folded by a projection that overrides Evolve, which hands every event to
// ApplyWolverineEvent first, since the inherited Apply methods are only dispatched by the C# source generator
public class applying_wolverine_events_from_an_evolve_6842
{
    public class FoldedTrip : EventSourcedSaga
    {
        public Guid Id { get; set; }
    }

    public record TripBooked(string Destination);

    [Fact]
    public void saga_completed_sets_completed_at()
    {
        var trip = new FoldedTrip();
        var timestamp = new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.Zero);

        trip.ApplyWolverineEvent(new Event<SagaCompleted>(new SagaCompleted()) { Timestamp = timestamp })
            .ShouldBeTrue();

        trip.CompletedAt.ShouldBe(timestamp);
    }

    [Fact]
    public void an_archived_stream_completes_the_saga()
    {
        var trip = new FoldedTrip();
        var timestamp = new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.Zero);

        trip.ApplyWolverineEvent(new Event<Archived>(new Archived("by hand")) { Timestamp = timestamp })
            .ShouldBeTrue();

        trip.CompletedAt.ShouldBe(timestamp);
    }

    [Fact]
    public void a_compensation_event_changes_the_status()
    {
        var trip = new FoldedTrip();

        trip.ApplyWolverineEvent(new Event<SagaCompensating>(new SagaCompensating("Book", "System.Exception")))
            .ShouldBeTrue();

        trip.Status.ShouldBe(SagaStatus.Compensating);
    }

    [Fact]
    public void a_timeout_scheduled_event_records_the_latest_timeout()
    {
        var trip = new FoldedTrip();
        var timeoutId = Guid.NewGuid();

        trip.ApplyWolverineEvent(new Event<SagaTimeoutScheduled>(new SagaTimeoutScheduled("reminder", timeoutId)))
            .ShouldBeTrue();

        trip.LatestTimeoutIds!["reminder"].ShouldBe(timeoutId);
    }

    [Fact]
    public void child_saga_links_are_applied()
    {
        var trip = new FoldedTrip();

        trip.ApplyWolverineEvent(new Event<SagaParentLinked>(new SagaParentLinked("parent-1", "Some.Parent")))
            .ShouldBeTrue();
        trip.ApplyWolverineEvent(new Event<SagaChildStarted>(new SagaChildStarted("a", "Some.Child")))
            .ShouldBeTrue();

        trip.SagaLinks!.Parent.ShouldBe(new SagaParentLink("parent-1", "Some.Parent"));
        trip.SagaLinks.Children.ShouldBe([new ChildSagaLink("a", "Some.Child")]);
    }

    [Fact]
    public void the_application_events_are_left_to_the_evolve()
    {
        var trip = new FoldedTrip();

        trip.ApplyWolverineEvent(new Event<TripBooked>(new TripBooked("Lisbon"))).ShouldBeFalse();

        trip.CompletedAt.ShouldBeNull();
        trip.Status.ShouldBe(SagaStatus.Active);
    }
}
