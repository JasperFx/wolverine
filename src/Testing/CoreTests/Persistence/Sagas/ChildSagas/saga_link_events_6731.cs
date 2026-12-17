using Shouldly;
using Wolverine;
using Wolverine.Persistence.Sagas;
using Xunit;

namespace CoreTests.Persistence.Sagas.ChildSagas;

// GH-6731: an event-sourced saga's links are Wolverine's own events, applied to SagaLinks
public class saga_link_events_6731
{
    public class LinkedTrip : EventSourcedSaga
    {
        public Guid Id { get; set; }
    }

    [Fact]
    public void the_link_events_are_registered_with_the_other_framework_events()
    {
        var aliases = EventSourcedSagaRegistration.FrameworkEvents.ToDictionary(x => x.EventType, x => x.Alias);

        aliases[typeof(SagaChildStarted)].ShouldBe("wolverine_saga_child_started");
        aliases[typeof(SagaChildFinished)].ShouldBe("wolverine_saga_child_finished");
        aliases[typeof(SagaParentLinked)].ShouldBe("wolverine_saga_parent_linked");
    }

    [Fact]
    public void the_events_build_the_links()
    {
        var trip = new LinkedTrip();

        trip.Apply(new SagaParentLinked("parent-1", "Some.Parent"));
        trip.Apply(new SagaChildStarted("a", "Some.Child"));
        trip.Apply(new SagaChildStarted("b", "Some.Child"));
        trip.Apply(new SagaChildFinished("a", ChildSagaOutcome.Completed));

        trip.SagaLinks!.Parent.ShouldBe(new SagaParentLink("parent-1", "Some.Parent"));
        trip.SagaLinks.Children.ShouldBe([new ChildSagaLink("b", "Some.Child")]);
    }

    [Fact]
    public void applying_an_event_twice_changes_nothing()
    {
        // The store's Inline snapshot may apply an event to an instance Wolverine already changed while the handler ran
        var trip = new LinkedTrip();
        var started = new SagaChildStarted("a", "Some.Child");

        trip.Apply(started);
        trip.Apply(started);
        trip.SagaLinks!.Children.Count.ShouldBe(1);

        trip.Apply(new SagaParentLinked("parent-1", "Some.Parent"));
        trip.Apply(new SagaParentLinked("parent-2", "Some.Parent"));
        trip.SagaLinks.Parent!.Id.ShouldBe("parent-1");

        var finished = new SagaChildFinished("a", ChildSagaOutcome.Cancelled) { Reason = "stop" };
        trip.Apply(finished);
        trip.Apply(finished);
        trip.SagaLinks.Children.ShouldBeEmpty();
    }

    [Fact]
    public void the_running_children_are_those_kept_and_started_less_those_finished()
    {
        var trip = new LinkedTrip();
        trip.Apply(new SagaChildStarted("a", "Some.Child"));

        var running = SagaLinkEvents.RunningChildren(trip, [
            new SagaChildStarted("a", "Some.Child"),
            new SagaChildStarted("b", "Some.Child"),
            new SagaChildStarted("c", "Some.Child"),
            new SagaChildFinished("c", ChildSagaOutcome.Cancelled)
        ]);

        running.Select(x => x.Id).ShouldBe(["a", "b"]);
    }
}
