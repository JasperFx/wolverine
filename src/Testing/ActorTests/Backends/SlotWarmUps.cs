using System.Diagnostics;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Runtime.Partitioning;
using Wolverine.Tracking;

namespace ActorTests.Backends;

/// <summary>A message that does nothing, sent to a slot so that the slot catches up</summary>
public record SlotWarmUp(int Slot);

/// <summary>
///     The same for a second topology, an actor type on slots of its own: a message type may be published through only one
///     partitioned topology
/// </summary>
public record OwnSlotsWarmUp(int Slot);

public static class SlotWarmUpHandler
{
    public static void Handle(SlotWarmUp message)
    {
        // Nothing to do: getting here is the point
    }

    public static void Handle(OwnSlotsWarmUp message)
    {
    }
}

/// <summary>
///     GH-7122. A slot on a message broker that has just started on a node catches up by a round trip: its messages go
///     through the slot's queue until one of them has come back through the node's own listener. A specification that
///     expects the local shortcut, or waits for the slot to catch up, sends one of these to each of the node's slots
///     first. On the database queues a slot catches up by itself, and this finds nothing to do
/// </summary>
public static class SlotWarmUps
{
    /// <summary>
    ///     Make <see cref="SlotWarmUp" /> a message of the actor topology, so it is routed to a slot. A host with an actor
    ///     type on slots of its own includes it in that topology too
    /// </summary>
    public static void Include(WolverineOptions opts, GlobalPartitionedMessageTopology topology)
    {
        opts.Discovery.IncludeType(typeof(SlotWarmUpHandler));
        topology.Message<SlotWarmUp>();
    }

    /// <summary>The same for a second topology, an actor type on slots of its own</summary>
    public static void IncludeInOwnSlots(WolverineOptions opts, GlobalPartitionedMessageTopology topology)
    {
        opts.Discovery.IncludeType(typeof(SlotWarmUpHandler));
        topology.Message<OwnSlotsWarmUp>();
    }

    /// <summary>Until every slot <paramref name="host" /> owns has caught up, send each that hasn't a warm-up</summary>
    public static async Task CatchUpAsync(IHost host, TimeSpan timeout)
    {
        var runtime = host.GetRuntime();
        var slots = runtime.ActorRuntime()!.AllSlots().ToArray();
        var started = Stopwatch.GetTimestamp();
        var sent = long.MinValue;

        while (true)
        {
            var behind = slots.Where(x => x.IsOwned && x.External.GlobalPartitionCatchUp is { IsCaughtUp: false }).ToArray();
            if (behind.Length == 0) return;

            if (Stopwatch.GetElapsedTime(started) > timeout)
            {
                throw new TimeoutException(
                    $"Slot(s) {string.Join(", ", behind.Select(x => x.External.Uri))} did not catch up within {timeout}");
            }

            // Again now and then, in case one was sent before the slot's listener started
            if (sent == long.MinValue || Stopwatch.GetElapsedTime(sent) > 2.Seconds())
            {
                foreach (var slot in behind)
                {
                    // A topology of its own (ForActor<T>().GlobalPartitioned()) has a slot count of its own. Each message
                    // goes only through the topology that includes its type, if any does
                    var slotCount = slots.Count(x => ReferenceEquals(x.Topology, slot.Topology));
                    var options = new DeliveryOptions
                        { GroupId = groupIdFor(slot.Index, slotCount, runtime.Options.MessagePartitioning) };
                    await host.MessageBus().PublishAsync(new SlotWarmUp(slot.Index), options);
                    await host.MessageBus().PublishAsync(new OwnSlotsWarmUp(slot.Index), options);
                }

                sent = Stopwatch.GetTimestamp();
            }

            await Task.Delay(20);
        }
    }

    private static string groupIdFor(int slot, int slotCount, MessagePartitioningRules rules) =>
        Enumerable.Range(0, 10_000).Select(x => $"warm-up-{x}")
            .First(x => new Envelope { GroupId = x }.SlotForSending(slotCount, rules) == slot);
}
