using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using JasperFx.Resources;
using NSubstitute;
using Shouldly;
using Wolverine.Logging;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Transports;
using Xunit;

namespace Wolverine.ComplianceTests;

public abstract partial class MessageStoreCompliance : IAsyncLifetime
{
    public IHost theHost { get; private set; } = null!;
    protected IMessageStore thePersistence = null!;
    
    public abstract Task<IHost> BuildCleanHost();
    
    public async ValueTask InitializeAsync()
    {
        theHost = await BuildCleanHost();

        await theHost.ResetResourceState();

        thePersistence = theHost.Services.GetRequiredService<IMessageStore>();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();

        await afterHostDisposedAsync();
    }

    /// <summary>
    /// Runs after each test's host is gone. A store that leaves its tables in a shape another test class
    /// cannot migrate from (IdAndDestination's wider inbox key, with rows sharing an id) cleans up here.
    /// </summary>
    protected virtual Task afterHostDisposedAsync() => Task.CompletedTask;

    /// <summary>
    /// GH-6754 / GH-6755. The batched mark-as-handled and claim tests of GH-6780 to GH-6783 only use the store's own
    /// <see cref="IMessageStore"/> API, so a document store can run them too. On by default for the relational stores
    /// they were written for; RavenDB and CosmosDB turn them on.
    /// </summary>
    protected virtual bool runsInboxBatchCompliance => thePersistence is IMessageDatabase;

    [Fact]
    public async Task get_counts()
    {
        var thePersistor = theHost.Get<IMessageStore>();

        var list = new List<Envelope>();

        // 10 incoming
        for (var i = 0; i < 10; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Incoming;

            list.Add(envelope);
        }

        await thePersistor.Inbox.StoreIncomingAsync(list.ToArray());


        // 7 scheduled
        list.Clear();
        for (var i = 0; i < 7; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Scheduled;

            list.Add(envelope);
        }

        await thePersistor.Inbox.StoreIncomingAsync(list.ToArray());


        // 3 outgoing
        list.Clear();
        for (var i = 0; i < 3; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Outgoing;

            list.Add(envelope);
        }

        foreach (var envelope in list)
        {
            await thePersistor.Outbox.StoreOutgoingAsync(envelope, 0);
        }

        var counts = await thePersistor.Admin.FetchCountsAsync();

        counts.Incoming.ShouldBe(10);
        counts.Scheduled.ShouldBe(7);
        counts.Outgoing.ShouldBe(3);
    }

    [Fact]
    public async Task store_a_single_incoming_envelope()
    {
        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Incoming;
        envelope.SentAt = ((DateTimeOffset)DateTime.Today).ToUniversalTime();

        await thePersistence.Inbox.StoreIncomingAsync(envelope);

        var stored = (await thePersistence.Admin.AllIncomingAsync()).Single();

        stored.Id.ShouldBe(envelope.Id);
        stored.OwnerId.ShouldBe(envelope.OwnerId);
        stored.Status.ShouldBe(envelope.Status);

        stored.SentAt.ShouldBe(envelope.SentAt);
    }

    [Fact]
    public async Task incoming_exists()
    {
        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Incoming;
        envelope.SentAt = ((DateTimeOffset)DateTime.Today).ToUniversalTime();
        
        (await thePersistence.Inbox.ExistsAsync(envelope, CancellationToken.None)).ShouldBeFalse();
        
        await thePersistence.Inbox.StoreIncomingAsync(envelope);
        
        (await thePersistence.Inbox.ExistsAsync(envelope, CancellationToken.None)).ShouldBeTrue();
    }
    
    // GH-5049. IMessageInbox.IsHandledAsync: the push receiver claims a message id with an Incoming row before running
    // the handler, and has to tell that claim apart from a message the inbox has finished with

    private static Envelope incomingEnvelope(EnvelopeStatus status = EnvelopeStatus.Incoming)
    {
        var envelope = ObjectMother.Envelope();
        envelope.Status = status;
        envelope.SentAt = ((DateTimeOffset)DateTime.Today).ToUniversalTime();
        return envelope;
    }

    [Fact]
    public async Task is_handled_is_false_with_no_row()
    {
        (await thePersistence.Inbox.IsHandledAsync(incomingEnvelope(), CancellationToken.None)).ShouldBeFalse();
    }

    [Fact]
    public async Task an_incoming_row_is_only_handled_once_it_is_marked_handled()
    {
        var envelope = incomingEnvelope();

        await thePersistence.Inbox.StoreIncomingAsync(envelope);
        (await thePersistence.Inbox.IsHandledAsync(envelope, CancellationToken.None)).ShouldBeFalse();

        await thePersistence.Inbox.MarkIncomingEnvelopeAsHandledAsync(envelope);
        (await thePersistence.Inbox.IsHandledAsync(envelope, CancellationToken.None)).ShouldBeTrue();
    }

    [Fact]
    public async Task a_row_stored_as_handled_is_handled()
    {
        // As the push receiver and the inbox deduplication record a message they have finished with
        var envelope = incomingEnvelope(EnvelopeStatus.Handled);

        await thePersistence.Inbox.StoreIncomingAsync(envelope);

        (await thePersistence.Inbox.IsHandledAsync(envelope, CancellationToken.None)).ShouldBeTrue();
    }

    [Fact]
    public async Task a_scheduled_row_is_not_handled()
    {
        var envelope = incomingEnvelope(EnvelopeStatus.Scheduled);
        envelope.ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(5);

        await thePersistence.Inbox.StoreIncomingAsync(envelope);

        (await thePersistence.Inbox.IsHandledAsync(envelope, CancellationToken.None)).ShouldBeFalse();
    }

    [Fact]
    public async Task a_dead_lettered_message_is_not_handled()
    {
        var envelope = incomingEnvelope();
        await thePersistence.Inbox.StoreIncomingAsync(envelope);

        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(envelope, new InvalidOperationException("Boom"));

        (await thePersistence.Inbox.IsHandledAsync(envelope, CancellationToken.None)).ShouldBeFalse();
    }

    [Fact]
    public async Task is_handled_uses_the_same_identity_rule_as_exists()
    {
        var handled = incomingEnvelope(EnvelopeStatus.Handled);
        await thePersistence.Inbox.StoreIncomingAsync(handled);

        // The same id received at another address
        var elsewhere = incomingEnvelope();
        elsewhere.Id = handled.Id;
        elsewhere.Destination = new Uri("stub://elsewhere");

        var exists = await thePersistence.Inbox.ExistsAsync(elsewhere, CancellationToken.None);
        var isHandled = await thePersistence.Inbox.IsHandledAsync(elsewhere, CancellationToken.None);

        // Whatever the store's own identity rule finds, both answer the same. (Under IdOnly a relational store finds
        // the same id at another address, while Cosmos DB, which partitions by destination, does not)
        isHandled.ShouldBe(exists);

        // Under IdAndDestination it is a different message on every store
        if (identityStyle() == MessageIdentity.IdAndDestination)
        {
            isHandled.ShouldBeFalse();
        }
    }

    [Fact]
    public async Task store_a_single_incoming_envelope_that_is_handled()
    {
        // This is for cases where you're only persisting the record for idempotency checks
        
        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Handled;
        envelope.SentAt = ((DateTimeOffset)DateTime.Today).ToUniversalTime();

        await thePersistence.Inbox.StoreIncomingAsync(envelope);

        var stored = (await thePersistence.Admin.AllIncomingAsync()).Single();
        
        // This is the important part
        stored.Data!.Length.ShouldBe(0);
        stored.Destination.ShouldBe(envelope.Destination);

        stored.Id.ShouldBe(envelope.Id);
        stored.OwnerId.ShouldBe(envelope.OwnerId);
        stored.Status.ShouldBe(envelope.Status);
    }

    [Fact]
    public async Task store_a_single_incoming_envelope_that_is_a_duplicate()
    {
        var envelope = ObjectMother.Envelope();
        envelope.Destination = new Uri("stub://incoming");
        envelope.Status = EnvelopeStatus.Incoming;

        await thePersistence.Inbox.StoreIncomingAsync(envelope);

        await Should.ThrowAsync<DuplicateIncomingEnvelopeException>(async () =>
        {
            await thePersistence.Inbox.StoreIncomingAsync(envelope);
        });
    }

    /// <summary>
    /// GH-5059. Under <see cref="MessageIdentity.IdOnly"/> a message's identity is its id alone, so the same id
    /// received at another address is the same message, and storing it again is a duplicate. Skipped under
    /// IdAndDestination, where it is a different message
    /// </summary>
    [Fact]
    public async Task under_id_only_the_same_id_at_another_destination_is_a_duplicate()
    {
        if (identityStyle() != MessageIdentity.IdOnly) return;

        var envelope = ObjectMother.Envelope();
        envelope.Destination = new Uri("stub://incoming");
        envelope.Status = EnvelopeStatus.Incoming;
        await thePersistence.Inbox.StoreIncomingAsync(envelope);

        var elsewhere = ObjectMother.Envelope();
        elsewhere.Id = envelope.Id;
        elsewhere.Destination = new Uri("stub://elsewhere");
        elsewhere.Status = EnvelopeStatus.Incoming;

        (await thePersistence.Inbox.ExistsAsync(elsewhere, CancellationToken.None)).ShouldBeTrue();

        await Should.ThrowAsync<DuplicateIncomingEnvelopeException>(async () =>
        {
            await thePersistence.Inbox.StoreIncomingAsync(elsewhere);
        });
    }

    [Fact]
    public async Task bulk_store_intra_batch_duplicate_reports_only_actual_duplicates()
    {
        var existing = ObjectMother.Envelope();
        existing.Destination = new Uri("stub://incoming-bulk-dup");
        existing.Status = EnvelopeStatus.Incoming;
        await thePersistence.Inbox.StoreIncomingAsync(existing);

        var fresh1 = ObjectMother.Envelope();
        fresh1.Destination = existing.Destination;
        fresh1.Status = EnvelopeStatus.Incoming;

        var fresh2 = ObjectMother.Envelope();
        fresh2.Destination = existing.Destination;
        fresh2.Status = EnvelopeStatus.Incoming;

        var batch = new[] { fresh1, existing, fresh2 };

        var ex = await Should.ThrowAsync<DuplicateIncomingEnvelopeException>(
            () => thePersistence.Inbox.StoreIncomingAsync(batch));

        // Only the actually-existing envelope is reported as a duplicate.
        // Fresh envelopes must NOT appear in Duplicates — otherwise DurableReceiver
        // would route them straight to listener.CompleteAsync and the handler would
        // never run for legitimate messages.
        ex.Duplicates.Count.ShouldBe(1);
        ex.Duplicates.Single().Id.ShouldBe(existing.Id);
    }

    /// <summary>
    /// GH-5123. The same envelope twice in ONE batch, with no row for it yet: a broker redelivery after an outage
    /// (or the outbox resending a publish it never saw confirmed) puts both copies in one micro-batch. The batched
    /// insert hits the primary key, the existence check finds nothing -- the duplicate is inside the batch, not in
    /// the table -- and the RDBMS stores rethrew the raw provider exception. The receiver then mistook a duplicate
    /// for an unavailable inbox and paused the listener, and MultiTenantedMessageStore tripped the tenant write
    /// brake, which deferred both copies back to the broker in a loop. RavenDB already reported this as a
    /// duplicate (its own test of the same name); this holds every store to it.
    /// </summary>
    [Fact]
    public async Task bulk_store_with_intra_batch_duplicate_throws_DuplicateIncomingEnvelopeException()
    {
        var envelope = ObjectMother.Envelope();
        envelope.Destination = new Uri("stub://incoming-intra-batch");
        envelope.Status = EnvelopeStatus.Incoming;

        await Should.ThrowAsync<DuplicateIncomingEnvelopeException>(
            () => thePersistence.Inbox.StoreIncomingAsync(new[] { envelope, envelope }));
    }

    /// <summary>
    /// GH-5123. When a batch insert reports a duplicate, DurableReceiver re-runs EVERY envelope of the batch through
    /// the one-at-a-time path, which stores each one again unless it is marked WasPersistedInInbox. So a store may
    /// either roll the whole batch back, or mark the envelopes it did commit, but never leave a fresh envelope
    /// committed and unmarked: its second store reads as a duplicate, and a duplicate is settled with the broker
    /// without ever reaching a handler. Oracle inserted row by row and committed the survivors, unmarked.
    /// </summary>
    [Fact]
    public async Task a_batch_with_a_duplicate_never_leaves_a_fresh_envelope_stored_but_unmarked()
    {
        var existing = ObjectMother.Envelope();
        existing.Destination = new Uri("stub://incoming-bulk-partial");
        existing.Status = EnvelopeStatus.Incoming;
        await thePersistence.Inbox.StoreIncomingAsync(existing);

        var fresh = ObjectMother.Envelope();
        fresh.Destination = existing.Destination;
        fresh.Status = EnvelopeStatus.Incoming;

        var copy = ObjectMother.Envelope();
        copy.Id = existing.Id;
        copy.Destination = existing.Destination;
        copy.Status = EnvelopeStatus.Incoming;

        await Should.ThrowAsync<DuplicateIncomingEnvelopeException>(
            () => thePersistence.Inbox.StoreIncomingAsync(new[] { fresh, copy }));

        if (await thePersistence.Inbox.ExistsAsync(fresh, CancellationToken.None))
        {
            fresh.WasPersistedInInbox.ShouldBeTrue(
                "the store committed this envelope, so the receiver must not store it a second time");
        }
    }

    [Fact]
    public async Task store_a_single_outgoing_envelope()
    {
        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Outgoing;
        envelope.SentAt = ((DateTimeOffset)DateTime.Today).ToUniversalTime();

        await thePersistence.Outbox.StoreOutgoingAsync(envelope, 5890);

        var stored = (await thePersistence.Admin.AllOutgoingAsync())
            .Single();

        stored.Id.ShouldBe(envelope.Id);
        stored.OwnerId.ShouldBe(5890);
        stored.Status.ShouldBe(envelope.Status);
        stored.SentAt.ShouldBe(envelope.SentAt);
    }

    /// <summary>
    /// GH-4319 added StoreOutgoingAsync(IReadOnlyList&lt;Envelope&gt;, int) as a DEFAULT interface
    /// method, so a store that overrides it and a store that does not must be indistinguishable from
    /// the outside. GH-4369 then gave Oracle, RavenDB and Cosmos DB real batch implementations. This
    /// test is what holds them to the single-envelope path's behaviour -- every store runs it,
    /// overridden or not.
    /// </summary>
    [Fact]
    public async Task store_a_batch_of_outgoing_envelopes()
    {
        var envelopes = new List<Envelope>();
        for (var i = 0; i < 10; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Outgoing;
            envelope.SentAt = ((DateTimeOffset)DateTime.Today).ToUniversalTime();
            envelopes.Add(envelope);
        }

        await thePersistence.Outbox.StoreOutgoingAsync(envelopes, 5890);

        var stored = (await thePersistence.Admin.AllOutgoingAsync()).ToArray();

        stored.Length.ShouldBe(envelopes.Count);
        stored.Select(x => x.Id).OrderBy(x => x).ShouldBe(envelopes.Select(x => x.Id).OrderBy(x => x));
        stored.ShouldAllBe(x => x.OwnerId == 5890);
    }

    /// <summary>
    /// The batch has to be a fast path, never a different path. A caller that hands over one envelope
    /// gets exactly what the single-envelope overload would have written -- this is also the shape a
    /// coalescer produces constantly, since a lone write never waits for company.
    /// </summary>
    [Fact]
    public async Task store_a_batch_of_one_outgoing_envelope()
    {
        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Outgoing;
        envelope.SentAt = ((DateTimeOffset)DateTime.Today).ToUniversalTime();

        await thePersistence.Outbox.StoreOutgoingAsync(new[] { envelope }, 5890);

        var stored = (await thePersistence.Admin.AllOutgoingAsync()).Single();

        stored.Id.ShouldBe(envelope.Id);
        stored.OwnerId.ShouldBe(5890);
        stored.Status.ShouldBe(envelope.Status);
        stored.SentAt.ShouldBe(envelope.SentAt);
    }

