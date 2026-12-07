using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Runtime.Serialization;
using Wolverine.Tracking;
using Wolverine.Transports.Sending;
using Xunit;

namespace Wolverine.ComplianceTests;

/// <summary>
/// GH-3475. Compliance facts for <see cref="INativeScheduledMessageStore" />, the main store's table of broker handles
/// on natively scheduled messages (the Azure Service Bus sequence numbers), which is what lets any node cancel or
/// reschedule them. Every relational store that provisions the table subclasses this with its persistence
/// </summary>
public abstract class NativeScheduledMessageStoreCompliance : IAsyncLifetime
{
    private IHost _host = null!;

    /// <summary>Wire this provider's message persistence into the options.</summary>
    protected abstract void configurePersistence(WolverineOptions opts);

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.Durability.Mode = DurabilityMode.Solo;

                // What Azure Service Bus's EnableNativeScheduledCancellation() flips
                opts.Durability.TrackNativeScheduledMessages = true;

                configurePersistence(opts);
            }).StartAsync(TestContext.Current.CancellationToken);

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        if (_host == null!) return;

        await _host.StopAsync();
        _host.Dispose();
    }

    private INativeScheduledMessageStore theStore => _host.GetRuntime().Storage.NativeScheduledMessages;

    private static NativeScheduledMessage scheduled(DateTimeOffset time, string? groupId = null,
        string? tenantId = null, string? sagaId = null, string messageType = "reminder", long handle = 42)
    {
        var envelope = new Envelope
        {
            Id = Guid.NewGuid(),
            Destination = new Uri("asb://queue/reminders"),
            ScheduledTime = time,
            MessageType = messageType,
            ContentType = "application/json",
            GroupId = groupId,
            TenantId = tenantId,
            SagaId = sagaId,
            Data = "{\"Name\":\"Shiner\"}"u8.ToArray()
        };

        return new NativeScheduledMessage(envelope.Id, envelope.Destination!, time)
        {
            MessageType = messageType,
            GroupId = groupId,
            TenantId = tenantId,
            SagaId = sagaId,
            NativeHandle = handle,
            SerializedEnvelope = EnvelopeSerializer.Serialize(envelope)
        };
    }

    [Fact]
    public void the_main_store_keeps_handles_when_a_transport_asks_for_it()
    {
        theStore.Enabled.ShouldBeTrue();
    }

    [Fact]
    public async Task keeps_and_finds_a_handle_by_envelope_id()
    {
        var time = DateTimeOffset.UtcNow.AddHours(1);
        var message = scheduled(time, "booking/1", "red", "saga-1", handle: 12345678901L);

        await theStore.StoreNativeScheduledAsync(message, CancellationToken.None);

        var found = (await theStore.FindNativeScheduledAsync(
            new ScheduledMessageQuery { MessageIds = [message.EnvelopeId] }, CancellationToken.None)).Single();

        found.EnvelopeId.ShouldBe(message.EnvelopeId);
        found.Destination.ShouldBe(new Uri("asb://queue/reminders"));
        found.GroupId.ShouldBe("booking/1");
        found.TenantId.ShouldBe("red");
        found.SagaId.ShouldBe("saga-1");
        found.MessageType.ShouldBe("reminder");
        found.ScheduledTime.ShouldBe(time, TimeSpan.FromSeconds(1));

        // Handed back in its invariant string form, for the transport to read
        found.NativeHandle.ShouldBe("12345678901");

        // The envelope comes back whole, ready to be scheduled again
        var envelope = EnvelopeSerializer.Deserialize(found.SerializedEnvelope!);
        envelope.Id.ShouldBe(message.EnvelopeId);
        envelope.GroupId.ShouldBe("booking/1");
        envelope.Data.ShouldBe("{\"Name\":\"Shiner\"}"u8.ToArray());
    }

    [Fact]
    public async Task finds_handles_by_group_message_type_tenant_and_saga()
    {
        var time = DateTimeOffset.UtcNow.AddHours(1);
        var group = "booking/" + Guid.NewGuid().ToString("N");

        var first = scheduled(time, group, "red", "saga-a");
        var second = scheduled(time, group, "blue", "saga-b", messageType: "invoice");
        var elsewhere = scheduled(time, "booking/other", "red", "saga-a");

        foreach (var message in new[] { first, second, elsewhere })
        {
            await theStore.StoreNativeScheduledAsync(message, CancellationToken.None);
        }

        async Task<Guid[]> idsFor(ScheduledMessageQuery query) =>
            (await theStore.FindNativeScheduledAsync(query, CancellationToken.None)).Select(x => x.EnvelopeId)
            .OrderBy(x => x).ToArray();

        (await idsFor(new ScheduledMessageQuery { GroupId = group }))
            .ShouldBe(new[] { first.EnvelopeId, second.EnvelopeId }.OrderBy(x => x).ToArray());

        (await idsFor(new ScheduledMessageQuery { GroupId = group, TenantId = "red" }))
            .ShouldBe([first.EnvelopeId]);

        (await idsFor(new ScheduledMessageQuery { GroupId = group, MessageType = "invoice" }))
            .ShouldBe([second.EnvelopeId]);

        (await idsFor(new ScheduledMessageQuery { GroupId = group, SagaId = "saga-b" }))
            .ShouldBe([second.EnvelopeId]);
    }

    [Fact]
    public async Task storing_again_replaces_the_handle()
    {
        var message = scheduled(DateTimeOffset.UtcNow.AddHours(1), handle: 1);
        await theStore.StoreNativeScheduledAsync(message, CancellationToken.None);

        // What a reschedule leaves behind: the same envelope id at a new time under a new sequence number
        var later = DateTimeOffset.UtcNow.AddHours(5);
        var moved = new NativeScheduledMessage(message.EnvelopeId, message.Destination, later)
        {
            MessageType = message.MessageType, NativeHandle = 2L, SerializedEnvelope = message.SerializedEnvelope
        };
        await theStore.StoreNativeScheduledAsync(moved, CancellationToken.None);

        var found = (await theStore.FindNativeScheduledAsync(
            new ScheduledMessageQuery { MessageIds = [message.EnvelopeId] }, CancellationToken.None)).Single();
        found.NativeHandle.ShouldBe("2");
        found.ScheduledTime.ShouldBe(later, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task deletes_by_envelope_id()
    {
        var one = scheduled(DateTimeOffset.UtcNow.AddHours(1));
        var two = scheduled(DateTimeOffset.UtcNow.AddHours(1));
        var three = scheduled(DateTimeOffset.UtcNow.AddHours(1));
        foreach (var message in new[] { one, two, three })
        {
            await theStore.StoreNativeScheduledAsync(message, CancellationToken.None);
        }

        await theStore.DeleteNativeScheduledAsync([one.EnvelopeId, two.EnvelopeId], CancellationToken.None);

        (await theStore.FindNativeScheduledAsync(
                new ScheduledMessageQuery { MessageIds = [one.EnvelopeId, two.EnvelopeId, three.EnvelopeId] },
                CancellationToken.None))
            .Select(x => x.EnvelopeId).ShouldBe([three.EnvelopeId]);
    }

    [Fact]
    public async Task deletes_the_handles_of_messages_already_due()
    {
        var group = "due/" + Guid.NewGuid().ToString("N");
        var due = scheduled(DateTimeOffset.UtcNow.AddMinutes(-5), group);
        var waiting = scheduled(DateTimeOffset.UtcNow.AddHours(1), group);
        await theStore.StoreNativeScheduledAsync(due, CancellationToken.None);
        await theStore.StoreNativeScheduledAsync(waiting, CancellationToken.None);

        await theStore.DeleteDueNativeScheduledAsync(DateTimeOffset.UtcNow, CancellationToken.None);

        (await theStore.FindNativeScheduledAsync(new ScheduledMessageQuery { GroupId = group },
            CancellationToken.None)).Select(x => x.EnvelopeId).ShouldBe([waiting.EnvelopeId]);
    }

    [Fact]
    public async Task clearing_the_store_clears_the_handles()
    {
        var group = "clear/" + Guid.NewGuid().ToString("N");
        await theStore.StoreNativeScheduledAsync(scheduled(DateTimeOffset.UtcNow.AddHours(1), group),
            CancellationToken.None);

        await _host.GetRuntime().Storage.Admin.ClearAllAsync();

        (await theStore.FindNativeScheduledAsync(new ScheduledMessageQuery { GroupId = group },
            CancellationToken.None)).ShouldBeEmpty();
    }
}
