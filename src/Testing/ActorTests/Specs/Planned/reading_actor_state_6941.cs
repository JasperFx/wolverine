using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6941. Planned, not built. Reading an actor's state without waiting behind its mailbox. The first tier reads the
// last saved state from storage, on any node. The second tier, read-only handlers served by the node that owns the
// actor, needs Jeremy's sign-off before anyone starts, so its specifications are marked IF DECIDED.
//
// Open question (Jeremy's): the second tier (read-only handlers on the owning node): yes, no, or wait for demand?
// Open question (Jeremy's): does a read of the saved state hand back the actor itself, or must the caller give a
// projection so that nobody is handed an actor they could change?
// Open question (Jeremy's): the shape of the tenant argument when reading an actor that belongs to a tenant.
[BobcatFeature("Planned: reading an actor's state without waiting behind its mailbox (GH-6941)")]
public class reading_actor_state_6941
{
    [BobcatSpec(Pending = true, Rule = "An actor's last saved state can be read on any node")]
    public void the_saved_state_is_read_on_the_node_that_owns_the_actor()
    {
        // Given a device with the readings 20.5 and 21.0, held in memory on this node

        // When the device's state is read on this node

        // Then the answer has the readings 20.5 and 21.0
    }

    [BobcatSpec(Pending = true, Rule = "An actor's last saved state can be read on any node")]
    public void the_saved_state_is_read_on_a_node_that_does_not_own_the_actor()
    {
        // Given two nodes that share the slots between them
        // And a device with the readings 20.5 and 21.0 whose slot the second node owns

        // When the device's state is read on the first node

        // Then the answer has the readings 20.5 and 21.0
        // And the device is not held in memory on the first node
    }

    [BobcatSpec(Pending = true, Rule = "An actor's last saved state can be read on any node")]
    public void reading_an_actor_that_does_not_exist_answers_with_nothing()
    {
        // Given no device was ever registered under the id "sensor-42"

        // When the state of device "sensor-42" is read

        // Then the answer is that there is no such device
        // And no device "sensor-42" is registered or held in memory
    }

    [BobcatSpec(Pending = true, Rule = "An actor's last saved state can be read on any node")]
    public void the_saved_state_is_read_from_every_kind_of_actor_storage()
    {
        // Given a device with the reading 20.5, stored in the lightweight saga tables, as a Marten document,
        // through EF Core, in Polecat or in Fisher

        // When the device's state is read

        // Then the answer has the reading 20.5
    }

    [BobcatSpec(Pending = true, Rule = "An event-sourced actor's state is read from its latest snapshot")]
    public void an_event_sourced_actors_state_is_read()
    {
        // Given an event-sourced device whose stream has the readings 20.5 and 21.0

        // When the device's state is read

        // Then the answer has the readings 20.5 and 21.0
    }

    [BobcatSpec(Pending = true, Rule = "A tenant's actor is read from that tenant's storage")]
    public void the_same_id_in_two_tenants_reads_two_different_actors()
    {
        // Given tenants "red" and "blue", each with a database of its own
        // And device "sensor-42" of tenant "red" has the reading 20.5
        // And device "sensor-42" of tenant "blue" has the reading 30.0

        // When the state of device "sensor-42" of tenant "blue" is read

        // Then the answer has the reading 30.0
    }

    [BobcatSpec(Pending = true, Rule = "A read of the saved state never waits behind the actor's mailbox")]
    public void a_read_is_answered_while_100_messages_wait()
    {
        // Given a device with the reading 20.5
        // And 100 more readings are waiting in its mailbox

        // When the device's state is read

        // Then the answer comes back without waiting for any of the 100 readings
        // And the answer has the state as it was last saved
    }

    [BobcatSpec(Pending = true, Rule = "A read of the saved state never waits behind the actor's mailbox")]
    public void a_read_is_answered_while_a_long_step_runs()
    {
        // Given a backfill in the middle of a long-running step
        // And the backfill's saved state says it has not finished

        // When the backfill's state is read

        // Then the answer comes back while the step is still running
        // And the answer says the backfill has not finished
    }

