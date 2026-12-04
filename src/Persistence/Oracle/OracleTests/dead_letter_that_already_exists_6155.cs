using IntegrationTests;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Oracle;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.Tracking;

namespace OracleTests;

/// <summary>
/// GH-6155. <c>OracleMessageStore.MoveToDeadLetterStorageAsync</c> had no handling for ORA-00001, so when the dead
/// letter already existed (a retried move whose first attempt committed, or a message that came back and failed
/// again) every later attempt failed, and the receiver kept rescheduling a message that could never be retired. A
/// duplicate dead letter means "already dead lettered", as it does for <c>MessageDatabase</c>: the move completes
/// and the inbox row is deleted
/// </summary>
[Collection("oracle")]
public class dead_letter_that_already_exists_6155
{
    private static async Task<IHost> startHostAsync(MessageIdentity identity)
    {
        // The two schemas the compliance suites use for each identity shape, whose tables have the matching keys
        var schemaName = identity == MessageIdentity.IdOnly ? "WOLVERINE" : "WOLVERINE2";

        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.PersistMessagesWithOracle(Servers.OracleConnectionString, schemaName);
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.MessageIdentity = identity;
            }).StartAsync();

        await host.GetRuntime().Storage.Admin.ClearAllAsync();

        return host;
    }

    [Theory]
    [InlineData(MessageIdentity.IdOnly)]
    [InlineData(MessageIdentity.IdAndDestination)]
    public async Task dead_lettering_the_same_envelope_twice_completes_the_move(MessageIdentity identity)
    {
        using var host = await startHostAsync(identity);
        var store = host.GetRuntime().Storage;

        var envelope = ObjectMother.Envelope();
        await store.Inbox.StoreIncomingAsync(envelope);
        await store.Inbox.MoveToDeadLetterStorageAsync(envelope, new DivideByZeroException("first"));

        // The message comes back into the inbox and fails again
        await store.Inbox.StoreIncomingAsync(envelope);
        await store.Inbox.MoveToDeadLetterStorageAsync(envelope, new DivideByZeroException("second"));

        (await store.Admin.AllIncomingAsync()).ShouldNotContain(x => x.Id == envelope.Id,
            "The move completed, so the inbox row is gone");

        (await store.DeadLetters.QueryAsync(new DeadLetterEnvelopeQuery([envelope.Id]), CancellationToken.None))
            .Envelopes.ShouldHaveSingleItem().ExceptionMessage.ShouldBe("first");

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(MessageIdentity.IdOnly)]
    [InlineData(MessageIdentity.IdAndDestination)]
    public async Task retrying_a_move_whose_first_attempt_committed_succeeds(MessageIdentity identity)
    {
        using var host = await startHostAsync(identity);
        var store = host.GetRuntime().Storage;

        var envelope = ObjectMother.Envelope();
        await store.Inbox.StoreIncomingAsync(envelope);
        await store.Inbox.MoveToDeadLetterStorageAsync(envelope, new DivideByZeroException("first"));

        // The first attempt committed on the server, but the caller never heard, so it tries again
        await store.Inbox.MoveToDeadLetterStorageAsync(envelope, new DivideByZeroException("first"));

        (await store.DeadLetters.QueryAsync(new DeadLetterEnvelopeQuery([envelope.Id]), CancellationToken.None))
            .Envelopes.ShouldHaveSingleItem();

        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}
