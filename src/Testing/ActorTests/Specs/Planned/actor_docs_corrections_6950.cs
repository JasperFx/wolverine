using Bobcat;
using Bobcat.Xunit;

namespace ActorTests.Specs.Planned;

// GH-6950. Documentation corrections and additions: no product change. The issue's statements describe SHIPPED
// behaviour, so each corrected sentence in the docs can be reviewed against a specification.
//
// Made real, in the folder above. Where running one showed the issue's statement to be wrong, the real specification
// says what the code does:
//   - Idle passivation and the completed purge on the application's clock: already "Idle passivation" and "Keeping
//     completed actors", whose time is the application's clock.
//   - Last activity: "The actor registry". It is stamped from the application's clock when the actor is recorded,
//     and CHANGED: a message an Active actor handles afterwards does not move it.
//   - An invoke leaves the owner's copy a version behind: already "Actor mailboxes" (a change from outside the
//     mailbox is caught by the version check).
//   - Invokes: "Invoking a message for an actor" and "An invoked message for an actor, and timeouts". CHANGED: two
//     overlapping invokes do not end with one failing. Both succeed; the loser runs again against a fresh load.
//     Two actors that invoke each other: the first actor's message is tried twice and dead-lettered, and each
//     attempt's pong and echo are saved.
//   - Members that are not saved: "Members that are not saved with an actor's state".
//   - What a slot loads when it starts: "A slot changes owner" and "Idle passivation". CHANGED: a type's idle timeout
//     does not decide it. A starting slot loads every Active actor, and leaves a Passivated one for its next message.
//
//   - An invoke from a node that does not own the actor's slot: "Actors on a cluster of two nodes", which runs two
//     real nodes in one process.
//   - The hung-owner fence: "The hung-owner fence of a database queue slot". CHANGED: the specifications say what a
//     slot's listener reports (not fenced, or holding its lock). They do not count database connections.
//   - A node that stops cleanly: "A node of the cluster stops" says its slots, actors and reminders carry on on the
//     surviving node. It makes no claim about how long that takes.
//
//   - One hot actor and its slot's back pressure: "One hot actor and its slot". CHANGED: the slot can take in more
//     than its maximum before it stops, because the limit is checked on a timer.
//   - An event-sourced actor through EF Core: "Actor types refused at startup". CHANGED: EF Core's own refusal is never
//     reached, because the message store's lightweight saga tables take the actor first. The application started, and
//     every message of the actor failed; it is now refused at startup for having no event store.
//
// Still Pending below, and why (13.4): how long a killed or a stopped node's slots have no owner with the default
// settings takes a minute and more of real time, and a node cannot be killed from inside its own process. They belong
// to the durability chaos rig (GH-6937), which kills real processes; they stay here as the record until it has them.
//
// Settled since, and dropped from here: the storage refusals of RavenDB and CosmosDB, and a MySQL or Oracle message
// store with no actor tables. Every message store now holds actors ("Actors in a RavenDB message store", "Actors in a
// CosmosDB message store", "Actors in an Oracle message store", and the actor store compliance facts).
// 13.1 and 13.2 are in the docs with their specifications ("Actor types refused at startup", "An invoked message for
// an actor, and timeouts"), and 13.3 links the planned issues from "What's Not Here" in from-orleans-and-akka.md.
//
// "Invoked" below means a message for an actor that the caller runs and waits on (InvokeAsync), as opposed to one
// that is sent to the actor.
//
// Not specified, and why:
//   - "Anything that works on a global partitioned topology works for actors" is a statement about which slot
//     transports have actor tests, not a behaviour. It follows slot transport coverage GH-6938.
//   - What goes wrong when the slot count, an actor type's alias, tenant placement or a type's own topology is
//     changed node by node: the issue asks for it to be written down without saying what it is (GH-6946 adds the guard).
//   - "A handler in a mailbox is not cancelled when its slot is released": the issue says this is from reading the
//     code and must be confirmed first.
[BobcatFeature("Planned for the chaos rig: how long a lost node's slots wait (GH-6950, GH-6937)")]
public class actor_docs_corrections_6950
{
    [BobcatSpec(Pending = true, Rule = "A killed node's slots start elsewhere once the node is noticed missing, about a minute later with the default settings")]
    public void a_killed_nodes_slots_wait_for_the_stale_node_timeout()
    {
        // Given two nodes with the default settings: a node is stale after 1 minute, and health is checked every 10 seconds
        // And device A's slot is owned by the first node

        // When the first node is killed

        // Then device A's slot has no owner for at least 1 minute
        // And the second node starts device A's slot no later than about 1 minute and 10 seconds after the kill
        // And a reading sent to device A in between is handled once the slot has started, and is not lost
    }

    [BobcatSpec(Pending = true, Rule = "A cleanly stopped node's slots start elsewhere at the leader's next health check, about 10 seconds with the default settings")]
    public void a_stopped_nodes_slots_start_at_the_leaders_next_check()
    {
        // Given two nodes with the default settings, where health is checked every 10 seconds
        // And device A's slot is owned by the node that is not the leader

        // When that node is stopped cleanly

        // Then it stops all of its slots before it is gone
        // And the leader starts device A's slot at its next health check, within about 10 seconds
    }
}
