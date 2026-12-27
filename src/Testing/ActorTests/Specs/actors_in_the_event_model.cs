using ActorTests.Specs.EventModel;
using Bobcat;
using Bobcat.Xunit;
using JasperFx.Events.EventModeling;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;

// A namespace of its own: these actor types belong to no application that starts
namespace ActorTests.Specs.EventModel
{
    public record OpenDoor(Guid DoorId);

    public record DoorOpened(Guid DoorId);

    public record CloseDoor(Guid DoorId);

    public record DoorClosed(Guid DoorId);

    /// <summary>An event-sourced actor whose handler returns the event it appends to its own stream</summary>
    [WolverineIgnore]
    [Actor("door")]
    public class Door : EventSourcedActor
    {
        public Guid Id { get; set; }
        public bool IsOpen { get; set; }

        public DoorOpened? Handle(OpenDoor command) => IsOpen ? null : new DoorOpened(Id);

        public void Apply(DoorOpened e) => IsOpen = true;
        public void Apply(DoorClosed e) => IsOpen = false;
    }
}

namespace ActorTests.Specs
{
    // What describe-event-model and scaffold say about an actor. Neither starts a service; the application of
    // ActorSpecHost is not involved
    [BobcatFeature("Actors in the Event Model")]
    public class actors_in_the_event_model(ActorSpecHost app) : ActorSpec(app), IClassFixture<ActorSpecHost>
    {
        // GH-7025
        [BobcatSpec(Rule = "The event an event-sourced actor's handler returns is appended to the actor's own stream, so the Event Model lists it as an emitted event and never as a published message")]
        public async Task the_event_an_actor_returns_is_emitted_not_published()
        {
            await WhenTheEventModelIsDescribed(typeof(Door));

            ThenTheSliceEmits(typeof(OpenDoor), typeof(DoorOpened));
            ThenTheSlicePublishesNothing(typeof(OpenDoor));
        }

    }
}
