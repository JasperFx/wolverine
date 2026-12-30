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

    public record LockDoor(Guid DoorId);

    public record DoorLocked(Guid DoorId);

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
    [Collection<SharedHost<ActorSpecHost>>]
    public abstract class actors_in_the_event_model(ActorSpecHost app) : ActorSpec(app)
    {
        [BobcatRule("The event an event-sourced actor's handler returns is appended to the actor's own stream, so the Event Model lists it as an emitted event and never as a published message")]
        public class the_events_an_actor_emits(ActorSpecHost app) : actors_in_the_event_model(app)
        {
            // GH-7025
            [BobcatSpec]
            public async Task the_event_an_actor_returns_is_emitted_not_published()
            {
                await WhenTheEventModelIsDescribed(typeof(Door));

                ThenTheSliceEmits(typeof(OpenDoor), typeof(DoorOpened));
                ThenTheSlicePublishesNothing(typeof(OpenDoor));
            }
        }

        [BobcatRule("The scaffold writes a command declared against an event-sourced actor as the actor's to decide: a Handle method on the actor, and an HTTP endpoint that sends the command to it and answers 202 Accepted")]
        public class scaffolding_a_command(ActorSpecHost app) : actors_in_the_event_model(app)
        {
            // GH-7024
            [BobcatSpec]
            public void an_http_command_against_an_actor_is_sent_to_the_actor()
            {
                WhenTheSliceIsScaffolded("CloseDoor", "an HTTP command declared against the Door actor",
                    slice => slice.Pattern(SlicePattern.Command).TriggeredBy(TriggerKind.Http)
                        .Command<CloseDoor>().Against<Door>().Emits<DoorClosed>(),
                    typeof(CloseDoor), typeof(Door), typeof(DoorClosed));

                ThenTheActorDecidesIt(typeof(Door), "public DoorClosed Handle(CloseDoor command)");
                ThenTheEndpointSendsTheCommand(typeof(CloseDoor));
                ThenNothingLoadsTheActorsStream();
            }
        }

        [BobcatRule("A message declared against an event-sourced actor needs no handler of its own: Wolverine routes it to the actor's mailbox, so the scaffold only gives the actor a Handle method")]
        public class scaffolding_a_message(ActorSpecHost app) : actors_in_the_event_model(app)
        {
            // GH-7024
            [BobcatSpec]
            public void a_message_against_an_actor_is_handled_by_the_actor_alone()
            {
                WhenTheSliceIsScaffolded("LockDoor", "a message declared against the Door actor",
                    slice => slice.Pattern(SlicePattern.Command).TriggeredBy(TriggerKind.MessageHandler)
                        .Command<LockDoor>().Against<Door>().Emits<DoorLocked>(),
                    typeof(LockDoor), typeof(Door), typeof(DoorLocked));

                ThenTheActorDecidesIt(typeof(Door), "public DoorLocked Handle(LockDoor command)");
                ThenNoHandlerIsWritten(typeof(LockDoor));
                ThenNothingLoadsTheActorsStream();
            }
        }

    }
}
