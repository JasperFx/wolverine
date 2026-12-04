using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Persistence.Durability;
using Wolverine.Transports;
using Xunit;

namespace Wolverine.ComplianceTests;

/// <summary>
/// GH-6149. The move to dead letter storage deletes the inbox row and writes the dead letter. Both happen or neither
/// does: a dead-letter write that fails must leave the inbox row in place, or the message is lost, because the broker
/// delivery was acknowledged when the row was stored. Each store makes its dead-letter writes fail its own way (a
/// trigger that refuses the insert, say)
/// </summary>
public abstract class DeadLetterMoveAtomicityCompliance : IAsyncLifetime
{
    public IHost theHost { get; private set; } = null!;
    protected IMessageStore thePersistence = null!;

    public abstract Task<IHost> BuildCleanHost();

    /// <summary>
    /// From now on, every write of a dead letter fails in the database, after the inbox row was deleted
    /// </summary>
    protected abstract Task refuseDeadLetterWritesAsync();

    /// <summary>
    /// Undo <see cref="refuseDeadLetterWritesAsync"/>. Also called at the end of every test, so it must succeed when
    /// nothing was refused
    /// </summary>
    protected abstract Task allowDeadLetterWritesAsync();

    public async ValueTask InitializeAsync()
    {
        theHost = await BuildCleanHost();
        await theHost.ResetResourceState();
        thePersistence = theHost.Services.GetRequiredService<IMessageStore>();

        await allowDeadLetterWritesAsync();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await allowDeadLetterWritesAsync();
        }
        finally
        {
            await theHost.StopAsync();
            theHost.Dispose();
        }
    }

    private async Task<Envelope> storeIncomingAsync()
    {
        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Incoming;
        envelope.OwnerId = 1;

        await thePersistence.Inbox.StoreIncomingAsync(envelope);
        return envelope;
    }

    [Fact]
    public async Task a_dead_letter_write_that_fails_leaves_the_inbox_row()
    {
        var envelope = await storeIncomingAsync();

        await refuseDeadLetterWritesAsync();

        await Should.ThrowAsync<Exception>(() =>
            thePersistence.Inbox.MoveToDeadLetterStorageAsync(envelope, new DivideByZeroException("Boom!")));

        var counts = await thePersistence.Admin.FetchCountsAsync();
        counts.Incoming.ShouldBe(1);
        counts.DeadLetter.ShouldBe(0);

        var stored = await thePersistence.Admin.AllIncomingAsync();
        stored.Single().Id.ShouldBe(envelope.Id);
    }

    [Fact]
    public async Task a_dead_letter_write_with_faults_that_fails_leaves_the_inbox_row()
    {
        if (thePersistence is not IDeadLetterFaultStorage storage) return;

        var envelope = await storeIncomingAsync();

        await refuseDeadLetterWritesAsync();

        var faults = new DeadLetterFaults();
        await Should.ThrowAsync<Exception>(() =>
            storage.MoveToDeadLetterStorageAsync(envelope, new DivideByZeroException("Boom!"), faults));

        faults.Written.ShouldBeFalse();

        var counts = await thePersistence.Admin.FetchCountsAsync();
        counts.Incoming.ShouldBe(1);
        counts.DeadLetter.ShouldBe(0);
    }

    [Fact]
    public async Task the_inbox_row_left_by_a_failed_move_is_scheduled_to_run_again()
    {
        var envelope = await storeIncomingAsync();

        await refuseDeadLetterWritesAsync();

        await Should.ThrowAsync<Exception>(() =>
            thePersistence.Inbox.MoveToDeadLetterStorageAsync(envelope, new DivideByZeroException("Boom!")));

        // What DurableReceiver's hand-back does once every attempt to dead letter the envelope failed
        envelope.OwnerId = TransportConstants.AnyNode;
        envelope.ScheduledTime = DateTimeOffset.UtcNow.Add(30.Seconds());
        envelope.Status = EnvelopeStatus.Scheduled;
        await thePersistence.Inbox.ScheduleExecutionAsync(envelope);

        var counts = await thePersistence.Admin.FetchCountsAsync();
        counts.Incoming.ShouldBe(0);
        counts.Scheduled.ShouldBe(1);
        counts.DeadLetter.ShouldBe(0);
    }

    [Fact]
    public async Task the_move_completes_once_dead_letter_writes_work_again()
    {
        var envelope = await storeIncomingAsync();

        await refuseDeadLetterWritesAsync();
        await Should.ThrowAsync<Exception>(() =>
            thePersistence.Inbox.MoveToDeadLetterStorageAsync(envelope, new DivideByZeroException("Boom!")));

        await allowDeadLetterWritesAsync();
        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(envelope, new DivideByZeroException("Boom!"));

        var counts = await thePersistence.Admin.FetchCountsAsync();
        counts.Incoming.ShouldBe(0);
        counts.DeadLetter.ShouldBe(1);
    }

    [Fact]
    public async Task an_envelope_already_dead_lettered_retires_its_inbox_row()
    {
        var envelope = await storeIncomingAsync();
        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(envelope, new DivideByZeroException("Boom!"));

        // The same message is received again, and fails again
        await thePersistence.Inbox.StoreIncomingAsync(envelope);
        await thePersistence.Inbox.MoveToDeadLetterStorageAsync(envelope, new DivideByZeroException("Boom!"));

        var counts = await thePersistence.Admin.FetchCountsAsync();
        counts.Incoming.ShouldBe(0);
        counts.DeadLetter.ShouldBe(1);
    }
}