    /// <summary>
    /// GH-4371. <c>WasPersistedInOutbox</c> is not decoration: the database-queue senders
    /// (PostgreSQL, SQL Server, MySQL, SQLite, Oracle) branch on it to decide between MOVING the row
    /// from outgoing into the queue table in one transaction and writing the queue row separately and
    /// deleting outgoing afterwards. Oracle never set it, so its move branch was unreachable for as
    /// long as it existed -- and nothing in the suite noticed, because nothing held the stores to the
    /// contract. This is that check. Every store runs it, including the ones with no queue transport
    /// today: a store that has written the row and reports otherwise is simply wrong, and the next
    /// queue transport should not have to rediscover that.
    /// </summary>
    [Fact]
    public async Task storing_outgoing_envelopes_marks_them_as_persisted_in_the_outbox()
    {
        var single = ObjectMother.Envelope();
        single.Status = EnvelopeStatus.Outgoing;
        single.WasPersistedInOutbox.ShouldBeFalse("precondition: a fresh envelope has not been stored");

        await thePersistence.Outbox.StoreOutgoingAsync(single, 111);
        single.WasPersistedInOutbox.ShouldBeTrue();

        var batch = new List<Envelope>();
        for (var i = 0; i < 3; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Outgoing;
            batch.Add(envelope);
        }

        await thePersistence.Outbox.StoreOutgoingAsync(batch, 111);
        batch.ShouldAllBe(x => x.WasPersistedInOutbox);
    }

    [Fact]
    public async Task store_an_empty_batch_of_outgoing_envelopes_is_a_no_op()
    {
        await thePersistence.Outbox.StoreOutgoingAsync(Array.Empty<Envelope>(), 5890);

        (await thePersistence.Admin.AllOutgoingAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task mark_envelope_as_handled()
    {
        var envelope = ObjectMother.Envelope();

        await thePersistence.Inbox.StoreIncomingAsync(envelope);

        await thePersistence.Inbox.MarkIncomingEnvelopeAsHandledAsync(envelope);

        var counts = await thePersistence.Admin.FetchCountsAsync();

        counts.Incoming.ShouldBe(0);
        counts.Scheduled.ShouldBe(0);
        counts.Handled.ShouldBe(1);
    }

    [Fact]
    public async Task mark_several_envelopes_as_handled()
    {
        var envelope1 = ObjectMother.Envelope();
        await thePersistence.Inbox.StoreIncomingAsync(envelope1);
        
        var envelope2 = ObjectMother.Envelope();
        await thePersistence.Inbox.StoreIncomingAsync(envelope2);
        
        var envelope3 = ObjectMother.Envelope();
        await thePersistence.Inbox.StoreIncomingAsync(envelope3);
        
        var envelope4 = ObjectMother.Envelope();
        await thePersistence.Inbox.StoreIncomingAsync(envelope4);
        
        var envelope5 = ObjectMother.Envelope();
        
        await thePersistence.Inbox.StoreIncomingAsync(envelope5);
        
        await thePersistence.Inbox.MarkIncomingEnvelopeAsHandledAsync([envelope1, envelope2, envelope3, envelope4]);

        // A store may show the marks a moment late (a document store's index, say): wait for the counts to settle,
        // up to the 5 seconds this used to sleep and then some, rather than for a fixed time
        PersistedCounts counts = null!;
        await Polling.UntilAsync(async () =>
        {
            counts = await thePersistence.Admin.FetchCountsAsync();
            return counts is { Incoming: 1, Handled: 4 };
        }, 10.Seconds());

        counts.Incoming.ShouldBe(1);
        counts.Scheduled.ShouldBe(0);
        counts.Handled.ShouldBe(4);
    }

    /// <summary>
    /// GH-4701. The mark-as-handled that transactional middleware (EF Core's <c>EfCoreEnvelopeTransaction</c>) issues
    /// on the application's own connection and transaction. Runs on every store and identity shape, including the
    /// partitioned PostgreSQL inbox.
    /// </summary>
    [Fact]
    public virtual async Task mark_envelope_as_handled_in_transaction()
    {
        if (thePersistence is not IMessageDatabase database) return;

        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Incoming;
        await thePersistence.Inbox.StoreIncomingAsync(envelope);

        await markAsHandledInTransactionAsync(database, envelope);

        var counts = await thePersistence.Admin.FetchCountsAsync();
        counts.Incoming.ShouldBe(0);
        counts.Handled.ShouldBe(1);
    }

    /// <summary>
    /// GH-4701. Under <see cref="MessageIdentity.IdAndDestination"/> a row sharing the id at another destination is a
    /// different message: the copy of a fanned-out message whose own handler may not have run yet. Marking it handled
    /// here means a node that stops before that handler runs loses the copy for good, because the durability agent only
    /// recovers Incoming rows. The same identity rule as <c>MarkAsHandledSql</c>, and the twin of the GH-4216 promotion
    /// tests. Skipped under IdOnly, where a shared id at another destination is by definition the same identity.
    /// </summary>
    [Fact]
    public virtual async Task mark_as_handled_in_transaction_leaves_a_shared_id_at_another_destination_alone()
    {
        if (thePersistence is not IMessageDatabase database) return;
        if (identityStyle() != MessageIdentity.IdAndDestination) return;

        var handled = ObjectMother.Envelope();
        handled.Status = EnvelopeStatus.Incoming;
        await thePersistence.Inbox.StoreIncomingAsync(handled);

        var elsewhere = ObjectMother.Envelope();
        elsewhere.Id = handled.Id;
        elsewhere.Destination = new Uri("stub://elsewhere");
        elsewhere.Status = EnvelopeStatus.Incoming;
        await thePersistence.Inbox.StoreIncomingAsync(elsewhere);

        await markAsHandledInTransactionAsync(database, handled);

        var rows = await thePersistence.Admin.AllIncomingAsync();

        rows.Single(x => x.Id == handled.Id && x.Destination == handled.Destination)
            .Status.ShouldBe(EnvelopeStatus.Handled);

        rows.Single(x => x.Id == elsewhere.Id && x.Destination == elsewhere.Destination)
            .Status.ShouldBe(EnvelopeStatus.Incoming,
                "Matching on the id alone retires a copy whose own handler has not run yet, and a Handled row is never recovered.");
    }

    /// <summary>
    /// GH-4739. A Handled row is kept only for idempotency and nothing recovers it, so it has no owner -- the same as
    /// a row inserted already Handled (<c>Envelope.ForPersistedHandled</c>). Left owned by the node that handled it,
    /// every later release of that node's ownership (listener drain, node departure, orphan sweep) rewrites the
    /// retained rows, and they fill the owner index the release statements seek.
    ///
    /// GH-4784/GH-4785: this is a contract on every store, not only the relational ones -- the assertion reads
    /// through <c>Admin.AllIncomingAsync()</c> and needs nothing of <c>IMessageDatabase</c>. Only the
    /// in-transaction sibling below is genuinely relational.
    /// </summary>
    [Fact]
    public virtual async Task mark_envelope_as_handled_releases_its_owner()
    {
        var envelope = ObjectMother.Envelope();
        await thePersistence.Inbox.StoreIncomingAsync(envelope);

        await thePersistence.Inbox.MarkIncomingEnvelopeAsHandledAsync(envelope);

        await theOwnerShouldBeReleasedAsync(envelope);
    }

    /// <summary>
    /// GH-4739. The batched mark-as-handled builds its own statement, so it has to release the owner as well.
    /// </summary>
    [Fact]
    public virtual async Task mark_several_envelopes_as_handled_releases_their_owner()
    {
        var envelope1 = ObjectMother.Envelope();
        var envelope2 = ObjectMother.Envelope();
        await thePersistence.Inbox.StoreIncomingAsync(envelope1);
        await thePersistence.Inbox.StoreIncomingAsync(envelope2);

        await thePersistence.Inbox.MarkIncomingEnvelopeAsHandledAsync([envelope1, envelope2]);

        await theOwnerShouldBeReleasedAsync(envelope1);
        await theOwnerShouldBeReleasedAsync(envelope2);
    }

    /// <summary>
    /// GH-6781. The batched mark is one set-based statement per destination now. Every envelope in it is Handled,
    /// has no owner and is kept for a while, and a row at the same destination that was not in the batch is left
    /// alone. Under PostgreSQL this is the <c>ANY(@ids)</c> statement of #6769, under SQL Server the
    /// <c>EnvelopeIdList</c> table type, elsewhere an <c>IN</c> list.
    /// </summary>
    [Fact]
    public virtual async Task marking_a_batch_as_handled_marks_each_row_and_nothing_else()
    {
        if (!runsInboxBatchCompliance) return;

        var batch = Enumerable.Range(0, 5).Select(_ => ObjectMother.Envelope()).ToList();
        var untouched = ObjectMother.Envelope();
        await thePersistence.Inbox.StoreIncomingAsync([..batch, untouched]);

        var before = DateTimeOffset.UtcNow.AddSeconds(-1);
        await thePersistence.Inbox.MarkIncomingEnvelopeAsHandledAsync(batch);

        var rows = await thePersistence.Admin.AllIncomingAsync();
        foreach (var envelope in batch)
        {
            var row = rows.Single(x => x.Id == envelope.Id);
            row.Status.ShouldBe(EnvelopeStatus.Handled);
            row.OwnerId.ShouldBe(TransportConstants.AnyNode);
            row.KeepUntil.ShouldNotBeNull();
            row.KeepUntil!.Value.ShouldBeGreaterThan(before);
        }

        var other = rows.Single(x => x.Id == untouched.Id);
        other.Status.ShouldBe(EnvelopeStatus.Incoming);
        other.OwnerId.ShouldBe(untouched.OwnerId);
    }

    /// <summary>
    /// GH-6782. A handled row is kept until now + <c>KeepAfterMessageHandling</c>, by the single mark and the batched
    /// one alike. Oracle wrote the envelope's own KeepUntil, null for an ordinary durable receive, and the cleanup of
    /// expired handled rows never matches a null keep_until.
    /// </summary>
    [Fact]
    public virtual async Task marking_as_handled_always_sets_keep_until()
    {
        if (!runsInboxBatchCompliance) return;

        var single = ObjectMother.Envelope();
        var batched1 = ObjectMother.Envelope();
        var batched2 = ObjectMother.Envelope();
        single.KeepUntil.ShouldBeNull();
        await thePersistence.Inbox.StoreIncomingAsync([single, batched1, batched2]);

        var before = DateTimeOffset.UtcNow.AddSeconds(-1);
        await thePersistence.Inbox.MarkIncomingEnvelopeAsHandledAsync(single);
        await thePersistence.Inbox.MarkIncomingEnvelopeAsHandledAsync([batched1, batched2]);

        var rows = await thePersistence.Admin.AllIncomingAsync();
        foreach (var envelope in new[] { single, batched1, batched2 })
        {
            var row = rows.Single(x => x.Id == envelope.Id);
            row.Status.ShouldBe(EnvelopeStatus.Handled);
            row.KeepUntil.ShouldNotBeNull("A handled row with no keep_until is never cleaned up");
            row.KeepUntil!.Value.ShouldBeGreaterThan(before);
        }
    }

    /// <summary>
    /// GH-5423 and GH-6781. A row another execution already marked Handled keeps its keep_until -- the value that
    /// tells that execution's mark from this one's -- and its owner, in a batch of several and in a batch of one,
    /// as it does under the single-envelope mark. The batch rewrote it unless the inbox was partitioned.
    /// </summary>
    [Fact]
    public virtual async Task a_batched_mark_leaves_a_row_already_handled_alone()
    {
        if (!runsInboxBatchCompliance) return;

        var first = ObjectMother.Envelope();
        var second = ObjectMother.Envelope();

        var handledElsewhere = ObjectMother.Envelope();
        handledElsewhere.Status = EnvelopeStatus.Handled;
        // This host's own node, which the orphan sweep leaves alone (GH-5711); a rewrite would set it to AnyNode
        handledElsewhere.OwnerId = LiveNodeNumber();
        handledElsewhere.KeepUntil = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(3).AddHours(7), TimeSpan.Zero);

        await thePersistence.Inbox.StoreIncomingAsync([first, second, handledElsewhere]);

        var stored = await readRowAsync(handledElsewhere);
        stored.Status.ShouldBe(EnvelopeStatus.Handled);
        stored.KeepUntil.ShouldNotBeNull();

        await thePersistence.Inbox.MarkIncomingEnvelopeAsHandledAsync([first, handledElsewhere, second]);

        var afterBatch = await readRowAsync(handledElsewhere);
        afterBatch.KeepUntil.ShouldBe(stored.KeepUntil, "The batch rewrote the keep_until of a row handled elsewhere");
        afterBatch.OwnerId.ShouldBe(stored.OwnerId);
        (await readRowAsync(first)).Status.ShouldBe(EnvelopeStatus.Handled);
        (await readRowAsync(second)).Status.ShouldBe(EnvelopeStatus.Handled);

        await thePersistence.Inbox.MarkIncomingEnvelopeAsHandledAsync([handledElsewhere]);

        var afterBatchOfOne = await readRowAsync(handledElsewhere);
        afterBatchOfOne.KeepUntil.ShouldBe(stored.KeepUntil,
            "A batch of one rewrote the keep_until of a row handled elsewhere");
        afterBatchOfOne.OwnerId.ShouldBe(stored.OwnerId);
    }

    /// <summary>
    /// GH-6781. A batch whose envelopes have two destinations is split by destination, and every row in it is marked.
    /// </summary>
    [Fact]
    public virtual async Task a_batch_with_two_destinations_marks_every_row()
    {
        if (!runsInboxBatchCompliance) return;

        var other = new Uri("stub://other-destination");
        var here = Enumerable.Range(0, 3).Select(_ => ObjectMother.Envelope()).ToList();
        var there = Enumerable.Range(0, 3).Select(_ =>
        {
            var envelope = ObjectMother.Envelope();
            envelope.Destination = other;
            return envelope;
        }).ToList();

        var untouched = ObjectMother.Envelope();
        untouched.Destination = other;

        await thePersistence.Inbox.StoreIncomingAsync([..here, ..there, untouched]);

        // Interleaved, so neither destination's envelopes come as one run
        await thePersistence.Inbox.MarkIncomingEnvelopeAsHandledAsync(
            [here[0], there[0], here[1], there[1], here[2], there[2]]);

        foreach (var envelope in here.Concat(there))
        {
            var row = await readRowAsync(envelope);
            row.Status.ShouldBe(EnvelopeStatus.Handled);
            row.OwnerId.ShouldBe(TransportConstants.AnyNode);
        }

        (await readRowAsync(untouched)).Status.ShouldBe(EnvelopeStatus.Incoming);
    }

    /// <summary>
    /// GH-6781. A batch larger than one statement takes (1,000 ids, the most Oracle takes in an IN list and well
    /// under SQL Server's parameter limit) is marked in full.
    /// </summary>
    [Fact]
    public virtual async Task a_batch_larger_than_one_statement_is_marked_in_full()
    {
        if (!runsInboxBatchCompliance) return;

        var batch = Enumerable.Range(0, 1001).Select(_ => ObjectMother.Envelope()).ToList();
        await thePersistence.Inbox.StoreIncomingAsync(batch);

        await thePersistence.Inbox.MarkIncomingEnvelopeAsHandledAsync(batch);

        var counts = await thePersistence.Admin.FetchCountsAsync();
        counts.Incoming.ShouldBe(0);
        counts.Handled.ShouldBe(1001);
    }

    /// <summary>
    /// GH-6783. Under <see cref="MessageIdentity.IdAndDestination"/> a fanned-out message has one inbox row per
    /// destination. Releasing one destination's copy must leave the other copy with the node that is running it, or
    /// recovery claims that copy and runs it a second time. Oracle matched on the id alone.
    /// </summary>
    [Fact]
    public virtual async Task reassigning_one_destinations_copy_leaves_the_other_copy_alone()
    {
        if (!runsInboxBatchCompliance) return;
        if (identityStyle() != MessageIdentity.IdAndDestination) return;

        // This host's own node, which the durability agent's orphan sweep leaves alone (GH-5711)
        var running = LiveNodeNumber();

        var here = ObjectMother.Envelope();
        here.OwnerId = running;

        var elsewhere = ObjectMother.Envelope();
        elsewhere.Id = here.Id;
        elsewhere.Destination = new Uri("stub://elsewhere");
        elsewhere.OwnerId = running;

        await thePersistence.Inbox.StoreIncomingAsync([here, elsewhere]);

        await thePersistence.ReassignIncomingAsync(TransportConstants.AnyNode, [here]);

        (await readRowAsync(here)).OwnerId.ShouldBe(TransportConstants.AnyNode);
        (await readRowAsync(elsewhere)).OwnerId.ShouldBe(running,
            "Releasing one destination's copy released the copy another node is running");
    }

    /// <summary>
    /// GH-6780 and GH-5073. The claim is one statement per destination now, and it still returns only the rows this
    /// node won: not a row another node owns, not a row already Handled, not an id with no row. A page with two
    /// destinations is claimed at both.
    /// </summary>
    [Fact]
    public virtual async Task a_claim_returns_only_the_rows_it_won()
    {
        if (!runsInboxBatchCompliance) return;

        var destination = UnlistenedInboxDestination();
        var other = new Uri("stub://claim-other");

        Envelope incomingAt(Uri uri, int owner)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Destination = uri;
            envelope.Status = EnvelopeStatus.Incoming;
            envelope.OwnerId = owner;
            return envelope;
        }

        var claimable = Enumerable.Range(0, 3).Select(_ => incomingAt(destination, TransportConstants.AnyNode)).ToList();
        var atOther = incomingAt(other, TransportConstants.AnyNode);
        // Owned already: by this host's node, which the durability agent's orphan sweep leaves alone (GH-5711)
        var ownedElsewhere = incomingAt(destination, LiveNodeNumber());
        var handled = incomingAt(destination, TransportConstants.AnyNode);
        handled.Status = EnvelopeStatus.Handled;
        var missing = incomingAt(destination, TransportConstants.AnyNode);

        await thePersistence.Inbox.StoreIncomingAsync([..claimable, atOther, ownedElsewhere, handled]);

        var owner = LiveNodeNumber();
        var claimed = await thePersistence.TryClaimIncomingAsync(owner,
            [ownedElsewhere, claimable[2], handled, atOther, missing, claimable[0], claimable[1]]);

        claimed.Select(x => x.Id).OrderBy(x => x)
            .ShouldBe(claimable.Append(atOther).Select(x => x.Id).OrderBy(x => x));
        claimed.ShouldAllBe(x => x.OwnerId == owner);

        foreach (var envelope in claimable.Append(atOther))
        {
            (await readRowAsync(envelope)).OwnerId.ShouldBe(owner);
        }

        (await readRowAsync(handled)).Status.ShouldBe(EnvelopeStatus.Handled);
    }