    [BobcatSpec(Pending = true, Rule = "A read of the saved state is behind by at most the message that is running right now")]
    public void a_read_does_not_see_the_message_that_is_still_running()
    {
        // Given a device whose reading 20.5 has been saved
        // And the device is in the middle of handling the reading 21.0, which has not been saved yet

        // When the device's state is read

        // Then the answer has the reading 20.5 only
    }

    [BobcatSpec(Pending = true, Rule = "A read hands back a copy of its own that is never the actor in the slot")]
    public void changing_what_a_read_returned_does_not_change_the_actor()
    {
        // Given a device held in memory with the reading 20.5
        // And its state was read, and the caller added the reading 99.0 to what it was given

        // When the device receives the reading 21.0

        // Then the device has the readings 20.5 and 21.0, and no 99.0
    }

    [BobcatSpec(Pending = true, Rule = "A read hands back a copy of its own that is never the actor in the slot")]
    public void reading_a_passivated_actor_does_not_bring_it_into_memory()
    {
        // Given a device with the reading 20.5 that has been passivated

        // When the device's state is read

        // Then the answer has the reading 20.5
        // And the device is still not held in memory, and is still registered as passivated
    }

    [BobcatSpec(Pending = true, Rule = "Over HTTP, a GET can answer with an actor's saved state")]
    public void an_http_get_reads_an_actors_saved_state()
    {
        // Given a device with the readings 20.5 and 21.0
        // And an HTTP endpoint that loads a device by its id from storage and returns it

        // When the endpoint is called with a GET for that device

        // Then the response is 200, with the readings 20.5 and 21.0
        // And the request did not go through the device's mailbox
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: read-only handlers are built, and a read is served between two messages, ahead of the backlog")]
    public void a_read_only_handler_is_answered_while_100_messages_wait()
    {
        // Given a device held in memory with the reading 20.5, in the middle of handling the reading 21.0
        // And 100 more readings are waiting in its mailbox

        // When a caller asks the device's read-only handler for its latest reading

        // Then the read is served as soon as the reading 21.0 has finished, before any of the 100
        // And the answer is 21.0, from the copy in memory
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: read-only handlers are built, and a read is routed to the node that owns the actor like an ask")]
    public void a_read_only_handler_is_reached_from_another_node()
    {
        // Given two nodes that share the slots between them
        // And a device with the reading 20.5 whose slot the second node owns

        // When a caller on the first node asks the device's read-only handler for its latest reading

        // Then the read is served on the second node
        // And the caller on the first node gets 20.5
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: read-only handlers are built, and a read has a timeout like an ask")]
    public void a_read_only_handler_that_is_not_served_in_time_times_out()
    {
        // Given a device in the middle of a message that takes 10 seconds
        // And a caller that will wait up to 5 seconds

        // When the caller asks the device's read-only handler for its latest reading

        // Then the caller is told the read timed out after 5 seconds
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: read-only handlers are built, and a read saves nothing")]
    public void a_read_only_handler_leaves_the_actor_as_it_was()
    {
        // Given a device held in memory with the reading 20.5, saved at version 3

        // When a caller asks the device's read-only handler for its latest reading

        // Then the answer is 20.5
        // And the device's saved state is still at version 3
        // And the device's next message runs against the same copy in memory
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: read-only handlers are built, and a read during a long-running step is answered from storage and says so")]
    public void a_read_during_a_long_step_is_answered_from_the_saved_state()
    {
        // Given a backfill in the middle of a long-running step
        // And the backfill's saved state says 3 pages are done

        // When a caller asks the backfill's read-only handler how many pages are done

        // Then the answer is 3, without waiting for the step to end
        // And the answer is marked as read from storage, not from the copy in memory
    }

    [BobcatSpec(Pending = true, Rule = "IF DECIDED: read-only handlers are built, and a read handler that changes the actor is caught in the checking mode")]
    public void a_read_only_handler_that_changes_the_actor_is_caught()
    {
        // Given the application runs in the mode that checks read-only handlers
        // And a device whose read-only handler adds the reading 99.0 to the device

        // When a caller asks that read-only handler

        // Then the change is caught, by comparing the device's state before and after the read
        // And it is reported that the read-only handler changed the device's state
    }
}
