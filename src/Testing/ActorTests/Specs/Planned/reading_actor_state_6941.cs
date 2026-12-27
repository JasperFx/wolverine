using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6941. Tier 1, reading the last saved state with IActorRegistry.StateAsync(), is built: see reading_an_actors_state.
// Tier 2, read-only handlers served by the node that owns the actor, waits for demand (Jeremy, 4.1), so its
// specifications stay marked IF DECIDED. Reading over HTTP is not built yet either.
[BobcatFeature("Planned: reading an actor's state through the node that owns it (GH-6941)")]
public class reading_actor_state_6941
{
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