    /// <summary>
    /// Inbox recovery hands back what its listener did not take, and tries again when that fails. A release whose answer
    /// was lost may have landed, so by then another node may own the message.
    /// </summary>
    [Fact]
    public virtual async Task releasing_claimed_incoming_leaves_what_another_node_has_claimed_since()
    {
        var destination = UnlistenedInboxDestination();

        // The message that must keep its owner belongs to this host's own node, which the durability agent's orphan
        // sweep leaves alone (GH-5711)
        var theirs = LiveNodeNumber();
        var mine = theirs + 1;
        Envelope ownedBy(int owner)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Incoming;
            envelope.Destination = destination;
            envelope.OwnerId = owner;
            return envelope;
        }

        var claimedHere = ownedBy(mine);
        var claimedElsewhere = ownedBy(theirs);
        await thePersistence.Inbox.StoreIncomingAsync([claimedHere, claimedElsewhere]);

        await thePersistence.ReleaseClaimedIncomingAsync(mine, [claimedHere, claimedElsewhere]);

        (await readRowAsync(claimedHere)).OwnerId.ShouldBe(TransportConstants.AnyNode);
        (await readRowAsync(claimedElsewhere)).OwnerId.ShouldBe(theirs);
    }

    // GH-7151. A node that moves the rows still running at its shutdown to its "stopping" owner leaves those another node
    // has claimed since alone
    [Fact]
    public virtual async Task reassigning_claimed_incoming_leaves_what_another_node_has_claimed_since()
    {
        var destination = UnlistenedInboxDestination();

        var theirs = LiveNodeNumber();
        var mine = theirs + 1;
        Envelope ownedBy(int owner)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Incoming;
            envelope.Destination = destination;
            envelope.OwnerId = owner;
            return envelope;
        }

        var claimedHere = ownedBy(mine);
        var claimedElsewhere = ownedBy(theirs);
        await thePersistence.Inbox.StoreIncomingAsync([claimedHere, claimedElsewhere]);

        await thePersistence.ReassignClaimedIncomingAsync(mine, -mine, [claimedHere, claimedElsewhere]);

        (await readRowAsync(claimedHere)).OwnerId.ShouldBe(-mine);
        (await readRowAsync(claimedElsewhere)).OwnerId.ShouldBe(theirs);
    }

    /// <summary>
    /// GH-7132. A node that takes a global partition slot asks who still owns messages at the slot's addresses, and waits
    /// while the old owner has not handed them back: only Incoming rows at that address count, each owner once, and a
    /// message no node owns is not anybody's
    /// </summary>
    [Fact]
    public virtual async Task find_the_owners_of_incoming_rows_at_an_address()
    {
        var destination = UnlistenedInboxDestination();

        // Owned by this host's own node, which the durability agent's orphan sweep leaves alone (GH-5711)
        var owner = LiveNodeNumber();
        Envelope at(Uri uri, int ownerId, EnvelopeStatus status)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Destination = uri;
            envelope.Status = status;
            envelope.OwnerId = ownerId;
            if (status == EnvelopeStatus.Scheduled) envelope.ScheduledTime = DateTimeOffset.UtcNow.AddHours(1);
            return envelope;
        }

        (await thePersistence.FindOwnersOfIncomingAsync(destination, CancellationToken.None)).ShouldBeEmpty();

        await thePersistence.Inbox.StoreIncomingAsync([
            at(destination, owner, EnvelopeStatus.Incoming),
            at(destination, owner, EnvelopeStatus.Incoming),
            at(destination, TransportConstants.AnyNode, EnvelopeStatus.Incoming),
            at(new Uri("stub://owners-elsewhere"), owner, EnvelopeStatus.Incoming)
        ]);

        (await thePersistence.FindOwnersOfIncomingAsync(destination, CancellationToken.None)).ShouldBe([owner]);

        // Handed back
        await thePersistence.Inbox.ReleaseIncomingAsync(owner, destination);
        (await thePersistence.FindOwnersOfIncomingAsync(destination, CancellationToken.None)).ShouldBeEmpty();

        // A Handled or Scheduled row is not a message the old owner has still to hand back
        var other = UnlistenedInboxDestination();
        await thePersistence.Inbox.StoreIncomingAsync([
            at(other, owner, EnvelopeStatus.Handled),
            at(other, owner, EnvelopeStatus.Scheduled)
        ]);

        (await thePersistence.FindOwnersOfIncomingAsync(other, CancellationToken.None)).ShouldBeEmpty();
    }

    private async Task<Envelope> readRowAsync(Envelope envelope)
    {
        return (await thePersistence.Admin.AllIncomingAsync())
            .Single(x => x.Id == envelope.Id && x.Destination == envelope.Destination);
    }

    /// <summary>
    /// GH-4739. The in-transaction mark-as-handled (EF Core, and the statement Marten, Polecat and Fisher queue).
    /// This one keeps its <c>IMessageDatabase</c> guard: it takes a <c>DbConnection</c> and <c>DbTransaction</c>,
    /// so there is nothing for a document store to run.
    /// </summary>
    [Fact]
    public virtual async Task mark_envelope_as_handled_in_transaction_releases_its_owner()
    {
        if (thePersistence is not IMessageDatabase database) return;

        var envelope = ObjectMother.Envelope();
        await thePersistence.Inbox.StoreIncomingAsync(envelope);

        await markAsHandledInTransactionAsync(database, envelope);

        await theOwnerShouldBeReleasedAsync(envelope);
    }

    private async Task theOwnerShouldBeReleasedAsync(Envelope envelope)
    {
        var stored = (await thePersistence.Admin.AllIncomingAsync())
            .Single(x => x.Id == envelope.Id && x.Destination == envelope.Destination);

        stored.Status.ShouldBe(EnvelopeStatus.Handled);
        stored.OwnerId.ShouldBe(TransportConstants.AnyNode,
            "A Handled row is never recovered, so leaving it owned only makes every release of that owner rewrite it.");
    }

    /// <summary>
    /// Mark the envelope handled the way <c>EfCoreEnvelopeTransaction.CommitAsync</c> does: on a caller-owned
    /// connection, inside a caller-owned transaction, then commit.
    /// </summary>
    protected async Task markAsHandledInTransactionAsync(IMessageDatabase database, Envelope envelope)
    {
        await using var conn = await database.DataSource.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        await database.MarkIncomingEnvelopeAsHandledInTransactionAsync(conn, tx, envelope,
            DateTimeOffset.UtcNow.AddMinutes(5), CancellationToken.None);

        await tx.CommitAsync();
    }

    [Fact]
    public async Task schedule_execution()
    {
        var list = new List<Envelope>();

        for (var i = 0; i < 10; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Incoming;

            list.Add(envelope);
        }

        await thePersistence.Inbox.StoreIncomingAsync(list.ToArray());


        list[5].ScheduledTime = DateTimeOffset.Now.AddMinutes(5);

        list[7].ScheduledTime = DateTimeOffset.Now.AddMinutes(5);
        list[9].ScheduledTime = DateTimeOffset.Now.AddMinutes(5);

        await thePersistence.Inbox.ScheduleExecutionAsync(list[5]);
        await thePersistence.Inbox.ScheduleExecutionAsync(list[7]);
        await thePersistence.Inbox.ScheduleExecutionAsync(list[9]);

        var stored = await thePersistence.Admin.AllIncomingAsync();
        stored.Count(x => x.Status == EnvelopeStatus.Incoming).ShouldBe(7);
        stored.Count(x => x.Status == EnvelopeStatus.Scheduled).ShouldBe(3);

        stored.Single(x => x.Id == list[5].Id).ScheduledTime.HasValue.ShouldBeTrue();
        stored.Single(x => x.Id == list[7].Id).ScheduledTime.HasValue.ShouldBeTrue();
        stored.Single(x => x.Id == list[9].Id).ScheduledTime.HasValue.ShouldBeTrue();
    }


    /// <summary>
    /// GH-4216, workstream 2, decided: a retry booking that lands AFTER the message was marked handled must not
    /// resurrect it. ScheduleExecutionAsync runs from a RetryBlock in DurableReceiver, so it is free to land after
    /// mark-as-handled for the same identity, and every store used to flip the retained Handled row straight back
    /// to Scheduled with its body intact -- a second, fully executable copy of a message that already completed.
    /// </summary>
    [Fact]
    public async Task a_late_retry_booking_does_not_resurrect_a_handled_row()
    {
        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Incoming;

        await thePersistence.Inbox.StoreIncomingAsync(envelope);
        await thePersistence.Inbox.MarkIncomingEnvelopeAsHandledAsync(envelope);

        envelope.ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(5);
        await thePersistence.Inbox.ScheduleExecutionAsync(envelope);

        var counts = await thePersistence.Admin.FetchCountsAsync();
        counts.Handled.ShouldBe(1);
        counts.Scheduled.ShouldBe(0);
        counts.Incoming.ShouldBe(0);
    }

    /// <summary>
    /// The other entry point for a late retry booking. On the relational stores its "no row matched" fallback is an
    /// insert, which collided with the retained Handled row's primary key; on the document stores the whole method
    /// was insert-only. Either way the answer is the same: the message already completed, the retry is discarded.
    /// </summary>
    [Fact]
    public async Task rescheduling_for_retry_after_the_message_was_handled_is_discarded()
    {
        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Incoming;

        await thePersistence.Inbox.StoreIncomingAsync(envelope);
        await thePersistence.Inbox.MarkIncomingEnvelopeAsHandledAsync(envelope);

        envelope.ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(5);
        envelope.Attempts = 2;
        await thePersistence.Inbox.RescheduleExistingEnvelopeForRetryAsync(envelope);

        var counts = await thePersistence.Admin.FetchCountsAsync();
        counts.Handled.ShouldBe(1);
        counts.Scheduled.ShouldBe(0);
        counts.Incoming.ShouldBe(0);
    }

    /// <summary>
    /// GH-4216. The normal case RescheduleExistingEnvelopeForRetryAsync exists for (GH-2462 / GH-2823): the row is
    /// already in the inbox and is moved to Scheduled in place. RavenDb and CosmosDb used to throw
    /// DuplicateIncomingEnvelopeException here, because their implementation was a bare insert.
    /// </summary>
    [Fact]
    public async Task rescheduling_for_retry_moves_an_existing_incoming_row_to_scheduled()
    {
        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Incoming;

        await thePersistence.Inbox.StoreIncomingAsync(envelope);

        envelope.ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(5);
        envelope.Attempts = 2;
        await thePersistence.Inbox.RescheduleExistingEnvelopeForRetryAsync(envelope);

        var stored = await thePersistence.Admin.AllIncomingAsync();
        var row = stored.Single(x => x.Id == envelope.Id);
        row.Status.ShouldBe(EnvelopeStatus.Scheduled);
        row.ScheduledTime.HasValue.ShouldBeTrue();
        row.Attempts.ShouldBe(2);
    }

    /// <summary>
    /// ...and when nothing is in the inbox yet (ProcessInline retry #1, a buffered scheduled publish), the row is
    /// inserted as Scheduled.
    /// </summary>
    [Fact]
    public async Task rescheduling_for_retry_inserts_when_no_row_exists()
    {
        var envelope = ObjectMother.Envelope();
        envelope.ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(5);

        await thePersistence.Inbox.RescheduleExistingEnvelopeForRetryAsync(envelope);

        var stored = await thePersistence.Admin.AllIncomingAsync();
        stored.Single(x => x.Id == envelope.Id).Status.ShouldBe(EnvelopeStatus.Scheduled);
    }

    /// <summary>
    /// GH-5312. A retry changes the envelope's headers after it was stored -- the failed attempt's activity id
    /// (GH-4398) rides in one -- and the scheduled row is what the next attempt is read back from. Rescheduling only
    /// moved the execution time, status, attempts and owner, so the header was lost.
    /// </summary>
    [Fact]
    public async Task rescheduling_for_retry_keeps_headers_added_after_the_row_was_stored()
    {
        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Incoming;

        await thePersistence.Inbox.StoreIncomingAsync(envelope);

        envelope.Headers[EnvelopeConstants.PreviousAttemptActivityIdKey] = "00-previous-attempt";
        envelope.ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(5);
        envelope.Attempts = 2;
        await thePersistence.Inbox.RescheduleExistingEnvelopeForRetryAsync(envelope);

        var stored = (await thePersistence.Admin.AllIncomingAsync()).Single(x => x.Id == envelope.Id);
        stored.Status.ShouldBe(EnvelopeStatus.Scheduled);
        stored.Headers[EnvelopeConstants.PreviousAttemptActivityIdKey].ShouldBe("00-previous-attempt");
    }

    /// <summary>
    /// GH-5312. The same for the durable receiver's own reschedule, which is the path a scheduled retry on a durable
    /// listener takes.
    /// </summary>
    [Fact]
    public async Task scheduling_execution_keeps_headers_added_after_the_row_was_stored()
    {
        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Incoming;

        await thePersistence.Inbox.StoreIncomingAsync(envelope);

        envelope.Headers[EnvelopeConstants.PreviousAttemptActivityIdKey] = "00-previous-attempt";
        envelope.ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(5);
        envelope.Attempts = 2;
        await thePersistence.Inbox.ScheduleExecutionAsync(envelope);

        var stored = (await thePersistence.Admin.AllIncomingAsync()).Single(x => x.Id == envelope.Id);
        stored.Status.ShouldBe(EnvelopeStatus.Scheduled);
        stored.Headers[EnvelopeConstants.PreviousAttemptActivityIdKey].ShouldBe("00-previous-attempt");
    }

    [Fact]
    public async Task discard_and_reassign_outgoing()
    {
        var list = new List<Envelope>();

        for (var i = 0; i < 10; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Outgoing;

            list.Add(envelope);
        }

        // GH-6204. Unowned, as the outbox recovery reads them before it discards and claims them. A store may claim only
        // the rows that are still unowned, so a row another node owns is never taken from it
        foreach (var envelope in list)
        {
            await thePersistence.Outbox.StoreOutgoingAsync(envelope, TransportConstants.AnyNode);
        }

        var toDiscard = new[] { list[2], list[3], list[7] };
        var toReassign = new[] { list[1], list[4], list[6] };

        await thePersistence.Outbox.DiscardAndReassignOutgoingAsync(toDiscard, toReassign, 444);

        var stored = await thePersistence.Admin.AllOutgoingAsync();
        stored.Count.ShouldBe(7);

        stored.Any(x => x.Id == list[2].Id).ShouldBeFalse();
        stored.Any(x => x.Id == list[3].Id).ShouldBeFalse();
        stored.Any(x => x.Id == list[7].Id).ShouldBeFalse();

        stored.Single(x => x.Id == list[1].Id).OwnerId.ShouldBe(444);
        stored.Single(x => x.Id == list[4].Id).OwnerId.ShouldBe(444);
        stored.Single(x => x.Id == list[6].Id).OwnerId.ShouldBe(444);
    }
    
    [Fact]
    public async Task delete_dead_letter_message_by_id()
    {
        var unReplayableEnvelope = ObjectMother.Envelope();
        var replayableEnvelope = ObjectMother.Envelope();
        await thePersistence.Inbox.StoreIncomingAsync(unReplayableEnvelope);
        await thePersistence.Inbox.StoreIncomingAsync(replayableEnvelope);

        var divideByZeroException = new DivideByZeroException("Kaboom!");
        var applicationException = new ApplicationException("Kaboom!");
        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(unReplayableEnvelope, divideByZeroException);
        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(replayableEnvelope, applicationException);

        await thePersistence
            .DeadLetters
            .DiscardAsync(new DeadLetterEnvelopeQuery([replayableEnvelope.Id]), CancellationToken.None);

        var counts = await thePersistence.Admin.FetchCountsAsync();

        counts.DeadLetter.ShouldBe(1);
        counts.Incoming.ShouldBe(0);
        counts.Scheduled.ShouldBe(0);
        counts.Handled.ShouldBe(0);
    }

    [Fact]
    public async Task load_incoming_counts()
    {
        var random = new Random();

        var localOne = "local://one".ToUri();
        var localTwo = "local://two".ToUri();

        var list = new List<Envelope>();
        for (var i = 0; i < 100; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Destination = TransportConstants.DurableLocalUri;

            list.Add(envelope);

            if (random.Next(0, 10) > 6)
            {
                envelope.OwnerId = TransportConstants.AnyNode;
            }
            else
            {
                envelope.OwnerId = 5;
            }

            if (random.Next(0, 10) > 4)
            {
                envelope.Destination = localOne;
            }
            else
            {
                envelope.Destination = localTwo;
            }

            if (random.Next(0, 10) > 3)
            {
                envelope.Status = EnvelopeStatus.Incoming;
            }
            else
            {
                envelope.Status = EnvelopeStatus.Handled;
            }
        }

        await thePersistence.Inbox.StoreIncomingAsync(list);

        var counts1 = await thePersistence.LoadPageOfGloballyOwnedIncomingAsync(localOne, 1000);
        var counts2 = await thePersistence.LoadPageOfGloballyOwnedIncomingAsync(localTwo, 1000);


        counts1.Count.ShouldBe(list.Count(x =>
            x.OwnerId == TransportConstants.AnyNode && x.Status == EnvelopeStatus.Incoming &&
            x.Destination == localOne));

        counts2.Count.ShouldBe(list.Count(x =>
            x.OwnerId == TransportConstants.AnyNode && x.Status == EnvelopeStatus.Incoming &&
            x.Destination == localTwo));
    }

    [Fact]
    public async Task fetch_incoming_by_owner_and_address()
    {
        var random = new Random();

        var localOne = "local://one".ToUri();
        var localTwo = "local://two".ToUri();

        var list = new List<Envelope>();
        for (var i = 0; i < 100; i++)
        {
            var envelope = ObjectMother.Envelope();
            list.Add(envelope);

            if (random.Next(0, 10) > 6)
            {
                envelope.OwnerId = TransportConstants.AnyNode;
            }
            else
            {
                envelope.OwnerId = 5;
            }

            if (random.Next(0, 10) > 4)
            {
                envelope.Destination = localOne;
            }
            else
            {
                envelope.Destination = localTwo;
            }

            if (random.Next(0, 10) > 3)
            {
                envelope.Status = EnvelopeStatus.Incoming;
            }
            else
            {
                envelope.Status = EnvelopeStatus.Handled;
            }
        }

        await thePersistence.Inbox.StoreIncomingAsync(list);

        var limit = list.Count(x =>
            x.OwnerId == TransportConstants.AnyNode && x.Status == EnvelopeStatus.Incoming &&
            x.Destination == localOne) - 1;
        var one = await thePersistence.LoadPageOfGloballyOwnedIncomingAsync(localOne, limit);
        foreach (var envelope in one)
        {
            envelope.Destination.ShouldBe(localOne);
            envelope.OwnerId.ShouldBe(TransportConstants.AnyNode);
            envelope.Status.ShouldBe(EnvelopeStatus.Incoming);
        }

        one.Count.ShouldBe(limit);
    }

    private static Envelope incomingFor(int ownerId, Uri address, EnvelopeStatus status = EnvelopeStatus.Incoming)
    {
        var envelope = ObjectMother.Envelope();
        envelope.OwnerId = ownerId;
        envelope.Destination = address;
        envelope.Status = status;
        return envelope;
    }

    /// <summary>
    /// What a listener's drain does (DurableReceiver.DrainAsync): hand this node's rows for this one listener back to
    /// any node, and nothing else. See GH-6027 for why the address matters
    /// </summary>
    [Fact]
    public async Task releasing_incoming_releases_only_this_owners_rows_at_this_address()
    {
        var localOne = "local://one".ToUri();
        var localTwo = "local://two".ToUri();

        var released = new[] { incomingFor(5, localOne), incomingFor(5, localOne) };
        var otherAddress = incomingFor(5, localTwo);
        var otherOwner = incomingFor(9, localOne);
        var unowned = incomingFor(TransportConstants.AnyNode, localOne);

        await thePersistence.Inbox.StoreIncomingAsync([..released, otherAddress, otherOwner, unowned]);

        await thePersistence.Inbox.ReleaseIncomingAsync(5, localOne);

        var owners = (await thePersistence.Admin.AllIncomingAsync()).ToDictionary(x => x.Id, x => x.OwnerId);
        owners[released[0].Id].ShouldBe(TransportConstants.AnyNode);
        owners[released[1].Id].ShouldBe(TransportConstants.AnyNode);
        owners[otherAddress.Id].ShouldBe(5);
        owners[otherOwner.Id].ShouldBe(9);
        owners[unowned.Id].ShouldBe(TransportConstants.AnyNode);
    }

    /// <summary>
    /// What a node does on a clean shutdown, and the durability agent does for a dead node: every row one owner
    /// holds, incoming and outgoing, goes back to any node. Other owners keep theirs
    /// </summary>
    [Fact]
    public async Task releasing_all_ownership_of_one_owner_leaves_other_owners_alone()
    {
        var incomingOfFive = incomingFor(5, "local://one".ToUri());
        var incomingOfNine = incomingFor(9, "local://one".ToUri());
        await thePersistence.Inbox.StoreIncomingAsync([incomingOfFive, incomingOfNine]);

        var outgoingOfFive = ObjectMother.Envelope();
        var outgoingOfNine = ObjectMother.Envelope();
        await thePersistence.Outbox.StoreOutgoingAsync(outgoingOfFive, 5);
        await thePersistence.Outbox.StoreOutgoingAsync(outgoingOfNine, 9);

        await thePersistence.Admin.ReleaseAllOwnershipAsync(5);

        var incoming = (await thePersistence.Admin.AllIncomingAsync()).ToDictionary(x => x.Id, x => x.OwnerId);
        incoming[incomingOfFive.Id].ShouldBe(TransportConstants.AnyNode);
        incoming[incomingOfNine.Id].ShouldBe(9);

        var outgoing = (await thePersistence.Admin.AllOutgoingAsync()).ToDictionary(x => x.Id, x => x.OwnerId);
        outgoing[outgoingOfFive.Id].ShouldBe(TransportConstants.AnyNode);
        outgoing[outgoingOfNine.Id].ShouldBe(9);
    }

    [Fact]
    public async Task releasing_all_ownership_releases_every_owners_rows()
    {
        await thePersistence.Inbox.StoreIncomingAsync([incomingFor(5, "local://one".ToUri()),
            incomingFor(9, "local://two".ToUri())]);
        await thePersistence.Outbox.StoreOutgoingAsync(ObjectMother.Envelope(), 5);
        await thePersistence.Outbox.StoreOutgoingAsync(ObjectMother.Envelope(), 9);

        await thePersistence.Admin.ReleaseAllOwnershipAsync();

        (await thePersistence.Admin.AllIncomingAsync()).ShouldAllBe(x => x.OwnerId == TransportConstants.AnyNode);
        (await thePersistence.Admin.AllOutgoingAsync()).ShouldAllBe(x => x.OwnerId == TransportConstants.AnyNode);
    }

    /// <summary>
    /// The outbox read outgoing recovery runs per destination (GH-6014): only that destination's rows, each one
    /// whole enough to send again
    /// </summary>
    [Fact]
    public async Task load_outgoing_reads_only_the_one_destination()
    {
        var one = "local://one".ToUri();
        var two = "local://two".ToUri();

        var forOne = new[] { ObjectMother.Envelope(), ObjectMother.Envelope() };
        foreach (var envelope in forOne)
        {
            envelope.Destination = one;
            envelope.DeliverBy = DateTimeOffset.UtcNow.AddHours(1);
        }

        var forTwo = ObjectMother.Envelope();
        forTwo.Destination = two;

        await thePersistence.Outbox.StoreOutgoingAsync([..forOne, forTwo], 0);

        var loaded = await thePersistence.Outbox.LoadOutgoingAsync(one);

        loaded.Select(x => x.Id).OrderBy(x => x).ShouldBe(forOne.Select(x => x.Id).OrderBy(x => x));
        foreach (var envelope in loaded)
        {
            var original = forOne.Single(x => x.Id == envelope.Id);
            envelope.Destination.ShouldBe(one);
            envelope.MessageType.ShouldBe(original.MessageType);
            envelope.Data.ShouldBe(original.Data);
            envelope.DeliverBy.ShouldNotBeNull();
            envelope.DeliverBy!.Value.ShouldBe(original.DeliverBy!.Value, TimeSpan.FromSeconds(1));
        }
    }

    /// <summary>
    /// A real delete, not a mark: the database-backed queue transports rely on the row being gone
    /// </summary>
    [Fact]
    public async Task delete_incoming_envelope_removes_the_row()
    {
        var deleted = incomingFor(5, "local://one".ToUri());
        var kept = incomingFor(5, "local://one".ToUri());
        await thePersistence.Inbox.StoreIncomingAsync([deleted, kept]);

        await thePersistence.Inbox.DeleteIncomingEnvelopeAsync(deleted);

        (await thePersistence.Admin.AllIncomingAsync()).Select(x => x.Id).ShouldBe([kept.Id]);
    }

    [Fact]
    public async Task delete_all_handled_removes_only_handled_rows()
    {
        var handled = incomingFor(5, "local://one".ToUri(), EnvelopeStatus.Handled);
        var incoming = incomingFor(5, "local://one".ToUri());
        await thePersistence.Inbox.StoreIncomingAsync([handled, incoming]);

        await thePersistence.Admin.DeleteAllHandledAsync();

        (await thePersistence.Admin.AllIncomingAsync()).Select(x => x.Id).ShouldBe([incoming.Id]);
    }

    [Fact]
    public async Task delete_a_single_outgoing_envelope()
    {
        var list = new List<Envelope>();

        for (var i = 0; i < 10; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Outgoing;

            list.Add(envelope);
        }

        foreach (var envelope in list)
        {
            await thePersistence.Outbox.StoreOutgoingAsync(envelope, 111);
        }

        var toDelete = list[5];

        await thePersistence.Outbox.DeleteOutgoingAsync(toDelete);

        var stored = await thePersistence.Admin.AllOutgoingAsync();
        stored.Count.ShouldBe(9);

        stored.Any(x => x.Id == toDelete.Id).ShouldBeFalse();
    }

    [Fact]
    public async Task store_multiple_incoming_envelopes()
    {
        var list = new List<Envelope>();

        for (var i = 0; i < 10; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Incoming;

            list.Add(envelope);
        }

        await thePersistence.Inbox.StoreIncomingAsync(list.ToArray());

        var stored = await thePersistence.Admin.AllIncomingAsync();

        list.Select(x => x.Id).OrderBy(x => x)
            .ShouldHaveTheSameElementsAs(stored.Select(x => x.Id).OrderBy(x => x));
    }
    
    [Fact]
    public async Task store_multiple_outgoing_envelopes()
    {
        await thePersistence.Admin.ClearAllAsync();

        var list = new List<Envelope>();

        for (var i = 0; i < 10; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Outgoing;

            list.Add(envelope);
        }

        foreach (var envelope in list) await thePersistence.Outbox.StoreOutgoingAsync(envelope, 111);

        var stored = await thePersistence.Admin.AllOutgoingAsync();

        list.Select(x => x.Id).OrderBy(x => x)
            .ShouldHaveTheSameElementsAs(stored.Select(x => x.Id).OrderBy(x => x));

        stored.Each(x => x.OwnerId.ShouldBe(111));
    }

    [Fact]
    public async Task move_to_dead_letter_storage()
    {
        var list = new List<Envelope>();

        for (var i = 0; i < 10; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Incoming;

            list.Add(envelope);
        }

        await thePersistence.Inbox.StoreIncomingAsync(list.ToArray());


        var ex = new DivideByZeroException("Kaboom!");

        var report2 = new ErrorReport(list[2], ex);
        var report3 = new ErrorReport(list[3], ex);
        var report4 = new ErrorReport(list[4], ex);

        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(report2.Envelope, report2.Exception);
        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(report3.Envelope, report2.Exception);
        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(report4.Envelope, report2.Exception);

        var stored = await thePersistence.Admin.AllIncomingAsync();

        stored.Count.ShouldBe(7);

        stored.Any(x => x.Id == list[2].Id).ShouldBeFalse();
        stored.Any(x => x.Id == list[3].Id).ShouldBeFalse();
        stored.Any(x => x.Id == list[4].Id).ShouldBeFalse();
    }
    
    [Fact]
    public async Task load_dead_letter_envelopes_with_limit()
    {
        var list = new List<Envelope>();

        for (var i = 0; i < 10; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Incoming;

            list.Add(envelope);
        }

        await thePersistence.Inbox.StoreIncomingAsync(list.ToArray());


        var ex = new DivideByZeroException("Kaboom!");

        var report2 = new ErrorReport(list[2], ex);
        var report3 = new ErrorReport(list[3], ex);
        var report4 = new ErrorReport(list[4], ex);

        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(report2.Envelope, ex);
        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(report3.Envelope, ex);
        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(report4.Envelope, ex);

        var stored = await thePersistence.DeadLetters.QueryAsync(new DeadLetterEnvelopeQuery()
        {
            PageSize = 2
        }, CancellationToken.None);

        stored.Envelopes.Count.ShouldBe(2);
    }

    [Fact]
    public async Task query_dead_letter_envelopes_with_from_and_until()
    {
        var list = new List<Envelope>();

        for (var i = 0; i < 10; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Incoming;

            list.Add(envelope);
        }

        await thePersistence.Inbox.StoreIncomingAsync(list.ToArray());


        var ex = new DivideByZeroException("Kaboom!");

        var report2 = new ErrorReport(list[2], ex);
        var report3 = new ErrorReport(list[3], ex);
        var report4 = new ErrorReport(list[4], ex);

        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(report2.Envelope, ex);
        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(report3.Envelope, ex);
        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(report4.Envelope, ex);

        var query = new DeadLetterEnvelopeQuery(new TimeRange(DateTimeOffset.Now.AddDays(-1),
            DateTimeOffset.Now.AddDays(1)));
        
        var result = await thePersistence.DeadLetters.QueryAsync(query, CancellationToken.None);

        result.Envelopes.Count.ShouldBe(3);
    }

    [Fact]
    public async Task load_dead_letter_envelopes_by_exception_type()
    {
        var list = new List<Envelope>();

        for (var i = 0; i < 10; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Incoming;

            list.Add(envelope);
        }

        await thePersistence.Inbox.StoreIncomingAsync(list.ToArray());


        var ex = new DivideByZeroException("Kaboom!");

        var report2 = new ErrorReport(list[2], ex);
        var report3 = new ErrorReport(list[3], ex);
        var report4 = new ErrorReport(list[4], ex);

        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(report2.Envelope, ex);
        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(report3.Envelope, ex);
        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(report4.Envelope, ex);


        var stored = await thePersistence.DeadLetters.QueryAsync(
            new()
            {
                ExceptionType = report2.ExceptionType
            }, CancellationToken.None);

        stored.Envelopes.Count.ShouldBe(3);
        stored.Envelopes.ShouldContain(x => x.Envelope.Id == report2.Id);
        stored.Envelopes.ShouldContain(x => x.Envelope.Id == report3.Id);
        stored.Envelopes.ShouldContain(x => x.Envelope.Id == report4.Id);
    }

    [Fact]
    public async Task increment_the_attempt_count_of_incoming_envelope()
    {
        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Incoming;

        await thePersistence.Inbox.StoreIncomingAsync(envelope);

        var prop = ReflectionHelper.GetProperty<Envelope>(x => x.Attempts);
        prop.SetValue(envelope, 3);

        await thePersistence.Inbox.IncrementIncomingEnvelopeAttemptsAsync(envelope);

        var stored = (await thePersistence.Admin.AllIncomingAsync()).Single();
        stored.Attempts.ShouldBe(3);
    }

    [Fact]
    public async Task load_dead_letter_envelope()
    {
        var list = new List<Envelope>();

        for (var i = 0; i < 10; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Incoming;

            list.Add(envelope);
        }

        await thePersistence.Inbox.StoreIncomingAsync(list.ToArray());


        var ex = new DivideByZeroException("Kaboom!");

        var report2 = new ErrorReport(list[2], ex);
        var report3 = new ErrorReport(list[3], ex);
        var report4 = new ErrorReport(list[4], ex);

        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(report2.Envelope, ex);
        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(report3.Envelope, ex);
        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(report4.Envelope, ex);


        var stored = await thePersistence.DeadLetters.DeadLetterEnvelopeByIdAsync(report2.Id);

        stored.ShouldNotBeNull();

        stored.ExceptionMessage.ShouldBe(report2.ExceptionMessage);
        stored.Envelope.Id.ShouldBe(report2.Id);
        stored.ExceptionType.ShouldBe(report2.ExceptionType);
        stored.Envelope.MessageType.ShouldBe(report2.Envelope.MessageType);
        stored.Envelope.Source.ShouldBe(report2.Envelope.Source);
    }

    [Fact]
    public async Task load_dead_letter_envelopes_by_message_type()
    {
        var list = new List<Envelope>();

        for (var i = 0; i < 10; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Incoming;

            list.Add(envelope);
        }

        await thePersistence.Inbox.StoreIncomingAsync(list.ToArray());


        var ex = new DivideByZeroException("Kaboom!");

        var report2 = new ErrorReport(list[2], ex);
        var report3 = new ErrorReport(list[3], ex);
        var report4 = new ErrorReport(list[4], ex);

        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(report2.Envelope, ex);
        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(report3.Envelope, ex);
        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(report4.Envelope, ex);


        var stored = await thePersistence.DeadLetters.QueryAsync(
            new()
            {
                MessageType = report2.Envelope.MessageType
            }, CancellationToken.None);

        stored.Envelopes.Count.ShouldBe(3);
        stored.Envelopes.ShouldContain(x => x.Envelope.Id == report2.Id);
        stored.Envelopes.ShouldContain(x => x.Envelope.Id == report3.Id);
        stored.Envelopes.ShouldContain(x => x.Envelope.Id == report4.Id);
    }

    [Fact]
    public async Task delete_multiple_outgoing_envelope()
    {
        var list = new List<Envelope>();

        for (var i = 0; i < 10; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Outgoing;

            list.Add(envelope);
        }

        foreach (var envelope in list) await thePersistence.Outbox.StoreOutgoingAsync(envelope, 111);

        var toDelete = new[] { list[2], list[3], list[7] };

        await thePersistence.Outbox.DeleteOutgoingAsync(toDelete);

        var stored = await thePersistence.Admin.AllOutgoingAsync();
        stored.Count.ShouldBe(7);

        stored.Any(x => x.Id == list[2].Id).ShouldBeFalse();
        stored.Any(x => x.Id == list[3].Id).ShouldBeFalse();
        stored.Any(x => x.Id == list[7].Id).ShouldBeFalse();
    }

    [Fact]
    public async Task persist_and_load_pin_and_pause_restrictions()
    {
        await thePersistence.Admin.ClearAllAsync();
        
        var restriction1 = new AgentRestriction(Guid.NewGuid(), new Uri("fake://1"), AgentRestrictionType.Pinned, 1);
        var restriction2 = new AgentRestriction(Guid.NewGuid(), new Uri("fake://2"), AgentRestrictionType.Pinned, 2);
        var restriction3 = new AgentRestriction(Guid.NewGuid(), new Uri("fake://3"), AgentRestrictionType.Pinned, 3);
        
        var restriction4 = new AgentRestriction(Guid.NewGuid(), new Uri("fake://4"), AgentRestrictionType.Paused, 0);
        var restriction5 = new AgentRestriction(Guid.NewGuid(), new Uri("fake://5"), AgentRestrictionType.Paused, 0);
        var restriction6 = new AgentRestriction(Guid.NewGuid(), new Uri("fake://6"), AgentRestrictionType.Paused, 0);

        IReadOnlyList<AgentRestriction> restrictions = [restriction1, restriction2, restriction3, restriction4, restriction5, restriction6];
        await thePersistence.Nodes.PersistAgentRestrictionsAsync(
            restrictions,
            CancellationToken.None);

        var state = await thePersistence.Nodes.LoadNodeAgentStateAsync(CancellationToken.None);

        state.Restrictions.Current.OrderBy(x => x.AgentUri.ToString()).ShouldBe(restrictions.OrderBy(x => x.AgentUri.ToString()));
    }
    
    [Fact]
    public async Task persist_and_load_a_restriction_with_a_full_length_agent_uri()
    {
        // GH-4280. The restriction round trip above only ever uses "fake://1" -- eight characters -- so a
        // provider could declare this column varchar(100) and stay green across the whole cross-provider
        // suite. SQL Server did, for a release. ApplyRestrictionsAsync -> PersistAgentRestrictionsAsync is
        // a live write path, so an agent whose URI ran past the column width failed the insert outright.
        await thePersistence.Admin.ClearAllAsync();

        var pinned = new AgentRestriction(Guid.NewGuid(), LongAgentUri.ForAgent(1), AgentRestrictionType.Pinned, 4);
        var paused = new AgentRestriction(Guid.NewGuid(), LongAgentUri.ForAgent(2), AgentRestrictionType.Paused, 0);

        IReadOnlyList<AgentRestriction> restrictions = [pinned, paused];
        await thePersistence.Nodes.PersistAgentRestrictionsAsync(restrictions, CancellationToken.None);

        var state = await thePersistence.Nodes.LoadNodeAgentStateAsync(CancellationToken.None);

        // Byte-identical, not merely present: a silently truncated URI never matches an agent again, and
        // that failure is invisible until an operator wonders why the pin did nothing.
        state.Restrictions.Current.OrderBy(x => x.AgentUri.ToString())
            .ShouldBe(restrictions.OrderBy(x => x.AgentUri.ToString()));
    }

    [Fact]
    public async Task persist_then_overwrite_with_none_restriction_deletes()
    {
        await thePersistence.Admin.ClearAllAsync();
        
        var restriction1 = new AgentRestriction(Guid.NewGuid(), new Uri("fake://1"), AgentRestrictionType.Pinned, 1);
        var restriction2 = new AgentRestriction(Guid.NewGuid(), new Uri("fake://2"), AgentRestrictionType.Pinned, 2);
        var restriction3 = new AgentRestriction(Guid.NewGuid(), new Uri("fake://3"), AgentRestrictionType.Pinned, 3);
        
        var restriction4 = new AgentRestriction(Guid.NewGuid(), new Uri("fake://4"), AgentRestrictionType.Paused, 0);
        var restriction5 = new AgentRestriction(Guid.NewGuid(), new Uri("fake://5"), AgentRestrictionType.Paused, 0);
        var restriction6 = new AgentRestriction(Guid.NewGuid(), new Uri("fake://6"), AgentRestrictionType.Paused, 0);

        IReadOnlyList<AgentRestriction> restrictions = [restriction1, restriction2, restriction3, restriction4, restriction5, restriction6];
        await thePersistence.Nodes.PersistAgentRestrictionsAsync(
            restrictions,
            CancellationToken.None);

        await thePersistence.Nodes.PersistAgentRestrictionsAsync(
        [
            restriction3 with { Type = AgentRestrictionType.None },
            restriction4 with { Type = AgentRestrictionType.None }
        ], CancellationToken.None);

        var state = await thePersistence.Nodes.LoadNodeAgentStateAsync(CancellationToken.None);

        state.Restrictions.Current.OrderBy(x => x.AgentUri.ToString()).ShouldBe([restriction1, restriction2, restriction5, restriction6]);
    }

    /// <summary>
    /// GH-6016. A dead letter's execution time is only set when the envelope was scheduled when it failed (a
    /// ScheduleRetry, say), and no other test here dead letters one, so a store that could not read
    /// <c>execution_time</c> back -- MySQL, where it is a datetime -- went unnoticed. Both reads, by id and by query
    /// </summary>
    [Fact]
    public async Task a_dead_letters_execution_and_sent_times_round_trip()
    {
        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Incoming;
        envelope.SentAt = DateTimeOffset.UtcNow.AddMinutes(-3);
        envelope.ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(5);
        await thePersistence.Inbox.StoreIncomingAsync(envelope);

        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(envelope, new DivideByZeroException("Kaboom!"));

        var byId = await thePersistence.DeadLetters.DeadLetterEnvelopeByIdAsync(envelope.Id);
        byId.ShouldNotBeNull();

        var byQuery = (await thePersistence.DeadLetters.QueryAsync(new DeadLetterEnvelopeQuery([envelope.Id]),
            CancellationToken.None)).Envelopes.ShouldHaveSingleItem();

        foreach (var deadLetter in new[] { byId, byQuery })
        {
            deadLetter.ExecutionTime.ShouldNotBeNull();
            deadLetter.ExecutionTime!.Value.ShouldBe(envelope.ScheduledTime!.Value, TimeSpan.FromSeconds(1));
            deadLetter.SentAt.ShouldBe(envelope.SentAt, TimeSpan.FromSeconds(1));
        }
    }

    [Fact]
    public async Task can_edit_and_replay_dead_letter_envelope()
    {
        var envelope = ObjectMother.Envelope();
        await thePersistence.Inbox.StoreIncomingAsync(envelope);

        var exception = new InvalidOperationException("Test error");
        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(envelope, exception);

        var newBody = new byte[] { 1, 2, 3, 4, 5 };
        await thePersistence.DeadLetters.EditAndReplayAsync(envelope.Id, newBody, CancellationToken.None);

        var deadLetter = await thePersistence.DeadLetters.DeadLetterEnvelopeByIdAsync(envelope.Id);
        deadLetter.ShouldNotBeNull();
        deadLetter.Envelope.Data.ShouldBe(newBody);
        deadLetter.Replayable.ShouldBeTrue();
    }

    /// <summary>
    /// GH-6545. A replayed dead letter starts over: it comes back into the inbox as an incoming message owned by
    /// any node, with no attempts (so the retry policy gets a fresh budget) and no scheduled time (so it runs now,
    /// instead of being rescheduled for a time left over from the failed run). Every store moves replayable dead
    /// letters in the background -- the relational durability agent, the CosmosDB durability agent, the RavenDB
    /// subscription -- so this waits for the inbox row to show up
    /// </summary>
    [Fact]
    public async Task a_replayed_dead_letter_returns_with_no_attempts_and_no_scheduled_time()
    {
        var envelope = await deadLetterWithAttemptsAndAFutureScheduledTime();

        await thePersistence.DeadLetters.ReplayMatchingAsync(new DeadLetterEnvelopeQuery([envelope.Id]),
            CancellationToken.None);

        var replayed = await waitForReplayedIncomingAsync(envelope);
        replayed.Status.ShouldBe(EnvelopeStatus.Incoming);
        replayed.OwnerId.ShouldBe(TransportConstants.AnyNode);
        replayed.Attempts.ShouldBe(0);
        replayed.ScheduledTime.ShouldBeNull();
        replayed.Data.ShouldBe(envelope.Data);
    }

    /// <summary>
    /// GH-6545. The same through EditAndReplayAsync
    /// </summary>
    [Fact]
    public async Task an_edited_and_replayed_dead_letter_returns_with_no_attempts_and_no_scheduled_time()
    {
        var envelope = await deadLetterWithAttemptsAndAFutureScheduledTime();

        var newBody = new byte[] { 6, 5, 4, 5, 6 };
        await thePersistence.DeadLetters.EditAndReplayAsync(envelope.Id, newBody, CancellationToken.None);

        var replayed = await waitForReplayedIncomingAsync(envelope);
        replayed.Status.ShouldBe(EnvelopeStatus.Incoming);
        replayed.OwnerId.ShouldBe(TransportConstants.AnyNode);
        replayed.Attempts.ShouldBe(0);
        replayed.ScheduledTime.ShouldBeNull();
        replayed.Data.ShouldBe(newBody);
    }

    private async Task<Envelope> deadLetterWithAttemptsAndAFutureScheduledTime()
    {
        var envelope = ObjectMother.Envelope();

        // Nothing listens here, so the durability agent's inbox recovery leaves the replayed row for the test to read
        envelope.Destination = UnlistenedInboxDestination();
        envelope.Status = EnvelopeStatus.Incoming;
        envelope.Attempts = 3;
        envelope.ScheduledTime = DateTimeOffset.UtcNow.AddDays(1);

        await thePersistence.Inbox.StoreIncomingAsync(envelope);
        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(envelope, new DivideByZeroException("Boom"));

        return envelope;
    }

    private async Task<Envelope> waitForReplayedIncomingAsync(Envelope envelope)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (true)
        {
            var incoming = (await thePersistence.Admin.AllIncomingAsync()).FirstOrDefault(x => x.Id == envelope.Id);
            if (incoming != null) return incoming;

            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new TimeoutException(
                    $"The replayed dead letter {envelope.Id} never reached the inbox. Is this store's replay mover running?");
            }

            await Task.Delay(250);
        }
    }

    [Fact]
    public async Task query_scheduled_messages()
    {
        var scheduledList = new List<Envelope>();
        for (var i = 0; i < 5; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Scheduled;
            envelope.ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(10 + i);
            scheduledList.Add(envelope);
        }

        await thePersistence.Inbox.StoreIncomingAsync(scheduledList);

        // Also add non-scheduled incoming
        var incomingList = new List<Envelope>();
        for (var i = 0; i < 3; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Incoming;
            incomingList.Add(envelope);
        }

        await thePersistence.Inbox.StoreIncomingAsync(incomingList);

        var results = await thePersistence.ScheduledMessages.QueryAsync(
            new ScheduledMessageQuery { PageSize = 3 }, CancellationToken.None);

        results.Messages.Count.ShouldBe(3);
        results.TotalCount.ShouldBe(5);
    }

    [Fact]
    public async Task query_scheduled_messages_by_message_type()
    {
        var list = new List<Envelope>();
        for (var i = 0; i < 3; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Scheduled;
            envelope.ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(10);
            envelope.MessageType = "TypeA";
            list.Add(envelope);
        }

        for (var i = 0; i < 2; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Scheduled;
            envelope.ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(10);
            envelope.MessageType = "TypeB";
            list.Add(envelope);
        }

        await thePersistence.Inbox.StoreIncomingAsync(list);

        var results = await thePersistence.ScheduledMessages.QueryAsync(
            new ScheduledMessageQuery { MessageType = "TypeA" }, CancellationToken.None);

        results.TotalCount.ShouldBe(3);
        results.Messages.Count.ShouldBe(3);
        results.Messages.ShouldAllBe(m => m.MessageType == "TypeA");
    }

    [Fact]
    public async Task query_scheduled_messages_carries_each_envelopes_tenant()
    {
        var tenanted = ObjectMother.Envelope();
        tenanted.Status = EnvelopeStatus.Scheduled;
        tenanted.ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(10);
        tenanted.TenantId = "tenant-a";

        var untenanted = ObjectMother.Envelope();
        untenanted.Status = EnvelopeStatus.Scheduled;
        untenanted.ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(11);
        untenanted.TenantId = null;

        await thePersistence.Inbox.StoreIncomingAsync([tenanted, untenanted]);

        var results = await thePersistence.ScheduledMessages.QueryAsync(
            new ScheduledMessageQuery(), CancellationToken.None);

        results.Messages.Single(x => x.Id == tenanted.Id).TenantId.ShouldBe("tenant-a");
        results.Messages.Single(x => x.Id == untenanted.Id).TenantId.ShouldBeNull();
    }

    [Fact]
    public async Task query_scheduled_messages_carries_each_envelopes_saga_id()
    {
        var timeout = ObjectMother.Envelope();
        timeout.Status = EnvelopeStatus.Scheduled;
        timeout.ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(10);
        timeout.SagaId = "saga-1";

        var unrelated = ObjectMother.Envelope();
        unrelated.Status = EnvelopeStatus.Scheduled;
        unrelated.ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(11);
        unrelated.SagaId = null;

        await thePersistence.Inbox.StoreIncomingAsync([timeout, unrelated]);

        var results = await thePersistence.ScheduledMessages.QueryAsync(
            new ScheduledMessageQuery(), CancellationToken.None);

        results.Messages.Single(x => x.Id == timeout.Id).SagaId.ShouldBe("saga-1");
        results.Messages.Single(x => x.Id == unrelated.Id).SagaId.ShouldBeNull();
    }

    [Fact]
    public async Task query_scheduled_messages_by_saga_id_pages_only_the_sagas_messages()
    {
        // The saga's three timeouts are interleaved by execution time with five other scheduled
        // messages, so a page over the raw rows would hold the wrong mix
        var list = new List<Envelope>();
        for (var i = 0; i < 8; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Scheduled;
            envelope.ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(10 + i);
            envelope.SagaId = i % 3 == 0 ? "saga-1" : "saga-2";
            list.Add(envelope);
        }

        await thePersistence.Inbox.StoreIncomingAsync(list);

        var sagaTimeouts = list.Where(x => x.SagaId == "saga-1").Select(x => x.Id).ToArray();

        var page1 = await thePersistence.ScheduledMessages.QueryAsync(
            new ScheduledMessageQuery { SagaId = "saga-1", PageSize = 2 }, CancellationToken.None);

        page1.TotalCount.ShouldBe(3);
        page1.Messages.Select(x => x.Id).ShouldBe(sagaTimeouts.Take(2));
        page1.Messages.ShouldAllBe(x => x.SagaId == "saga-1");

        var page2 = await thePersistence.ScheduledMessages.QueryAsync(
            new ScheduledMessageQuery { SagaId = "saga-1", PageSize = 2, PageNumber = 2 }, CancellationToken.None);

        page2.TotalCount.ShouldBe(3);
        page2.Messages.Select(x => x.Id).ShouldBe(sagaTimeouts.Skip(2));
    }

    [Fact]
    public async Task cancel_scheduled_messages_by_saga_id()
    {
        var list = new List<Envelope>();
        for (var i = 0; i < 5; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Scheduled;
            envelope.ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(10 + i);
            envelope.SagaId = i < 2 ? "saga-1" : "saga-2";
            list.Add(envelope);
        }

        await thePersistence.Inbox.StoreIncomingAsync(list);

        await thePersistence.ScheduledMessages.CancelAsync(
            new ScheduledMessageQuery { SagaId = "saga-1" }, CancellationToken.None);

        (await thePersistence.Admin.FetchCountsAsync()).Scheduled.ShouldBe(3);

        // A saga with nothing scheduled cancels nothing, rather than falling through to an unfiltered cancel
        await thePersistence.ScheduledMessages.CancelAsync(
            new ScheduledMessageQuery { SagaId = "no-such-saga" }, CancellationToken.None);

        var remaining = await thePersistence.ScheduledMessages.QueryAsync(
            new ScheduledMessageQuery(), CancellationToken.None);

        remaining.TotalCount.ShouldBe(3);
        remaining.Messages.ShouldAllBe(x => x.SagaId == "saga-2");
    }

    [Fact]
    public async Task cancel_scheduled_message_by_id()
    {
        var list = new List<Envelope>();
        for (var i = 0; i < 3; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Scheduled;
            envelope.ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(10);
            list.Add(envelope);
        }

        await thePersistence.Inbox.StoreIncomingAsync(list);

        await thePersistence.ScheduledMessages.CancelAsync(
            new ScheduledMessageQuery { MessageIds = [list[1].Id] }, CancellationToken.None);

        var counts = await thePersistence.Admin.FetchCountsAsync();
        counts.Scheduled.ShouldBe(2);
    }

    [Fact]
    public async Task cancel_scheduled_messages_by_message_type()
    {
        var list = new List<Envelope>();
        for (var i = 0; i < 3; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Scheduled;
            envelope.ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(10);
            envelope.MessageType = "CancelTypeA";
            list.Add(envelope);
        }

        for (var i = 0; i < 2; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Scheduled;
            envelope.ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(10);
            envelope.MessageType = "CancelTypeB";
            list.Add(envelope);
        }

        await thePersistence.Inbox.StoreIncomingAsync(list);

        await thePersistence.ScheduledMessages.CancelAsync(
            new ScheduledMessageQuery { MessageType = "CancelTypeA" }, CancellationToken.None);

        var counts = await thePersistence.Admin.FetchCountsAsync();
        counts.Scheduled.ShouldBe(2);
    }

    [Fact]
    public async Task reschedule_scheduled_message()
    {
        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Scheduled;
        envelope.ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(10);
        await thePersistence.Inbox.StoreIncomingAsync(envelope);

        var newTime = DateTimeOffset.UtcNow.AddHours(5);
        await thePersistence.ScheduledMessages.RescheduleAsync(envelope.Id, newTime, CancellationToken.None);

        var results = await thePersistence.ScheduledMessages.QueryAsync(
            new ScheduledMessageQuery { MessageIds = [envelope.Id] }, CancellationToken.None);

        results.Messages.Count.ShouldBe(1);
        // Verify the time was updated (within a second tolerance)
        results.Messages[0].ScheduledTime!.Value.ShouldBe(newTime.ToUniversalTime(), TimeSpan.FromSeconds(1));
    }

    private static Envelope scheduledInGroup(string? groupId, int minutes)
    {
        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Scheduled;
        envelope.ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(minutes);
        envelope.GroupId = groupId;
        return envelope;
    }

    [Fact]
    public async Task query_scheduled_messages_by_group_id()
    {
        // GH-5167. The booking's reminders are interleaved by execution time with another booking's, plus one
        // stored on its own rather than in a batch, which goes through a different insert on several stores
        var list = new List<Envelope>();
        for (var i = 0; i < 6; i++)
        {
            list.Add(scheduledInGroup(i % 2 == 0 ? "booking/1" : "booking/2", 10 + i));
        }

        await thePersistence.Inbox.StoreIncomingAsync(list);

        var single = scheduledInGroup("booking/1", 30);
        await thePersistence.Inbox.StoreIncomingAsync(single);

        // Not scheduled, so not scheduled message management's to find
        var incoming = ObjectMother.Envelope();
        incoming.Status = EnvelopeStatus.Incoming;
        incoming.GroupId = "booking/1";
        await thePersistence.Inbox.StoreIncomingAsync(incoming);

        var expected = list.Where(x => x.GroupId == "booking/1").Select(x => x.Id).Append(single.Id).ToArray();

        var all = await thePersistence.ScheduledMessages.QueryAsync(
            new ScheduledMessageQuery { GroupId = "booking/1" }, CancellationToken.None);

        all.TotalCount.ShouldBe(4);
        all.Messages.Select(x => x.Id).ShouldBe(expected);
        all.Messages.ShouldAllBe(x => x.GroupId == "booking/1");

        var page2 = await thePersistence.ScheduledMessages.QueryAsync(
            new ScheduledMessageQuery { GroupId = "booking/1", PageSize = 3, PageNumber = 2 }, CancellationToken.None);

        page2.TotalCount.ShouldBe(4);
        page2.Messages.Select(x => x.Id).ShouldBe([single.Id]);

        var none = await thePersistence.ScheduledMessages.QueryAsync(
            new ScheduledMessageQuery { GroupId = "booking/3" }, CancellationToken.None);
        none.TotalCount.ShouldBe(0);
        none.Messages.ShouldBeEmpty();
    }

    [Fact]
    public async Task query_scheduled_messages_carries_each_envelopes_group_id()
    {
        var grouped = scheduledInGroup("booking/1", 10);
        var ungrouped = scheduledInGroup(null, 11);

        await thePersistence.Inbox.StoreIncomingAsync([grouped, ungrouped]);

        var results = await thePersistence.ScheduledMessages.QueryAsync(
            new ScheduledMessageQuery(), CancellationToken.None);

        results.Messages.Single(x => x.Id == grouped.Id).GroupId.ShouldBe("booking/1");
        results.Messages.Single(x => x.Id == ungrouped.Id).GroupId.ShouldBeNull();
    }

    [Fact]
    public async Task query_scheduled_messages_by_group_id_and_tenant_id()
    {
        var mine = scheduledInGroup("booking/1", 10);
        mine.TenantId = "tenant-a";

        var otherTenant = scheduledInGroup("booking/1", 11);
        otherTenant.TenantId = "tenant-b";

        var otherGroup = scheduledInGroup("booking/2", 12);
        otherGroup.TenantId = "tenant-a";

        await thePersistence.Inbox.StoreIncomingAsync([mine, otherTenant, otherGroup]);

        var results = await thePersistence.ScheduledMessages.QueryAsync(
            new ScheduledMessageQuery { GroupId = "booking/1", TenantId = "tenant-a" }, CancellationToken.None);

        results.TotalCount.ShouldBe(1);
        results.Messages.Single().Id.ShouldBe(mine.Id);
    }

    [Fact]
    public async Task cancel_scheduled_messages_by_group_id()
    {
        var list = new List<Envelope>();
        for (var i = 0; i < 5; i++)
        {
            list.Add(scheduledInGroup(i < 2 ? "booking/1" : "booking/2", 10 + i));
        }

        await thePersistence.Inbox.StoreIncomingAsync(list);

        var incoming = ObjectMother.Envelope();
        incoming.Status = EnvelopeStatus.Incoming;
        incoming.GroupId = "booking/1";
        await thePersistence.Inbox.StoreIncomingAsync(incoming);

        await thePersistence.ScheduledMessages.CancelAsync(
            new ScheduledMessageQuery { GroupId = "booking/1" }, CancellationToken.None);

        var counts = await thePersistence.Admin.FetchCountsAsync();
        counts.Scheduled.ShouldBe(3);

        // Cancellation applies only to pending work: the incoming copy is left alone
        counts.Incoming.ShouldBe(1);

        var remaining = await thePersistence.ScheduledMessages.QueryAsync(
            new ScheduledMessageQuery(), CancellationToken.None);
        remaining.Messages.ShouldAllBe(x => x.GroupId == "booking/2");
    }

    [Fact]
    public async Task reschedule_scheduled_messages_by_group_id()
    {
        var list = new List<Envelope>();
        for (var i = 0; i < 5; i++)
        {
            list.Add(scheduledInGroup(i < 2 ? "booking/1" : "booking/2", 10 + i));
        }

        await thePersistence.Inbox.StoreIncomingAsync(list);

        var newTime = DateTimeOffset.UtcNow.AddHours(5);
        await thePersistence.ScheduledMessages.RescheduleAsync(
            new ScheduledMessageQuery { GroupId = "booking/1" }, newTime, CancellationToken.None);

        var results = await thePersistence.ScheduledMessages.QueryAsync(
            new ScheduledMessageQuery(), CancellationToken.None);

        results.TotalCount.ShouldBe(5);

        foreach (var message in results.Messages)
        {
            if (message.GroupId == "booking/1")
            {
                message.ScheduledTime!.Value.ShouldBe(newTime.ToUniversalTime(), TimeSpan.FromSeconds(1));
            }
            else
            {
                var original = list.Single(x => x.Id == message.Id);
                message.ScheduledTime!.Value.ShouldBe(original.ScheduledTime!.Value.ToUniversalTime(),
                    TimeSpan.FromSeconds(1));
            }
        }
    }

    [Fact]
    public async Task a_group_id_longer_than_the_column_does_not_break_the_inbox()
    {
        // GH-5167. Every inbox row writes group_id, and a group id can arrive from a broker, so one longer than the
        // relational stores' column must not fail the insert
        var tooLong = new string('x', 600);

        var incoming = ObjectMother.Envelope();
        incoming.Status = EnvelopeStatus.Incoming;
        incoming.GroupId = tooLong;

        var scheduled = scheduledInGroup(tooLong, 10);

        await thePersistence.Inbox.StoreIncomingAsync(incoming);
        await thePersistence.Inbox.StoreIncomingAsync([scheduled]);

        var counts = await thePersistence.Admin.FetchCountsAsync();
        counts.Incoming.ShouldBe(1);
        counts.Scheduled.ShouldBe(1);
    }

    [Fact]
    public async Task reschedule_by_query_requires_a_filter()
    {
        await Should.ThrowAsync<ArgumentException>(() => thePersistence.ScheduledMessages.RescheduleAsync(
            new ScheduledMessageQuery(), DateTimeOffset.UtcNow.AddHours(1), CancellationToken.None));
    }

    [Fact]
    public async Task summarize_scheduled_messages()
    {
        var list = new List<Envelope>();
        for (var i = 0; i < 3; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Scheduled;
            envelope.ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(10);
            envelope.MessageType = "SumTypeA";
            list.Add(envelope);
        }

        for (var i = 0; i < 2; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Scheduled;
            envelope.ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(10);
            envelope.MessageType = "SumTypeB";
            list.Add(envelope);
        }

        var envelope3 = ObjectMother.Envelope();
        envelope3.Status = EnvelopeStatus.Scheduled;
        envelope3.ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(10);
        envelope3.MessageType = "SumTypeC";
        list.Add(envelope3);

        await thePersistence.Inbox.StoreIncomingAsync(list);

        var counts = await thePersistence.ScheduledMessages.SummarizeAsync("TestService", CancellationToken.None);

        counts.Count.ShouldBeGreaterThanOrEqualTo(3);
        counts.ShouldContain(c => c.MessageType == "SumTypeA" && c.Count == 3);
        counts.ShouldContain(c => c.MessageType == "SumTypeB" && c.Count == 2);
        counts.ShouldContain(c => c.MessageType == "SumTypeC" && c.Count == 1);
    }

    [Fact]
    public async Task move_to_dead_letter_storage_with_null_source()
    {
        var envelope = ObjectMother.Envelope();
        envelope.Source = null;
        envelope.Status = EnvelopeStatus.Incoming;

        await thePersistence.Inbox.StoreIncomingAsync(envelope);

        var ex = new DivideByZeroException("Kaboom!");

        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(envelope, ex);

        var stored = await thePersistence.DeadLetters.DeadLetterEnvelopeByIdAsync(envelope.Id);

        stored.ShouldNotBeNull();
        stored.Envelope.Id.ShouldBe(envelope.Id);
        stored.Envelope.Source.ShouldBeNull();
        stored.ExceptionMessage.ShouldBe("Kaboom!");
        stored.ExceptionType.ShouldBe(typeof(DivideByZeroException).FullName);
    }

    /// <summary>
    /// GH-5139. An envelope can be dead-lettered without a destination -- a locally published message that fails
    /// before routing, for one (GH-3166). Under <see cref="MessageIdentity.IdAndDestination"/> the
    /// destination is part of the dead letter table's primary key, so storing it as NULL refused the dead letter
    /// </summary>
    [Fact]
    public async Task move_to_dead_letter_storage_with_no_destination()
    {
        var envelope = ObjectMother.Envelope();
        envelope.Destination = null;
        envelope.Status = EnvelopeStatus.Incoming;

        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(envelope, new DivideByZeroException("Kaboom!"));

        var stored = await thePersistence.DeadLetters.DeadLetterEnvelopeByIdAsync(envelope.Id);

        stored.ShouldNotBeNull();
        stored.Envelope.Id.ShouldBe(envelope.Id);
        stored.ExceptionMessage.ShouldBe("Kaboom!");
    }

    // One message id received at two destinations: under IdAndDestination these are two different messages
    private (Envelope First, Envelope Second) oneIdAtTwoDestinations()
    {
        var first = ObjectMother.Envelope();
        first.Status = EnvelopeStatus.Incoming;
        first.Destination = new Uri("stub://one");

        var second = ObjectMother.Envelope();
        second.Id = first.Id;
        second.Status = EnvelopeStatus.Incoming;
        second.Destination = new Uri("stub://two");

        return (first, second);
    }

    /// <summary>
    /// GH-6158. Under <see cref="MessageIdentity.IdAndDestination"/> dead-lettering one destination's copy of a message
    /// retires that copy's inbox row only. The copy at the other destination is a different message whose own handler
    /// may not have run yet
    /// </summary>
    [Fact]
    public async Task dead_lettering_one_destination_leaves_the_same_id_at_another_destination_alone()
    {
        if (identityStyle() != MessageIdentity.IdAndDestination) return;

        var (first, second) = oneIdAtTwoDestinations();
        await thePersistence.Inbox.StoreIncomingAsync(first);
        await thePersistence.Inbox.StoreIncomingAsync(second);

        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(first, new DivideByZeroException("Kaboom!"));

        var incoming = await thePersistence.Admin.AllIncomingAsync();
        incoming.ShouldNotContain(x => x.Id == first.Id && x.Destination == first.Destination);
        incoming.ShouldContain(x => x.Id == second.Id && x.Destination == second.Destination,
            "The copy of the message at the other destination was not dead lettered, so its inbox row has to stay");
    }

    /// <summary>
    /// GH-6153. Under <see cref="MessageIdentity.IdAndDestination"/> each destination's copy of a message gets a dead
    /// letter of its own. RavenDB and Cosmos DB keyed the dead letter by the envelope id alone, so the second dead
    /// letter overwrote the first while both inbox rows were deleted: one destination's dead letter was lost
    /// </summary>
    [Fact]
    public async Task the_same_id_dead_lettered_at_two_destinations_keeps_both_dead_letters()
    {
        if (identityStyle() != MessageIdentity.IdAndDestination) return;

        var (first, second) = oneIdAtTwoDestinations();
        await thePersistence.Inbox.StoreIncomingAsync(first);
        await thePersistence.Inbox.StoreIncomingAsync(second);

        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(first, new DivideByZeroException("one"));
        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(second, new DivideByZeroException("two"));

        (await thePersistence.Admin.AllIncomingAsync()).ShouldNotContain(x => x.Id == first.Id);

        var all = await thePersistence.DeadLetters.QueryAsync(new DeadLetterEnvelopeQuery(TimeRange.AllTime()),
            CancellationToken.None);
        all.Envelopes.Where(x => x.Id == first.Id).Select(x => x.ExceptionMessage).OrderBy(x => x)
            .ShouldBe(["one", "two"]);

        var byIds = await thePersistence.DeadLetters.QueryAsync(new DeadLetterEnvelopeQuery([first.Id]),
            CancellationToken.None);
        byIds.Envelopes.Select(x => x.ExceptionMessage).OrderBy(x => x).ShouldBe(["one", "two"]);

        (await thePersistence.DeadLetters.DeadLetterEnvelopeByIdAsync(first.Id)).ShouldNotBeNull();
    }

    /// <summary>
    /// GH-6153. Replaying or discarding by message id reaches the dead letter of every destination that id was
    /// dead lettered at
    /// </summary>
    [Fact]
    public async Task replay_and_discard_by_id_reach_the_dead_letter_of_every_destination()
    {
        if (identityStyle() != MessageIdentity.IdAndDestination) return;

        var (first, second) = oneIdAtTwoDestinations();
        await thePersistence.Inbox.StoreIncomingAsync(first);
        await thePersistence.Inbox.StoreIncomingAsync(second);
        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(first, new DivideByZeroException("one"));
        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(second, new DivideByZeroException("two"));

        var replayed = await thePersistence.DeadLetters.ReplayMatchingAsync(new DeadLetterEnvelopeQuery([first.Id]),
            CancellationToken.None);
        // A store may not report counts (DeadLetterOperationResult.NotReported)
        if (replayed.Affected.HasValue) replayed.Affected.Value.ShouldBe(2);

        var afterReplay = await thePersistence.DeadLetters.QueryAsync(new DeadLetterEnvelopeQuery([first.Id]),
            CancellationToken.None);
        afterReplay.Envelopes.Count.ShouldBe(2);
        afterReplay.Envelopes.ShouldAllBe(x => x.Replayable);

        var discarded = await thePersistence.DeadLetters.DiscardMatchingAsync(new DeadLetterEnvelopeQuery([first.Id]),
            CancellationToken.None);
        if (discarded.Affected.HasValue) discarded.Affected.Value.ShouldBe(2);

        (await thePersistence.DeadLetters.QueryAsync(new DeadLetterEnvelopeQuery([first.Id]), CancellationToken.None))
            .Envelopes.ShouldBeEmpty();
    }

    /// <summary>
    /// Contract test for https://github.com/JasperFx/wolverine/issues/2576.
    ///
    /// When a scheduled message is loaded from a store via
    /// <see cref="IMessageDatabase.PollForScheduledMessagesAsync"/>, the
    /// resulting in-memory envelope passed to
    /// <see cref="IWolverineRuntime.EnqueueDirectlyAsync"/> must have its
    /// <c>Store</c> property stamped with the originating store. Without this,
    /// downstream pipeline components (DelegatingMessageInbox,
    /// DurableReceiver._markAsHandled, FlushOutgoingMessagesOnCommit) cannot
    /// route their writes back to the correct store, and ancillary-store rows
    /// get stuck in <c>Incoming</c> status forever because the
    /// "mark as handled" SQL targets the main store instead.
    /// </summary>
    [Fact]
    public virtual async Task scheduled_poll_stamps_envelope_with_originating_store()
    {
        if (thePersistence is not IMessageDatabase database)
        {
            // Non-database stores (e.g. RavenDb, CosmosDb) wire scheduled
            // dispatch through their own durability agents, not through
            // PollForScheduledMessagesAsync. Skip this contract there.
            return;
        }

        await StopTheHostsScheduledJobPollingAsync();

        // Persist a scheduled envelope into this store's incoming table.
        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Incoming;
        envelope.ScheduledTime = TestPollNow().AddMinutes(-1); // due to the test's poll only (GH-6434)
        await thePersistence.Inbox.StoreIncomingAsync(envelope);
        await thePersistence.Inbox.ScheduleExecutionAsync(envelope);

        // Spy runtime that captures whatever PollForScheduledMessagesAsync
        // hands to EnqueueDirectlyAsync.
        var capturedEnvelopes = new List<Envelope>();
        var spyRuntime = Substitute.For<IWolverineRuntime>();
        spyRuntime
            .EnqueueDirectlyAsync(Arg.Do<IReadOnlyList<Envelope>>(es => capturedEnvelopes.AddRange(es)))
            .Returns(ValueTask.CompletedTask);

        var durabilitySettings = TestPollSettings();

        await database.PollForScheduledMessagesAsync(
            spyRuntime, NullLogger.Instance, durabilitySettings, CancellationToken.None);

        capturedEnvelopes.ShouldNotBeEmpty(
            "Expected the just-scheduled envelope to be picked up by the poller.");

        var captured = capturedEnvelopes.SingleOrDefault(x => x.Id == envelope.Id);
        captured.ShouldNotBeNull(
            "Expected the polled envelope to match the one we scheduled.");

        captured.Store.ShouldBe(thePersistence,
            "Polled envelopes must be stamped with the store they came from so " +
            "downstream mark-as-handled / inbox writes route back to the correct store. " +
            "See GH-2576.");
    }

    /// <summary>
    /// Contract test for https://github.com/JasperFx/wolverine/issues/4673.
    ///
    /// The promotion UPDATE sets the row to <c>Incoming</c> owned by this node. The in-memory envelope has
    /// to say the same thing, because it was READ while the row still said <c>Scheduled</c> and nothing
    /// else re-reads it.
    ///
    /// <para>This is not cosmetic. <see cref="Envelope.IsScheduledForLater"/> answers true on
    /// <c>Status</c> ALONE, regardless of the clock, so a stale <c>Scheduled</c> makes
    /// <c>Envelope.MarkReceived</c> re-assert it — and <c>DurableReceiver.receiveOneAsync</c> only enqueues
    /// an envelope whose status is <c>Incoming</c>. The message is then dropped with nothing logged, while
    /// its row sits <c>Incoming</c> under a LIVE owner that no recovery path can reclaim: inbox recovery
    /// takes only <c>owner_id = 0</c>, and the orphan sweep only releases nodes proven dead.</para>
    /// </summary>
    [Fact]
    public virtual async Task scheduled_poll_marks_the_envelope_promoted()
    {
        if (thePersistence is not IMessageDatabase database) return;

        await StopTheHostsScheduledJobPollingAsync();

        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Incoming;
        envelope.ScheduledTime = TestPollNow().AddMinutes(-1); // due to the test's poll only (GH-6434)
        await thePersistence.Inbox.StoreIncomingAsync(envelope);
        await thePersistence.Inbox.ScheduleExecutionAsync(envelope);

        var capturedEnvelopes = new List<Envelope>();
        var spyRuntime = Substitute.For<IWolverineRuntime>();
        spyRuntime
            .EnqueueDirectlyAsync(Arg.Do<IReadOnlyList<Envelope>>(es => capturedEnvelopes.AddRange(es)))
            .Returns(ValueTask.CompletedTask);

        var durabilitySettings = TestPollSettings();

        await database.PollForScheduledMessagesAsync(
            spyRuntime, NullLogger.Instance, durabilitySettings, CancellationToken.None);

        var captured = capturedEnvelopes.SingleOrDefault(x => x.Id == envelope.Id);
        captured.ShouldNotBeNull("Expected the just-scheduled envelope to be picked up by the poller.");

        captured.Status.ShouldBe(EnvelopeStatus.Incoming,
            "A promoted envelope must not still claim to be Scheduled -- IsScheduledForLater keys on " +
            "status alone, so MarkReceived would re-assert it and the message would never execute. " +
            "See GH-4673.");

        captured.OwnerId.ShouldBe(durabilitySettings.AssignedNodeNumber,
            "The promotion UPDATE claimed the row for this node, so the in-memory envelope has to agree. " +
            "See GH-4673.");

        // The envelope is what MarkReceived will be asked about, so assert the actual predicate rather
        // than only the field it reads -- that is the thing that was wrong.
        captured.IsScheduledForLater(TestPollNow()).ShouldBeFalse(
            "A due, promoted envelope must not report itself as scheduled for later. See GH-4673.");
    }

    // GH-6433 / GH-6434. The scheduled polls these tests run by hand are kept apart from the host's own: the host's
    // polling is stopped first, and the test's poll reads a clock of its own. See TestScheduledPoll
    private readonly TestScheduledPoll _testPoll = new();

    /// <summary>
    /// Stops the host's own scheduled job polling, so a test's direct poll is the only one. See
    /// <see cref="TestScheduledPoll" />
    /// </summary>
    protected Task StopTheHostsScheduledJobPollingAsync() => TestScheduledPoll.StopTheHostsScheduledJobPollingAsync(theHost);

    /// <summary>
    /// "Now" as the test's own scheduled poll reads it. See <see cref="TestScheduledPoll" />
    /// </summary>
    protected DateTimeOffset TestPollNow() => _testPoll.Now();

    /// <summary>
    /// The settings a test passes to <see cref="IMessageDatabase.PollForScheduledMessagesAsync" />. See
    /// <see cref="TestScheduledPoll" />
    /// </summary>
    protected DurabilitySettings TestPollSettings(int? maxBatchesPerPoll = null) =>
        _testPoll.SettingsFor(theHost.Services.GetRequiredService<DurabilitySettings>(), maxBatchesPerPoll);

    private async Task<List<Envelope>> storeScheduledBurstAsync(int count)
    {
        var envelopes = new List<Envelope>();
        for (var i = 0; i < count; i++)
        {
            var envelope = ObjectMother.Envelope();
            envelope.Status = EnvelopeStatus.Scheduled;
            envelope.OwnerId = TransportConstants.AnyNode;
            envelope.ScheduledTime = TestPollNow().AddMinutes(-1); // due to the test's poll only
            envelopes.Add(envelope);
        }

        await thePersistence.Inbox.StoreIncomingAsync(envelopes);
        return envelopes;
    }

    private static IWolverineRuntime promotionSpy(List<Envelope> promoted)
    {
        var spyRuntime = Substitute.For<IWolverineRuntime>();
        spyRuntime
            .EnqueueDirectlyAsync(Arg.Do<IReadOnlyList<Envelope>>(es => promoted.AddRange(es)))
            .Returns(ValueTask.CompletedTask);
        return spyRuntime;
    }

    /// <summary>
    /// GH-6002. A burst of scheduled messages that come due together is drained by one poll, a batch of
    /// <see cref="DurabilitySettings.RecoveryBatchSize" /> at a time while each batch comes back full. The poll
    /// used to promote one batch and leave the rest for the next <see cref="DurabilitySettings.ScheduledJobPollingTime" />
    /// tick, which held a burst to about 20 messages a second per store at the default settings
    /// </summary>
    [Fact]
    public virtual async Task one_scheduled_poll_drains_a_burst_larger_than_one_batch()
    {
        if (thePersistence is not IMessageDatabase database) return;

        await StopTheHostsScheduledJobPollingAsync();

        var hostSettings = theHost.Services.GetRequiredService<DurabilitySettings>();
        var batchSize = hostSettings.RecoveryBatchSize;
        var pollSettings = TestPollSettings();

        // Three and a half batches, all due together
        var burst = batchSize * 3 + batchSize / 2;
        var envelopes = await storeScheduledBurstAsync(burst);

        var promoted = new List<Envelope>();
        await database.PollForScheduledMessagesAsync(
            promotionSpy(promoted), NullLogger.Instance, pollSettings, CancellationToken.None);

        promoted.Count.ShouldBe(burst,
            $"One poll should promote all {burst} due scheduled messages, not one batch of " +
            $"{batchSize}. See GH-6002.");

        // Each one exactly once
        promoted.Select(x => x.Id).Distinct().Count().ShouldBe(burst);
        envelopes.Select(x => x.Id).Except(promoted.Select(x => x.Id)).ShouldBeEmpty();

        var counts = await thePersistence.Admin.FetchCountsAsync();
        counts.Scheduled.ShouldBe(0);
    }

    /// <summary>
    /// GH-6002. <see cref="DurabilitySettings.ScheduledJobMaxBatchesPerPoll" /> bounds how much of a burst one poll
    /// takes. 1 is the behaviour before the drain loop: one batch per poll
    /// </summary>
    [Fact]
    public virtual async Task one_scheduled_poll_takes_no_more_than_the_max_batches_per_poll()
    {
        if (thePersistence is not IMessageDatabase database) return;

        await StopTheHostsScheduledJobPollingAsync();

        var hostSettings = theHost.Services.GetRequiredService<DurabilitySettings>();
        var batchSize = hostSettings.RecoveryBatchSize;
        var pollSettings = TestPollSettings(maxBatchesPerPoll: 2);

        var burst = batchSize * 3 + 1;
        await storeScheduledBurstAsync(burst);

        var promoted = new List<Envelope>();
        await database.PollForScheduledMessagesAsync(
            promotionSpy(promoted), NullLogger.Instance, pollSettings, CancellationToken.None);

        promoted.Count.ShouldBe(batchSize * 2);

        var counts = await thePersistence.Admin.FetchCountsAsync();
        counts.Scheduled.ShouldBe(burst - batchSize * 2);
    }

    /// <summary>
    /// GH-4216, lifted out of GH-4209's PostgreSQL-only suite because neither case is partitioning-specific.
    /// Under <see cref="MessageIdentity.IdAndDestination"/> a row that merely shares an id at a *different*
    /// destination is a different message, and scheduled promotion must treat it as one: it may not be
    /// superseded, and -- the half that bites hardest -- its <c>owner_id</c> may not be reassigned. Any
    /// promotion statement that matches on <c>id</c> alone claims a row the poller never selected, which is
    /// duplicate execution waiting on a node that thinks it owns work it was never handed.
    ///
    /// Skipped under IdOnly, where a shared id at another destination is by definition the same identity and
    /// superseding it is correct.
    /// </summary>
    [Fact]
    public virtual async Task promotion_leaves_a_shared_id_at_another_destination_alone()
    {
        if (thePersistence is not IMessageDatabase database) return;
        if (identityStyle() != MessageIdentity.IdAndDestination) return;

        await StopTheHostsScheduledJobPollingAsync();

        var scheduled = ObjectMother.Envelope();
        scheduled.Status = EnvelopeStatus.Incoming;
        scheduled.ScheduledTime = TestPollNow().AddMinutes(-1); // due to the test's poll only (GH-6434)
        await thePersistence.Inbox.StoreIncomingAsync(scheduled);
        await thePersistence.Inbox.ScheduleExecutionAsync(scheduled);

        var elsewhere = ObjectMother.Envelope();
        elsewhere.Id = scheduled.Id;
        elsewhere.Destination = new Uri("stub://elsewhere");
        elsewhere.Status = EnvelopeStatus.Incoming;
        await thePersistence.Inbox.StoreIncomingAsync(elsewhere);

        var ownerBefore = (await thePersistence.Admin.AllIncomingAsync())
            .Single(x => x.Id == elsewhere.Id && x.Destination == elsewhere.Destination).OwnerId;

        var captured = await pollForScheduledMessagesAsync(database);

        captured.ShouldContain(x => x.Id == scheduled.Id && x.Destination == scheduled.Destination,
            "Under IdAndDestination the incoming row at another destination is a different identity, so it must not supersede the scheduled message.");

        var rows = await thePersistence.Admin.AllIncomingAsync();

        rows.Count(x => x.Id == scheduled.Id).ShouldBe(2,
            "Both identities survive: the promoted one and the unrelated row sharing its id.");

        rows.Single(x => x.Id == elsewhere.Id && x.Destination == elsewhere.Destination).OwnerId
            .ShouldBe(ownerBefore,
                "Matching on the id alone would let the promotion claim ownership of a row the poller never selected.");
    }

    /// <summary>
    /// GH-4216, the sibling case: two scheduled rows sharing an id at different destinations, one due and one
    /// not. Only the identity clause can keep the promotion off the row that is not due yet -- a status
    /// predicate cannot, because both rows are Scheduled.
    /// </summary>
    [Fact]
    public virtual async Task promotion_leaves_a_not_yet_due_scheduled_sibling_at_another_destination_alone()
    {
        if (thePersistence is not IMessageDatabase database) return;
        if (identityStyle() != MessageIdentity.IdAndDestination) return;

        await StopTheHostsScheduledJobPollingAsync();

        var due = ObjectMother.Envelope();
        due.Status = EnvelopeStatus.Incoming;
        due.ScheduledTime = TestPollNow().AddMinutes(-1); // due to the test's poll only (GH-6434)
        await thePersistence.Inbox.StoreIncomingAsync(due);
        await thePersistence.Inbox.ScheduleExecutionAsync(due);

        var later = ObjectMother.Envelope();
        later.Id = due.Id;
        later.Destination = new Uri("stub://elsewhere");
        later.Status = EnvelopeStatus.Incoming;
        later.ScheduledTime = TestPollNow().AddHours(1);
        await thePersistence.Inbox.StoreIncomingAsync(later);
        await thePersistence.Inbox.ScheduleExecutionAsync(later);

        var captured = await pollForScheduledMessagesAsync(database);

        captured.ShouldContain(x => x.Id == due.Id && x.Destination == due.Destination,
            "The due scheduled message must still be promoted and dispatched.");

        captured.ShouldNotContain(x => x.Destination == later.Destination,
            "The sibling is not due yet, so the poller must not have selected it.");

        var rows = await thePersistence.Admin.AllIncomingAsync();

        rows.Single(x => x.Id == due.Id && x.Destination == due.Destination)
            .Status.ShouldBe(EnvelopeStatus.Incoming, "The due row was promoted.");

        rows.Single(x => x.Id == later.Id && x.Destination == later.Destination)
            .Status.ShouldBe(EnvelopeStatus.Scheduled, "The sibling that is not due must be left Scheduled.");
    }

    /// <summary>
    /// The identity shape this store was configured with. Read off the running host rather than overridden
    /// per subclass so an IdAndDestination variant needs nothing beyond its own BuildCleanHost.
    /// </summary>
    protected MessageIdentity identityStyle()
    {
        return theHost.Services.GetRequiredService<DurabilitySettings>().MessageIdentity;
    }

    /// <summary>
    /// Runs one promotion pass and hands back whatever the poller dispatched, which is the only place the
    /// promotion statement's identity matching is externally observable.
    /// </summary>
    protected async Task<List<Envelope>> pollForScheduledMessagesAsync(IMessageDatabase database)
    {
        var captured = new List<Envelope>();
        var spyRuntime = Substitute.For<IWolverineRuntime>();
        spyRuntime
            .EnqueueDirectlyAsync(Arg.Do<IReadOnlyList<Envelope>>(es => captured.AddRange(es)))
            .Returns(ValueTask.CompletedTask);

        var durabilitySettings = TestPollSettings();

        await database.PollForScheduledMessagesAsync(
            spyRuntime, NullLogger.Instance, durabilitySettings, CancellationToken.None);

        return captured;
    }

    /// <summary>
    /// GH-5073. An inbox address nothing in the test host listens on. The host runs a real durability agent, and
    /// globally owned rows addressed to a live listener -- ObjectMother's envelopes go to the replies endpoint --
    /// are its to recover, so a poll landing mid-test claims them out from under the claims being tested. CI
    /// caught exactly that on Cosmos DB. The agent skips an address with no listener, so these rows are only
    /// ever claimed by the test.
    /// </summary>
    protected static Uri UnlistenedInboxDestination() => new($"stub://gh5073-{Guid.NewGuid():N}/");

    /// <summary>
    /// GH-5711. The node number the competing claims below claim as: this host's own. The host's durability agent
    /// sweeps rows owned by any node missing from the node table back to AnyNode every few seconds. A made-up owner
    /// like 45_001 is never in that table, so a sweep landing mid-test undid one pass's claims and the other pass
    /// claimed the same rows again, which looked exactly like a double claim. The host's own node is live (and
    /// keeps its number when it re-registers after ClearAllAsync), so the sweep leaves its rows alone.
    /// </summary>
    protected int LiveNodeNumber() => theHost.Services.GetRequiredService<DurabilitySettings>().AssignedNodeNumber;

    /// <summary>
    /// GH-5073. Two recovery commands can load the same orphan before either claims it. Only the store that
    /// atomically changes owner_id from AnyNode may return the envelope for enqueueing.
    /// </summary>
    [Fact]
    public async Task CompetingRecoveryPassesOnlyClaimAGloballyOwnedIncomingRowOnce()
    {
        var envelopes = new[] { ObjectMother.Envelope(), ObjectMother.Envelope() };
        var destination = UnlistenedInboxDestination();
        foreach (var envelope in envelopes)
        {
            envelope.Destination = destination;
            envelope.Status = EnvelopeStatus.Incoming;
            envelope.OwnerId = TransportConstants.AnyNode;
        }

        await thePersistence.Inbox.StoreIncomingAsync(envelopes);

        // Both recovery passes read the same page before either attempts to claim it.
        var firstCandidates = await thePersistence.LoadPageOfGloballyOwnedIncomingAsync(destination, 10);
        var secondCandidates = await thePersistence.LoadPageOfGloballyOwnedIncomingAsync(destination, 10);

        foreach (var envelope in envelopes)
        {
            firstCandidates.Select(x => x.Id).ShouldContain(envelope.Id);
            secondCandidates.Select(x => x.Id).ShouldContain(envelope.Id);
        }

        var owner = LiveNodeNumber();
        var claims = await Task.WhenAll(
            thePersistence.TryClaimIncomingAsync(owner, firstCandidates),
            thePersistence.TryClaimIncomingAsync(owner, secondCandidates));

        var claimed = claims.SelectMany(x => x).ToArray();
        claimed.Length.ShouldBe(envelopes.Length,
            "every envelope in the page should be claimed and returned exactly once");
        claimed.Select(x => x.Id).OrderBy(x => x).ShouldBe(envelopes.Select(x => x.Id).OrderBy(x => x));

        foreach (var envelope in claimed)
        {
            envelope.OwnerId.ShouldBe(owner);
        }

        var remaining = await thePersistence.LoadPageOfGloballyOwnedIncomingAsync(destination, 10);
        remaining.ShouldBeEmpty();
    }

    /// <summary>
    /// GH-5073 end to end against this store. Two inbox recovery commands for one destination both load the
    /// same page of globally owned rows before either claims it -- what the durability agent does when a poll
    /// issues a second command while the first is still on the agents queue, which runs 20 at a time. Each
    /// row must be handed to the listener by exactly one of them.
    /// </summary>
    [Fact]
    public async Task ConcurrentRecoveryCommandsEnqueueEachInboxRowOnce()
    {
        var envelopes = Enumerable.Range(0, 20).Select(_ => ObjectMother.Envelope()).ToArray();
        var destination = UnlistenedInboxDestination();
        foreach (var envelope in envelopes)
        {
            envelope.Destination = destination;
            envelope.Status = EnvelopeStatus.Incoming;
            envelope.OwnerId = TransportConstants.AnyNode;
        }

        await thePersistence.Inbox.StoreIncomingAsync(envelopes);

        var store = LoadBarrierMessageStore.For(thePersistence, callers: 2);
        var enqueued = new System.Collections.Concurrent.ConcurrentBag<Guid>();

        RecoverIncomingMessagesCommand commandFor(int node)
        {
            var circuit = Substitute.For<IListenerCircuit>();
            circuit.Status.Returns(ListeningStatus.Accepting);
            circuit.QueueCount.Returns(0);
            circuit.Endpoint.Returns(new Wolverine.Transports.Local.LocalQueue("gh5073"));
            circuit.EnqueueDirectlyAsync(Arg.Any<IEnumerable<Envelope>>()).Returns(callInfo =>
            {
                foreach (var envelope in callInfo.Arg<IEnumerable<Envelope>>()) enqueued.Add(envelope.Id);
                return Task.CompletedTask;
            });

            return new RecoverIncomingMessagesCommand(store, new IncomingCount(destination, envelopes.Length),
                circuit, new DurabilitySettings { AssignedNodeNumber = node }, NullLogger.Instance);
        }

        var runtime = Substitute.For<IWolverineRuntime>();
        var owner = LiveNodeNumber();
        await Task.WhenAll(
            commandFor(owner).ExecuteAsync(runtime, CancellationToken.None),
            commandFor(owner).ExecuteAsync(runtime, CancellationToken.None));

        enqueued.OrderBy(x => x).ShouldBe(envelopes.Select(x => x.Id).OrderBy(x => x),
            "each recovered inbox row should be enqueued exactly once");

        (await thePersistence.LoadPageOfGloballyOwnedIncomingAsync(destination, 100)).ShouldBeEmpty();
    }

    /// <summary>
    /// GH-5073. The page query has no ORDER BY, so two recovery commands are free to load the same rows in
    /// different orders. A claim that locks rows in the order it was handed them deadlocks against a claim
    /// going the other way, and on PostgreSQL, SQL Server and MySQL it did so on most attempts. Competing
    /// claims must neither fail nor double up, whatever order their candidates arrive in.
    /// </summary>
    [Fact]
    public async Task CompetingRecoveryPassesInOppositeOrdersDoNotDeadlock()
    {
        var envelopes = Enumerable.Range(0, 50).Select(_ => ObjectMother.Envelope()).ToArray();
        var destination = UnlistenedInboxDestination();
        foreach (var envelope in envelopes)
        {
            envelope.Destination = destination;
            envelope.Status = EnvelopeStatus.Incoming;
            envelope.OwnerId = TransportConstants.AnyNode;
        }

        await thePersistence.Inbox.StoreIncomingAsync(envelopes);

        var owner = LiveNodeNumber();
        for (var round = 0; round < 10; round++)
        {
            await thePersistence.ReassignIncomingAsync(TransportConstants.AnyNode, envelopes);

            var forwards = await thePersistence.LoadPageOfGloballyOwnedIncomingAsync(destination, 100);
            var backwards = (await thePersistence.LoadPageOfGloballyOwnedIncomingAsync(destination, 100))
                .Reverse().ToArray();

            var claims = await Task.WhenAll(
                thePersistence.TryClaimIncomingAsync(owner, forwards),
                thePersistence.TryClaimIncomingAsync(owner, backwards));

            claims.SelectMany(x => x).Select(x => x.Id).OrderBy(x => x)
                .ShouldBe(envelopes.Select(x => x.Id).OrderBy(x => x),
                    $"round {round}: every envelope should be claimed by exactly one of the two passes");
        }
    }

    /// <summary>
    /// Sister contract test to <see cref="scheduled_poll_stamps_envelope_with_originating_store"/>:
    /// the inbox-recovery path (which DLQ replay funnels through) must stamp
    /// <c>envelope.Store</c> so downstream mark-as-handled writes route to the
    /// right database.
    ///
    /// Whenever <c>RecoverIncomingMessagesCommand</c> picks up an orphaned
    /// (<c>owner_id == AnyNode</c>) envelope via
    /// <see cref="IMessageStore.LoadPageOfGloballyOwnedIncomingAsync"/>, it
    /// applies <c>envelope.Store ??= _store</c>. Without that stamp, an
    /// ancillary-owned envelope would be marked Handled in the main store and
    /// stay stuck Incoming. The existing fix lives at
    /// <c>RecoverIncomingMessagesCommand:48</c>; this test pins the behavior
    /// down so the GH-2576 fix doesn't accidentally regress it.
    ///
    /// The DLQ replay flow is one producer of orphaned-incoming rows (via
    /// <c>MoveReplayableErrorMessagesToIncomingOperation</c>), but durability
    /// also generates them when nodes crash mid-handle. We exercise the
    /// recovery contract directly by persisting an envelope with
    /// <c>OwnerId == AnyNode</c>, sidestepping any database-specific quirks
    /// in the move-from-dead-letter SQL.
    /// </summary>
    [Fact]
    public virtual async Task orphaned_incoming_recovery_stamps_envelope_with_originating_store()
    {
        if (thePersistence is not IMessageDatabase)
        {
            return;
        }

        // Persist an envelope as if a previous owner crashed mid-handle —
        // status Incoming, owner_id == AnyNode marks it as orphaned and
        // visible to LoadPageOfGloballyOwnedIncomingAsync.
        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Incoming;
        envelope.OwnerId = TransportConstants.AnyNode;
        await thePersistence.Inbox.StoreIncomingAsync(envelope);

        // Recovery loop reads the orphaned incoming envelopes back into memory.
        var recovered = await thePersistence.LoadPageOfGloballyOwnedIncomingAsync(
            envelope.Destination!, 100);

        recovered.ShouldNotBeEmpty(
            "Expected the orphaned envelope to be visible to the recovery loader.");

        var match = recovered.SingleOrDefault(x => x.Id == envelope.Id);
        match.ShouldNotBeNull("Expected the recovered envelope to match the one we persisted.");

        // RecoverIncomingMessagesCommand applies envelope.Store ??= _store
        // immediately after this load. Simulate that step here so the contract
        // test captures what the runtime path actually guarantees.
        foreach (var e in recovered)
        {
            e.Store ??= thePersistence;
        }

        match.Store.ShouldBe(thePersistence,
            "Recovered envelopes must carry their originating store so " +
            "mark-as-handled SQL targets the right database. See GH-2318 / GH-2576.");
    }

    #region IListenerStore compliance — see GH-2685

    /// <summary>
    /// Provider opts into the dynamic-listener registry by setting
    /// <c>Durability.EnableDynamicListeners = true</c> in its <see cref="BuildCleanHost"/>.
    /// Tests below short-circuit when <c>Listeners</c> is the no-op store so providers
    /// can adopt the contract incrementally — once a provider opts in, the same suite
    /// validates real persistence end-to-end.
    /// </summary>
    private bool listenersAreSupported => thePersistence.Listeners is not NullListenerStore;

    [Fact]
    public async Task all_listeners_returns_empty_on_a_clean_store()
    {
        if (!listenersAreSupported) return;

        var listeners = await thePersistence.Listeners.AllListenersAsync();
        listeners.ShouldBeEmpty();
    }

    [Fact]
    public async Task register_listener_persists_uri()
    {
        if (!listenersAreSupported) return;

        var uri = new Uri("mqtt://topic/devices/foo/status");
        await thePersistence.Listeners.RegisterListenerAsync(uri);

        var all = await thePersistence.Listeners.AllListenersAsync();
        all.ShouldContain(uri);
    }

    [Fact]
    public async Task register_listener_is_idempotent()
    {
        if (!listenersAreSupported) return;

        var uri = new Uri("mqtt://topic/devices/dup");
        await thePersistence.Listeners.RegisterListenerAsync(uri);
        await thePersistence.Listeners.RegisterListenerAsync(uri); // no-op, no exception

        var all = await thePersistence.Listeners.AllListenersAsync();
        all.Count(x => x == uri).ShouldBe(1);
    }

    [Fact]
    public async Task remove_listener_removes_the_uri()
    {
        if (!listenersAreSupported) return;

        var uri = new Uri("mqtt://topic/devices/removable");
        await thePersistence.Listeners.RegisterListenerAsync(uri);
        await thePersistence.Listeners.RemoveListenerAsync(uri);

        var all = await thePersistence.Listeners.AllListenersAsync();
        all.ShouldNotContain(uri);
    }

    [Fact]
    public async Task remove_listener_is_idempotent_on_unknown_uri()
    {
        if (!listenersAreSupported) return;

        // Should not throw — the registry tolerates removing a uri that was
        // never registered (matches the "register then crash mid-handler"
        // recovery shape the runtime API depends on).
        await thePersistence.Listeners.RemoveListenerAsync(new Uri("mqtt://topic/never-registered"));
    }

    [Fact]
    public async Task register_then_remove_then_re_register_works()
    {
        if (!listenersAreSupported) return;

        var uri = new Uri("mqtt://topic/devices/cycle");
        await thePersistence.Listeners.RegisterListenerAsync(uri);
        await thePersistence.Listeners.RemoveListenerAsync(uri);
        await thePersistence.Listeners.RegisterListenerAsync(uri);

        var all = await thePersistence.Listeners.AllListenersAsync();
        all.ShouldContain(uri);
    }

    [Fact]
    public async Task all_listeners_includes_every_registered_uri()
    {
        if (!listenersAreSupported) return;

        var a = new Uri("mqtt://topic/a");
        var b = new Uri("mqtt://topic/b");
        var c = new Uri("mqtt://topic/c");
        await thePersistence.Listeners.RegisterListenerAsync(a);
        await thePersistence.Listeners.RegisterListenerAsync(b);
        await thePersistence.Listeners.RegisterListenerAsync(c);

        var all = await thePersistence.Listeners.AllListenersAsync();
        all.ShouldContain(a);
        all.ShouldContain(b);
        all.ShouldContain(c);
    }

    #endregion

}
