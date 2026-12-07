using Raven.Client.Documents;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.RavenDb.Internals;

namespace RavenDbTests;

/// <summary>
/// GH-6153. Under <see cref="MessageIdentity.IdAndDestination" /> a dead letter's document id now includes the
/// destination, so one envelope id dead lettered at two destinations keeps both dead letters (the shared compliance
/// suite covers that). These pin the backward compatibility: IdOnly keeps <c>dlq/{id}</c>, and a dead letter written
/// under the old <c>dlq/{id}</c> shape is still found, replayed, edited and discarded by id, with no migration
/// </summary>
[Collection("raven")]
public class dead_letter_ids_under_id_and_destination_6153
{
    private readonly DatabaseFixture _fixture;

    public dead_letter_ids_under_id_and_destination_6153(DatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    private static RavenDbMessageStore storeFor(IDocumentStore documents, MessageIdentity identity)
    {
        var options = new WolverineOptions();
        options.Durability.MessageIdentity = identity;
        return new RavenDbMessageStore(documents, options);
    }

    private static Envelope envelopeAt(string destination, Guid? id = null)
    {
        var envelope = ObjectMother.Envelope();
        envelope.Id = id ?? envelope.Id;
        envelope.Destination = new Uri(destination);
        return envelope;
    }

    private static async Task<DeadLetterMessage?> loadAsync(IDocumentStore documents, string id)
    {
        using var session = documents.OpenAsyncSession();
        return await session.LoadAsync<DeadLetterMessage>(id, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task id_only_keeps_the_original_dead_letter_id()
    {
        using var documents = _fixture.StartRavenStore();
        var store = storeFor(documents, MessageIdentity.IdOnly);

        var envelope = envelopeAt("stub://one");
        await store.Inbox.MoveToDeadLetterStorageAsync(envelope, new DivideByZeroException("one"));

        (await loadAsync(documents, $"dlq/{envelope.Id}")).ShouldNotBeNull();
    }

    [Fact]
    public async Task a_new_dead_letter_under_id_and_destination_includes_the_destination()
    {
        using var documents = _fixture.StartRavenStore();
        var store = storeFor(documents, MessageIdentity.IdAndDestination);

        var envelope = envelopeAt("stub://one");
        await store.Inbox.MoveToDeadLetterStorageAsync(envelope, new DivideByZeroException("one"));

        (await loadAsync(documents, $"dlq/{store.IdentityFor(envelope)}")).ShouldNotBeNull();
        (await loadAsync(documents, $"dlq/{envelope.Id}")).ShouldBeNull();
    }

    [Fact]
    public async Task a_dead_letter_with_no_destination_keeps_the_original_id()
    {
        using var documents = _fixture.StartRavenStore();
        var store = storeFor(documents, MessageIdentity.IdAndDestination);

        var envelope = ObjectMother.Envelope();
        envelope.Destination = null;
        await store.Inbox.MoveToDeadLetterStorageAsync(envelope, new DivideByZeroException("one"));

        (await loadAsync(documents, $"dlq/{envelope.Id}")).ShouldNotBeNull();
    }

    [Fact]
    public async Task a_dead_letter_stored_under_the_old_id_is_still_found_and_managed_by_id()
    {
        using var documents = _fixture.StartRavenStore();

        // Written the way every version before GH-6153 wrote it
        var legacy = envelopeAt("stub://one");
        await storeFor(documents, MessageIdentity.IdOnly).Inbox
            .MoveToDeadLetterStorageAsync(legacy, new DivideByZeroException("legacy"));
        (await loadAsync(documents, $"dlq/{legacy.Id}")).ShouldNotBeNull();

        var store = storeFor(documents, MessageIdentity.IdAndDestination);
        var ct = TestContext.Current.CancellationToken;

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
    public async Task old_and_new_dead_letters_for_one_id_are_found_together()
    {
        using var documents = _fixture.StartRavenStore();

        var legacy = envelopeAt("stub://one");
        await storeFor(documents, MessageIdentity.IdOnly).Inbox
            .MoveToDeadLetterStorageAsync(legacy, new DivideByZeroException("legacy"));

        var store = storeFor(documents, MessageIdentity.IdAndDestination);
        var current = envelopeAt("stub://two", legacy.Id);
        await store.Inbox.MoveToDeadLetterStorageAsync(current, new DivideByZeroException("current"));

        var found = await store.DeadLetters.QueryAsync(new DeadLetterEnvelopeQuery([legacy.Id]),
            TestContext.Current.CancellationToken);
        found.Envelopes.Select(x => x.ExceptionMessage).OrderBy(x => x).ShouldBe(["current", "legacy"]);
    }
}
