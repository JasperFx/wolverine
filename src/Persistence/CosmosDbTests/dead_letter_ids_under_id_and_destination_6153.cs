using System.Net;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.CosmosDb.Internals;
using Wolverine.Persistence.Durability.DeadLetterManagement;

namespace CosmosDbTests;

/// <summary>
/// GH-6153. Under <see cref="MessageIdentity.IdAndDestination" /> a dead letter's document id now includes the
/// destination, so one envelope id dead lettered at two destinations keeps both dead letters (the shared compliance
/// suite covers that). These pin the backward compatibility: IdOnly keeps <c>deadletter|{id}</c>, and a dead letter
/// written under the old <c>deadletter|{id}</c> shape is still found, replayed, edited and discarded by id, with no
/// migration
/// </summary>
[Collection("cosmosdb")]
public class dead_letter_ids_under_id_and_destination_6153
{
    private readonly AppFixture _fixture;

    public dead_letter_ids_under_id_and_destination_6153(AppFixture fixture)
    {
        _fixture = fixture;
    }

    private CosmosDbMessageStore storeFor(MessageIdentity identity)
    {
        var options = new WolverineOptions();
        options.Durability.MessageIdentity = identity;
        return new CosmosDbMessageStore(_fixture.Client, AppFixture.DatabaseName, _fixture.Container, options);
    }

    private static Envelope envelopeAt(string destination, Guid? id = null)
    {
        var envelope = ObjectMother.Envelope();
        envelope.Id = id ?? envelope.Id;
        envelope.Destination = new Uri(destination);
        return envelope;
    }

    private async Task<bool> deadLetterExistsAsync(string id)
    {
        try
        {
            await _fixture.Container.ReadItemAsync<DeadLetterMessage>(id,
                new PartitionKey(DocumentTypes.DeadLetterPartition),
                cancellationToken: TestContext.Current.CancellationToken);
            return true;
        }
        catch (CosmosException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    [Fact]
    public async Task id_only_keeps_the_original_dead_letter_id()
    {
        await _fixture.ClearAll();
        var store = storeFor(MessageIdentity.IdOnly);

        var envelope = envelopeAt("stub://one");
        await store.Inbox.MoveToDeadLetterStorageAsync(envelope, new DivideByZeroException("one"));

        (await deadLetterExistsAsync($"deadletter|{envelope.Id}")).ShouldBeTrue();
    }

    [Fact]
    public async Task a_new_dead_letter_under_id_and_destination_includes_the_destination()
    {
        await _fixture.ClearAll();
        var store = storeFor(MessageIdentity.IdAndDestination);

        var envelope = envelopeAt("rabbitmq://queue/orders?durable=true#tag");
        await store.Inbox.MoveToDeadLetterStorageAsync(envelope, new DivideByZeroException("one"));

        var id = store.DeadLetterIdFor(envelope);
        id.ShouldStartWith($"deadletter|{envelope.Id}|");
        id.IndexOfAny(['/', '\\', '?', '#']).ShouldBe(-1, "Cosmos DB point reads miss an id with these characters");

        (await deadLetterExistsAsync(id)).ShouldBeTrue();
        (await deadLetterExistsAsync($"deadletter|{envelope.Id}")).ShouldBeFalse();
    }

    [Fact]
    public async Task a_dead_letter_with_no_destination_keeps_the_original_id()
    {
        await _fixture.ClearAll();
        var store = storeFor(MessageIdentity.IdAndDestination);

        var envelope = ObjectMother.Envelope();
        envelope.Destination = null;
        await store.Inbox.MoveToDeadLetterStorageAsync(envelope, new DivideByZeroException("one"));

        (await deadLetterExistsAsync($"deadletter|{envelope.Id}")).ShouldBeTrue();
    }

    [Fact]
    public async Task a_dead_letter_stored_under_the_old_id_is_still_found_and_managed_by_id()
    {
        await _fixture.ClearAll();
        var ct = TestContext.Current.CancellationToken;

        // Written the way every version before GH-6153 wrote it
        var legacy = envelopeAt("stub://one");
        await storeFor(MessageIdentity.IdOnly).Inbox
            .MoveToDeadLetterStorageAsync(legacy, new DivideByZeroException("legacy"));
        (await deadLetterExistsAsync($"deadletter|{legacy.Id}")).ShouldBeTrue();

        var store = storeFor(MessageIdentity.IdAndDestination);

        (await store.DeadLetters.DeadLetterEnvelopeByIdAsync(legacy.Id)).ShouldNotBeNull()
            .ExceptionMessage.ShouldBe("legacy");

        (await store.DeadLetters.QueryAsync(new DeadLetterEnvelopeQuery([legacy.Id]), ct))
            .Envelopes.ShouldHaveSingleItem();

        (await store.DeadLetters.ReplayMatchingAsync(new DeadLetterEnvelopeQuery([legacy.Id]), ct))
            .Affected.ShouldBe(1);
        (await store.DeadLetters.DeadLetterEnvelopeByIdAsync(legacy.Id))!.Replayable.ShouldBeTrue();

        await store.DeadLetters.EditAndReplayAsync(legacy.Id, [9, 9, 9], ct);
        (await store.DeadLetters.DeadLetterEnvelopeByIdAsync(legacy.Id))!.Envelope.Data.ShouldBe(new byte[] { 9, 9, 9 });

        (await store.DeadLetters.DiscardMatchingAsync(new DeadLetterEnvelopeQuery([legacy.Id]), ct))
            .Affected.ShouldBe(1);
        (await store.DeadLetters.DeadLetterEnvelopeByIdAsync(legacy.Id)).ShouldBeNull();
    }

    [Fact]
    public async Task old_and_new_dead_letters_for_one_id_are_found_together_and_both_replayed()
    {
        await _fixture.ClearAll();
        var ct = TestContext.Current.CancellationToken;

        var legacy = envelopeAt("stub://one");
        await storeFor(MessageIdentity.IdOnly).Inbox
            .MoveToDeadLetterStorageAsync(legacy, new DivideByZeroException("legacy"));

        var store = storeFor(MessageIdentity.IdAndDestination);
        var current = envelopeAt("stub://two", legacy.Id);
        await store.Inbox.StoreIncomingAsync(current);
        await store.Inbox.MoveToDeadLetterStorageAsync(current, new DivideByZeroException("current"));

        var found = await store.DeadLetters.QueryAsync(new DeadLetterEnvelopeQuery([legacy.Id]), ct);
        found.Envelopes.Select(x => x.ExceptionMessage).OrderBy(x => x).ShouldBe(["current", "legacy"]);

        // GH-6154. Both go back into the inbox, each at its own destination
        await store.DeadLetters.ReplayMatchingAsync(new DeadLetterEnvelopeQuery([legacy.Id]), ct);
        (await store.MoveReplayableDeadLettersToIncomingAsync(NullLogger.Instance, ct)).ShouldBe(2);

        var incoming = await store.Admin.AllIncomingAsync();
        incoming.Count(x => x.Id == legacy.Id).ShouldBe(2);
        incoming.ShouldContain(x => x.Id == legacy.Id && x.Destination == legacy.Destination);
        incoming.ShouldContain(x => x.Id == current.Id && x.Destination == current.Destination);
    }
}
