using ActorTests.Specs.Outages;
using Bobcat;
using Bobcat.Runtime;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.Util;

namespace ActorTests.Specs;

// GH-7092. The steps about messages that fail because the database cannot be reached
public abstract partial class ActorSpec
{
    // The retries wait for real, and the durability agent looks for replayed and scheduled messages every few seconds
    private static readonly TimeSpan OutageSettles = 60.Seconds();

    [Given("the database cannot be reached for the next {times} attempt(s) of {id}")]
    public void GivenUnreachable(int times, Guid id) => UnreachableDatabase.FailsNext(id, times);

    [Given("the database cannot be reached for {times} attempt(s) of {id}, once it has visited {stops} stop(s)")]
    public void GivenUnreachableAfter(int times, Guid id, int stops) => UnreachableDatabase.FailsNext(id, times, stops);

    [Given("{message} has failed {times} time(s), and is waiting for its retry")]
    public async Task GivenWaitingForItsRetry(ScanPallet message, int times)
    {
        await App.Host.MessageBus().SendAsync(message);
        await SpecAssert.EventuallyAsync("attempts", () => UnreachableDatabase.AttemptsOf(message.PalletId).Count, times,
            timeout: OutageSettles);
    }

    [Given("{message} is waiting in its pallet's mailbox")]
    public async Task GivenWaitingBehind(ScanPallet message)
    {
        var expected = queueOf(typeof(Pallet), message.PalletId) + 1;
        await App.Host.MessageBus().SendAsync(message);
        await SpecAssert.EventuallyAsync("waiting in the mailbox", () => queueOf(typeof(Pallet), message.PalletId), expected,
            timeout: OutageSettles);
    }

    [When("{message} is sent, and is handled while the pallet {other} still waits for its retry")]
    public async Task WhenHandledMeanwhile(ScanPallet message, Guid other)
    {
        var before = UnreachableDatabase.AttemptsOf(other).Count;
        await App.Host.MessageBus().SendAsync(message);
        await SpecAssert.EventuallyAsync("scans",
            async () => string.Join(", ", (await storedActorStateAsync<Pallet>(message.PalletId))?.Scans ?? []),
            message.Location, timeout: OutageSettles);
        SpecAssert.Check("attempts of the other pallet", UnreachableDatabase.AttemptsOf(other).Count, before);
    }

    [When("this node gives up the slot of the pallet {id} during the wait")]
    public Task WhenSlotGivenUpDuringACooldown(Guid id) => giveUpTheSlotAsync(typeof(Pallet), id);

    [When("the dead letters of {messageType} are replayed")]
    public async Task WhenReplayed(Type messageType)
    {
        var host = App.Host;

        #region sample_replay_dead_letters_of_an_actor

        // Every dead letter of this message type. The query can also narrow by exception type, time and more
        var store = host.Services.GetRequiredService<IMessageStore>();
        await store.DeadLetters.ReplayAsync(
            new DeadLetterEnvelopeQuery { MessageType = messageType.ToMessageTypeName() },
            CancellationToken.None);

        #endregion
    }

    [Then("the pallet {id} goes on to store the scans {scans}")]
    public Task ThenPalletScans(Guid id, string scans) =>
        SpecAssert.EventuallyAsync("scans",
            async () => string.Join(", ", (await storedActorStateAsync<Pallet>(id))?.Scans ?? []), scans,
            timeout: OutageSettles);

    [Then("the crate {id} goes on to store the scans {scans}")]
    public Task ThenCrateScans(Guid id, string scans) =>
        SpecAssert.EventuallyAsync("scans",
            async () => string.Join(", ", (await storedActorStateAsync<Crate>(id))?.Scans ?? []), scans,
            timeout: OutageSettles);

    [Then("the pallet {id} has stored no scans")]
    public async Task ThenNoPalletScans(Guid id) =>
        SpecAssert.Check("scans", (await storedActorStateAsync<Pallet>(id))?.Scans.Count ?? -1, 0);

    [Then("the route {id} goes on to visit {stops} stop(s)")]
    public Task ThenRouteVisits(Guid id, int stops) =>
        SpecAssert.EventuallyAsync("stops visited", async () => (await storedActorStateAsync<DeliveryRoute>(id))?.Visited ?? -1,
            stops, timeout: OutageSettles);

    [Then("the route {id} has visited {stops} stop(s), and has no message left to go on with")]
    public async Task ThenRouteStopped(Guid id, int stops)
    {
        SpecAssert.Check("stops visited", (await storedActorStateAsync<DeliveryRoute>(id))?.Visited ?? -1, stops);
        SpecAssert.Check("waiting in the mailbox", queueOf(typeof(DeliveryRoute), id), 0);
        await SpecAssert.EventuallyAsync("messages in the inbox and outbox", () => envelopesNotFinishedAsync(), 0, timeout: Timeout);
    }

    // The whole application's: the classes of this assembly run one after another, and each host has its own schema
    private async Task<int> envelopesNotFinishedAsync()
    {
        var counts = await theRuntime.Storage.Admin.FetchCountsAsync();
        return counts.Incoming + counts.Scheduled + counts.Outgoing;
    }

    [Then("the attempts of {id} were numbered {attempts}")]
    public void ThenAttemptsNumbered(Guid id, string attempts) =>
        SpecAssert.Check("attempts", string.Join(", ", UnreachableDatabase.AttemptsOf(id)), attempts);

    [Then("{count} {messageType} message(s) are in the dead letter queue")]
    public Task ThenInTheDeadLetterQueue(int count, Type messageType) =>
        SpecAssert.EventuallyAsync("dead-lettered", async () => (int)(await theRuntime.Storage.DeadLetters.QueryAsync(
            new DeadLetterEnvelopeQuery { MessageType = messageType.ToMessageTypeName() }, CancellationToken.None)).TotalCount,
            count, timeout: OutageSettles);
}
