#pragma warning disable xUnit1051
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Postgresql;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports.Sending;
using Xunit;

namespace Wolverine.AzureServiceBus.Tests;

/// <summary>
/// GH-3475 / PR #6198. Proves, against a REAL Azure Service Bus namespace, that a message scheduled natively with
/// <c>EnableNativeScheduledCancellation()</c> and then cancelled is never delivered, and that a rescheduled one is
/// delivered once, at its new time. The emulator (2.0.1) still delivers a cancelled scheduled message when its time
/// comes, so <see cref="native_scheduled_cancellation_3475"/> can only check that the message left the queue.
///
/// <para>
/// Every case skips unless <see cref="ConnectionVariable"/> holds the connection string of a real namespace (with
/// Manage rights, since the queues are created and deleted here), so it never runs, and is never red, in CI or the
/// local gate. The tenant case also needs <see cref="TenantConnectionVariable"/>. The handle table lives in the
/// docker-compose PostgreSQL (<see cref="Servers.PostgresConnectionString"/>), in a schema of each case's own.
/// </para>
///
/// <para>
/// Every case that proves non-delivery schedules a control message for the same time in the same queue and never
/// cancels it. The control has to arrive, which proves the listener was up and the wait was long enough, and the
/// cancelled message must not have arrived by then plus <see cref="Settle"/>. Every queue is named with a prefix of
/// the case's own (<c>wvnsc-{utc timestamp}-{random}</c>) and deleted afterwards, also when the case fails.
/// How to run it: "Verifying against real Azure" in this project's README.md
/// </para>
/// </summary>
public class native_scheduled_cancellation_against_real_azure : IAsyncLifetime
{
    public const string ConnectionVariable = "WOLVERINE_ASB_REAL_CONNECTION";
    public const string TenantConnectionVariable = "WOLVERINE_ASB_REAL_TENANT_CONNECTION";
    public const string LeadVariable = "WOLVERINE_ASB_REAL_LEAD_SECONDS";

    public const string SkipReason =
        "Needs a real Azure Service Bus namespace: set " + ConnectionVariable +
        " to its connection string (Manage rights) to run it. The emulator delivers cancelled scheduled messages, " +
        "so only real Azure can prove that a cancel stops delivery";

    public const string TenantSkipReason =
        "Needs two real Azure Service Bus namespaces: set " + ConnectionVariable + " and " + TenantConnectionVariable +
        " (the tenant's own namespace) to run it";

    private const string QueueRoot = "wvnsc-";
    private const string Tenant = "tenant1";

    /// <summary>
    /// How late after its scheduled time a delivery may still come. Real Azure Service Bus delivers within a second or
    /// two; the rest is listener pickup and a slow machine
    /// </summary>
    private static readonly TimeSpan Lateness = 30.Seconds();

    /// <summary>
    /// How long to keep watching after the control message arrived (and after the scheduled time) before deciding the
    /// cancelled message was never delivered. It was due at the same instant, so it would have come with the control
    /// </summary>
    private static readonly TimeSpan Settle = 15.Seconds();

    /// <summary>
    /// The bound on everything that should take seconds: Azure handing back the sequence number, the row reaching
    /// wolverine_native_scheduled, the listing showing it
    /// </summary>
    private static readonly TimeSpan Quick = 30.Seconds();

    private readonly ITestOutputHelper _output;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly List<IHost> _hosts = [];
    private readonly string _prefix;
    private readonly string _queue;
    private readonly string _schema;
    private bool _ran;

    public native_scheduled_cancellation_against_real_azure(ITestOutputHelper output)
    {
        _output = output;

        var unique = Guid.NewGuid().ToString("N")[..8];
        _prefix = $"{QueueRoot}{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{unique[..6]}";
        _queue = $"{_prefix}-q";
        _schema = $"asbreal_{unique}";
    }

    public static bool RealAzureIsConfigured => Connection != null;
    public static bool TenantNamespaceIsConfigured => Connection != null && TenantConnection != null;

    private static string? Connection => variable(ConnectionVariable);
    private static string? TenantConnection => variable(TenantConnectionVariable);

    /// <summary>
    /// How far out the messages are scheduled: 60 seconds unless <see cref="LeadVariable"/> says otherwise (30 at the
    /// least, so the cancel always lands well before the time)
    /// </summary>
    private static TimeSpan Lead =>
        int.TryParse(variable(LeadVariable), out var seconds) ? Math.Max(seconds, 30).Seconds() : 60.Seconds();

    private static string? variable(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        // Nothing was created when the case skipped
        if (!_ran) return;

        foreach (var host in _hosts)
        {
            try
            {
                await host.StopAsync();
                host.Dispose();
            }
            catch (Exception e)
            {
                log($"Cleanup: stopping a host failed: {e.Message}");
            }
        }

        await deleteQueuesAsync(Connection!, "the namespace");
        if (TenantConnection != null) await deleteQueuesAsync(TenantConnection, "the tenant namespace");

        try
        {
            await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"drop schema if exists {_schema} cascade";
            await cmd.ExecuteNonQueryAsync();
            log($"Cleanup: dropped PostgreSQL schema {_schema}");
        }
        catch (Exception e)
        {
            log($"Cleanup: dropping PostgreSQL schema {_schema} failed: {e.Message}");
        }
    }

    [Fact]
    public async Task a_cancelled_message_is_never_delivered()
    {
        Assert.SkipUnless(RealAzureIsConfigured, SkipReason);
        await headerAsync("1. Cancel", "A message Azure Service Bus scheduled natively and Wolverine cancelled by id is never delivered");

        var host = await startNodeAsync("node");
        var due = DateTimeOffset.UtcNow.Add(Lead);

        var target = await scheduleAsync(host, "target", due);
        var control = await scheduleAsync(host, "control", due);
        var handles = await waitForHandlesAsync(host, target, control);

        await assertAzureHoldsAsync(Connection!, handles[target.Id]);

        var result = await host.MessageBus().CancelScheduledAsync(target.Id);
        log($"CancelScheduledAsync({target.Id}) answered {result}");
        result.Cancelled.ShouldBe(1);
        result.TooLate.ShouldBe(0);
        result.NotCancellable.ShouldBe(0);

        await assertAzureNoLongerHoldsAsync(Connection!, handles[target.Id]);

        await assertControlArrivesAndTargetsNeverDoAsync(due, control, target);
    }

    [Fact]
    public async Task a_rescheduled_message_is_delivered_once_at_the_new_time()
    {
        Assert.SkipUnless(RealAzureIsConfigured, SkipReason);
        await headerAsync("2. Reschedule", "A rescheduled message is delivered once, at its new time, and not at its original time");

        var host = await startNodeAsync("node");
        var original = DateTimeOffset.UtcNow.Add(Lead / 2);
        var moved = original.Add(Lead / 2);

        var target = await scheduleAsync(host, "target", original);
        var handles = await waitForHandlesAsync(host, target);
        await assertAzureHoldsAsync(Connection!, handles[target.Id]);

        var result = await host.MessageBus().RescheduleScheduledAsync(target.Id, moved);
        log($"RescheduleScheduledAsync({target.Id}, {stamp(moved)}) answered {result}");
        result.Rescheduled.ShouldBe(1);
        result.TooLate.ShouldBe(0);
        result.NotCancellable.ShouldBe(0);

        // Azure Service Bus can't move a scheduled message: Wolverine scheduled a copy at the new time, under a new
        // sequence number, and cancelled the original
        var scheduled = await scheduledInAzureAsync(Connection!, _queue);
        logAzure("the namespace", scheduled);
        scheduled.Select(x => x.SequenceNumber.ToString()).ShouldNotContain(handles[target.Id].Handle,
            "The original is still scheduled in Azure Service Bus after the reschedule");
        var copy = scheduled.ShouldHaveSingleItem();
        copy.ScheduledEnqueueTime.ShouldBe(moved, 2.Seconds());

        // Nothing at the original time
        await holdUntilAsync(original + Settle, "the original time has passed");
        deliveriesOf(target.Key).ShouldBeEmpty(
            $"The message was rescheduled from {stamp(original)} to {stamp(moved)}, but it was delivered at {describe(deliveriesOf(target.Key))}");
        log($"Nothing delivered at the original time {stamp(original)}");

        var delivered = await waitForDeliveryAsync(target.Key, moved + Lateness);
        delivered.ShouldNotBeNull($"The rescheduled message never arrived by {stamp(moved + Lateness)}");
        log($"Delivered at {stamp(delivered.ReceivedAt)}, {(delivered.ReceivedAt - moved).TotalSeconds:F1}s after its new time, as envelope {delivered.EnvelopeId}");

        delivered.ReceivedAt.ShouldBeGreaterThan(moved - 5.Seconds(), "It arrived well before its new time");
        delivered.EnvelopeId.ShouldBe(target.Id);

        await holdUntilAsync(delivered.ReceivedAt + Settle, "a second delivery would have shown up");
        deliveriesOf(target.Key).Count.ShouldBe(1,
            $"The rescheduled message was delivered more than once: {describe(deliveriesOf(target.Key))}");
        log("PASS: delivered exactly once, at the new time");
    }

    [Fact]
    public async Task cancelling_a_group_cancels_only_that_group()
    {
        Assert.SkipUnless(RealAzureIsConfigured, SkipReason);
        await headerAsync("3. Cancel by group", "Cancelling a GroupId cancels every message in it, and leaves another group's alone");

        var host = await startNodeAsync("node");
        var due = DateTimeOffset.UtcNow.Add(Lead);
        var group = $"booking/{_prefix}-a";
        var otherGroup = $"booking/{_prefix}-b";

        var targets = new[]
        {
            await scheduleAsync(host, "target-1", due, group),
            await scheduleAsync(host, "target-2", due, group),
            await scheduleAsync(host, "target-3", due, group)
        };
        var control = await scheduleAsync(host, "control", due, otherGroup);
        var handles = await waitForHandlesAsync(host, [..targets, control]);

        var result = await host.MessageBus().CancelScheduledGroupAsync(group);
        log($"CancelScheduledGroupAsync(\"{group}\") answered {result}");
        result.Cancelled.ShouldBe(3);
        result.TooLate.ShouldBe(0);
        result.NotCancellable.ShouldBe(0);

        var left = await scheduledInAzureAsync(Connection!, _queue);
        logAzure("the namespace", left);
        left.Select(x => x.SequenceNumber.ToString())
            .ShouldBe(new[] { handles[control.Id].Handle }, "Only the other group's message should still be scheduled");

        await assertControlArrivesAndTargetsNeverDoAsync(due, control, targets);
    }

    [Fact]
    public async Task another_node_cancels_it()
    {
        Assert.SkipUnless(RealAzureIsConfigured, SkipReason);
        await headerAsync("4. Second node", "Node A schedules, node B (sharing the message store and the namespace) cancels it");

        var nodeA = await startNodeAsync("node A");
        var nodeB = await startNodeAsync("node B");
        var due = DateTimeOffset.UtcNow.Add(Lead);

        var target = await scheduleAsync(nodeA, "target", due);
        var control = await scheduleAsync(nodeA, "control", due);
        var handles = await waitForHandlesAsync(nodeA, target, control);
        await assertAzureHoldsAsync(Connection!, handles[target.Id]);

        // Node B never saw it, so the sequence number it cancels by can only come from wolverine_native_scheduled
        ((WolverineRuntime)nodeB.GetRuntime()).NativeScheduled.TryFind(target.Id, out _).ShouldBeFalse();

        var result = await nodeB.MessageBus().CancelScheduledAsync(target.Id);
        log($"Node B: CancelScheduledAsync({target.Id}) answered {result}");
        result.Cancelled.ShouldBe(1);
        result.TooLate.ShouldBe(0);
        result.NotCancellable.ShouldBe(0);

        await assertAzureNoLongerHoldsAsync(Connection!, handles[target.Id]);

        await assertControlArrivesAndTargetsNeverDoAsync(due, control, target);
    }

    [Fact]
    public async Task the_same_service_cancels_it_after_a_restart()
    {
        Assert.SkipUnless(RealAzureIsConfigured, SkipReason);
        await headerAsync("5. After a restart",
            "Schedule, stop the host, start a new one, cancel: the handle comes from wolverine_native_scheduled");

        var before = await startNodeAsync("before the restart", listen: false);
        var due = DateTimeOffset.UtcNow.Add(Lead);

        var target = await scheduleAsync(before, "target", due);
        var control = await scheduleAsync(before, "control", due);
        var handles = await waitForHandlesAsync(before, target, control);
        await assertAzureHoldsAsync(Connection!, handles[target.Id]);

        await before.StopAsync();
        before.Dispose();
        _hosts.Remove(before);
        log("Stopped the host that scheduled the messages");

        var after = await startNodeAsync("after the restart");
        ((WolverineRuntime)after.GetRuntime()).NativeScheduled.TryFind(target.Id, out _).ShouldBeFalse();
        var kept = await waitForHandlesAsync(after, target);
        kept[target.Id].Handle.ShouldBe(handles[target.Id].Handle);

        var result = await after.MessageBus().CancelScheduledAsync(target.Id);
        log($"After the restart: CancelScheduledAsync({target.Id}) answered {result}");
        result.Cancelled.ShouldBe(1);
        result.TooLate.ShouldBe(0);
        result.NotCancellable.ShouldBe(0);

        await assertAzureNoLongerHoldsAsync(Connection!, handles[target.Id]);

        await assertControlArrivesAndTargetsNeverDoAsync(due, control, target);
    }

    [Fact]
    public async Task a_tenants_message_is_cancelled_in_the_tenants_namespace()
    {
        Assert.SkipUnless(TenantNamespaceIsConfigured, TenantSkipReason);
        await headerAsync("6. Tenant namespace",
            $"A message scheduled for a tenant added with AddTenantByConnectionString() is cancelled in the tenant's own namespace");

        var host = await startNodeAsync("node", withTenant: true);
        var due = DateTimeOffset.UtcNow.Add(Lead);

        var target = await scheduleAsync(host, "target", due, tenantId: Tenant);
        var control = await scheduleAsync(host, "control", due, tenantId: Tenant);
        var handles = await waitForHandlesAsync(host, target, control);
        handles[target.Id].TenantId.ShouldBe(Tenant);

        // Scheduled in the tenant's namespace, not in the main one
        await assertAzureHoldsAsync(TenantConnection!, handles[target.Id], "the tenant namespace");
        var main = await scheduledInAzureAsync(Connection!, _queue);
        logAzure("the main namespace", main);
        main.ShouldBeEmpty("The tenant's messages were scheduled in the main namespace");

        var result = await target.Message.CancelAsync();
        log($"IScheduledMessage.CancelAsync() for {target.Id} answered {result}");
        result.Cancelled.ShouldBe(1);
        result.TooLate.ShouldBe(0);
        result.NotCancellable.ShouldBe(0);

        await assertAzureNoLongerHoldsAsync(TenantConnection!, handles[target.Id], "the tenant namespace");

        await assertControlArrivesAndTargetsNeverDoAsync(due, control, target);
    }

    [Fact]
    public async Task the_listing_shows_natively_scheduled_messages_until_they_are_cancelled()
    {
        Assert.SkipUnless(RealAzureIsConfigured, SkipReason);
        await headerAsync("7. Listing",
            "QueryScheduledAsync lists natively scheduled messages as Source = Native, IsCancellable = true, and not after the cancel");

        var host = await startNodeAsync("node", listen: false);
        var due = DateTimeOffset.UtcNow.Add(Lead);
        var group = $"booking/{_prefix}-listed";

        var first = await scheduleAsync(host, "listed-1", due, group);
        var second = await scheduleAsync(host, "listed-2", due, group);
        var bus = host.MessageBus();
        var query = new ScheduledMessageQuery { GroupId = group };

        // Cancellable once Azure Service Bus has handed back the sequence numbers
        ScheduledMessageResults listed = null!;
        var deadline = DateTimeOffset.UtcNow.Add(Quick);
        while (DateTimeOffset.UtcNow < deadline)
        {
            listed = await bus.QueryScheduledAsync(query);
            if (listed.Messages.Count == 2 && listed.Messages.All(x => x.IsCancellable)) break;
            await Task.Delay(250);
        }

        foreach (var row in listed.Messages)
        {
            log($"Listed {row.Id}: Source = {row.Source}, IsCancellable = {row.IsCancellable}, ScheduledTime = {stamp(row.ScheduledTime)}, Destination = {row.Destination}, GroupId = {row.GroupId}");
        }

        log($"CountsBySource: {string.Join(", ", listed.CountsBySource.Select(x => $"{x.Key} = {x.Value}"))}");

        listed.Messages.Select(x => x.Id).OrderBy(x => x).ShouldBe(new[] { first.Id, second.Id }.OrderBy(x => x));
        foreach (var row in listed.Messages)
        {
            row.Source.ShouldBe(ScheduledMessageSource.Native);
            row.IsCancellable.ShouldBeTrue();
            row.ScheduledTime!.Value.ShouldBe(due, 1.Seconds());
            row.Destination.ShouldNotBeNull().ShouldContain(_queue);
        }

        listed.CountsBySource.GetValueOrDefault(ScheduledMessageSource.Native).ShouldBe(2);

        var result = await bus.CancelScheduledGroupAsync(group);
        log($"CancelScheduledGroupAsync(\"{group}\") answered {result}");
        result.Cancelled.ShouldBe(2);

        var after = await bus.QueryScheduledAsync(query);
        log($"After the cancel the listing has {after.Messages.Count} row(s), TotalCount = {after.TotalCount}");
        after.Messages.ShouldBeEmpty();
        after.TotalCount.ShouldBe(0);

        (await scheduledInAzureAsync(Connection!, _queue)).ShouldBeEmpty();
        log("PASS: listed as Native and cancellable before the cancel, gone after it");
    }

    private sealed record ScheduledPing(string Key, IScheduledMessage Message, DateTimeOffset Due)
    {
        public Guid Id => Message.EnvelopeIds.Single();
    }

    private async Task headerAsync(string name, string proves)
    {
        _ran = true;
        log($"=== {name}: {proves}");
        log($"Queue {_queue}, PostgreSQL schema {_schema}, lead {Lead.TotalSeconds:F0}s, lateness allowed {Lateness.TotalSeconds:F0}s, settle {Settle.TotalSeconds:F0}s");
        await sweepStaleQueuesAsync();
    }

    private async Task<IHost> startNodeAsync(string label, bool listen = true, bool withTenant = false)
    {
        var host = await Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.ServiceName = "asbrealcancel";
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, _schema);

            var asb = opts.UseAzureServiceBus(Connection!)
                .AutoProvision()

                // Only the case's own queue: no response, retry or control queues in somebody's namespace, and if one
                // does get made it carries the prefix the cleanup deletes by
                .SystemQueuesAreEnabled(false)
                .SystemQueuePrefix(_prefix)
                .EnableNativeScheduledCancellation();

            if (withTenant) asb.AddTenantByConnectionString(Tenant, TenantConnection!);

            opts.PublishMessage<RealAzureScheduledPing>().ToAzureServiceBusQueue(_queue);

            // With a tenant, listening also provisions the queue in the tenant's namespace and listens there
            if (listen) opts.ListenToAzureServiceBusQueue(_queue);

            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(RealAzureScheduledPingHandler));
            opts.Policies.DisableConventionalLocalRouting();
        }).StartAsync();

        _hosts.Add(host);
        log($"Started {label} (node {host.GetRuntime().Options.UniqueNodeId}){(listen ? ", listening to the queue" : ", not listening")}{(withTenant ? $", with tenant '{Tenant}' in its own namespace" : "")}");
        return host;
    }

    private async Task<ScheduledPing> scheduleAsync(IHost host, string name, DateTimeOffset due, string? groupId = null,
        string? tenantId = null)
    {
        var key = $"{_prefix}/{name}";
        var options = new DeliveryOptions { GroupId = groupId, TenantId = tenantId };
        var scheduled = await host.MessageBus().ScheduleWithCancellationAsync(new RealAzureScheduledPing(key), due, options);

        var result = new ScheduledPing(key, scheduled, due);
        log($"Scheduled '{name}' as envelope {result.Id} for {stamp(due)} ({(due - DateTimeOffset.UtcNow).TotalSeconds:F0}s out){(groupId == null ? "" : $", GroupId {groupId}")}{(tenantId == null ? "" : $", tenant {tenantId}")}");
        return result;
    }

    /// <summary>
    /// Wait until every message has its sequence number from Azure Service Bus kept in wolverine_native_scheduled
    /// </summary>
    private async Task<Dictionary<Guid, (string Handle, string? TenantId)>> waitForHandlesAsync(IHost host,
        params ScheduledPing[] messages)
    {
        var store = host.GetRuntime().Storage.NativeScheduledMessages;
        store.Enabled.ShouldBeTrue("The PostgreSQL message store should keep the sequence numbers in wolverine_native_scheduled");

        var ids = messages.Select(x => x.Id).ToArray();
        var deadline = DateTimeOffset.UtcNow.Add(Quick);
        IReadOnlyList<NativeScheduledMessage> found = [];
        while (DateTimeOffset.UtcNow < deadline)
        {
            found = await store.FindNativeScheduledAsync(new ScheduledMessageQuery { MessageIds = ids },
                CancellationToken.None);
            if (found.Count == ids.Length && found.All(x => x.NativeHandle != null)) break;

            await Task.Delay(250);
        }

        found.Count(x => x.NativeHandle != null).ShouldBe(ids.Length,
            $"Not every sequence number reached wolverine_native_scheduled within {Quick.TotalSeconds:F0}s");

        var handles = found.ToDictionary(x => x.EnvelopeId, x => (x.NativeHandle!.ToString()!, x.TenantId));
        foreach (var message in messages)
        {
            log($"wolverine_native_scheduled: '{message.Key[(_prefix.Length + 1)..]}' ({message.Id}) has sequence number {handles[message.Id].Item1}");
        }

        return handles;
    }

    private async Task assertAzureHoldsAsync(string connection, (string Handle, string? TenantId) handle,
        string where = "the namespace")
    {
        var scheduled = await scheduledInAzureAsync(connection, _queue);
        logAzure(where, scheduled);
        scheduled.Select(x => x.SequenceNumber.ToString()).ShouldContain(handle.Handle,
            $"Azure Service Bus does not hold sequence number {handle.Handle} as a scheduled message in {where}");
    }

    private async Task assertAzureNoLongerHoldsAsync(string connection, (string Handle, string? TenantId) handle,
        string where = "the namespace")
    {
        var scheduled = await scheduledInAzureAsync(connection, _queue);
        logAzure(where, scheduled);
        scheduled.Select(x => x.SequenceNumber.ToString()).ShouldNotContain(handle.Handle,
            $"Sequence number {handle.Handle} is still scheduled in {where} after the cancel");
    }

    /// <summary>
    /// The control was scheduled for the same time as the cancelled messages and never cancelled. It has to arrive,
    /// and when it has, and the time is past, the cancelled ones must not have
    /// </summary>
    private async Task assertControlArrivesAndTargetsNeverDoAsync(DateTimeOffset due, ScheduledPing control,
        params ScheduledPing[] cancelled)
    {
        log($"Watching the queue: control due at {stamp(due)}, cancelled: {string.Join(", ", cancelled.Select(x => x.Id))}");

        var arrived = await waitForDeliveryAsync(control.Key, due + Lateness);
        arrived.ShouldNotBeNull(
            $"The control message, due at {stamp(due)} and never cancelled, had not arrived by {stamp(due + Lateness)}. Without it this run proves nothing about the cancelled one(s): is the listener working?");
        log($"Control delivered at {stamp(arrived.ReceivedAt)}, {(arrived.ReceivedAt - due).TotalSeconds:F1}s after its time, as envelope {arrived.EnvelopeId}{(arrived.TenantId == null ? "" : $", tenant {arrived.TenantId}")}");

        var watchUntil = (arrived.ReceivedAt > due ? arrived.ReceivedAt : due) + Settle;
        await holdUntilAsync(watchUntil, "anything due with the control would have arrived");

        foreach (var message in cancelled)
        {
            deliveriesOf(message.Key).ShouldBeEmpty(
                $"{message.Id} was cancelled, but it was delivered at {describe(deliveriesOf(message.Key))}");
        }

        deliveriesOf(control.Key).Count.ShouldBe(1);
        log($"PASS: the cancelled message(s) were never delivered; watched until {stamp(watchUntil)}, {(watchUntil - due).TotalSeconds:F0}s past their time");
    }

    private async Task<RealAzureDelivery?> waitForDeliveryAsync(string key, DateTimeOffset deadline)
    {
        while (DateTimeOffset.UtcNow < deadline)
        {
            var delivered = deliveriesOf(key).FirstOrDefault();
            if (delivered != null) return delivered;

            await Task.Delay(250);
        }

        return deliveriesOf(key).FirstOrDefault();
    }

    private async Task holdUntilAsync(DateTimeOffset until, string why)
    {
        var wait = until - DateTimeOffset.UtcNow;
        if (wait <= TimeSpan.Zero) return;

        log($"Waiting {wait.TotalSeconds:F0}s, until {stamp(until)}, so {why}");
        await Task.Delay(wait);
    }

    private static IReadOnlyList<RealAzureDelivery> deliveriesOf(string key)
    {
        return RealAzureScheduledPingHandler.Deliveries.Where(x => x.Key == key).ToList();
    }

    private static string describe(IReadOnlyList<RealAzureDelivery> deliveries)
    {
        return string.Join(", ", deliveries.Select(x => $"{stamp(x.ReceivedAt)} (envelope {x.EnvelopeId})"));
    }

    private static async Task<IReadOnlyList<ServiceBusReceivedMessage>> scheduledInAzureAsync(string connection,
        string queue)
    {
        await using var client = new ServiceBusClient(connection);
        await using var receiver = client.CreateReceiver(queue);
        var peeked = await receiver.PeekMessagesAsync(100);
        return peeked.Where(x => x.State == ServiceBusMessageState.Scheduled).ToList();
    }

    private void logAzure(string where, IReadOnlyList<ServiceBusReceivedMessage> scheduled)
    {
        var described = scheduled.Count == 0
            ? "nothing"
            : string.Join(", ", scheduled.Select(x => $"#{x.SequenceNumber} for {stamp(x.ScheduledEnqueueTime)}"));
        log($"Azure Service Bus holds as scheduled in {where}: {described}");
    }

    private async Task deleteQueuesAsync(string connection, string where)
    {
        try
        {
            var admin = new ServiceBusAdministrationClient(connection);
            await foreach (var queue in admin.GetQueuesAsync())
            {
                if (!queue.Name.StartsWith(_prefix, StringComparison.OrdinalIgnoreCase)) continue;

                await admin.DeleteQueueAsync(queue.Name);
                log($"Cleanup: deleted queue {queue.Name} in {where}");
            }
        }
        catch (Exception e)
        {
            log($"Cleanup: deleting the {_prefix}* queues in {where} failed: {e.Message}");
        }
    }

    /// <summary>
    /// Queues an earlier run left behind when its process was killed before it could clean up. Only queues named by
    /// this class, and only when they are more than two hours old
    /// </summary>
    private async Task sweepStaleQueuesAsync()
    {
        foreach (var connection in new[] { Connection, TenantConnection }.Where(x => x != null))
        {
            try
            {
                var admin = new ServiceBusAdministrationClient(connection);
                var stale = new List<string>();
                await foreach (var queue in admin.GetQueuesAsync())
                {
                    if (isStale(queue.Name)) stale.Add(queue.Name);
                }

                foreach (var name in stale)
                {
                    await admin.DeleteQueueAsync(name);
                    log($"Deleted queue {name}, left behind by an earlier run");
                }
            }
            catch (Exception e)
            {
                log($"Sweeping queues left behind by earlier runs failed: {e.Message}");
            }
        }
    }

    private static bool isStale(string queueName)
    {
        if (!queueName.StartsWith(QueueRoot, StringComparison.OrdinalIgnoreCase)) return false;

        var stamp = queueName.Substring(QueueRoot.Length).Split('-')[0];
        return DateTimeOffset.TryParseExact(stamp, "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
                   DateTimeStyles.AssumeUniversal, out var created) &&
               created < DateTimeOffset.UtcNow.AddHours(-2);
    }

    private static string stamp(DateTimeOffset? time)
    {
        return time?.ToUniversalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + "Z";
    }

    private void log(string message)
    {
        _output.WriteLine($"[{stamp(DateTimeOffset.UtcNow)} +{_clock.Elapsed.TotalSeconds,6:F1}s] {message}");
    }
}

public record RealAzureScheduledPing(string Key);

public record RealAzureDelivery(string Key, Guid EnvelopeId, string? TenantId, DateTimeOffset ReceivedAt);

public static class RealAzureScheduledPingHandler
{
    public static readonly ConcurrentQueue<RealAzureDelivery> Deliveries = new();

    public static void Handle(RealAzureScheduledPing ping, Envelope envelope)
    {
        Deliveries.Enqueue(new RealAzureDelivery(ping.Key, envelope.Id, envelope.TenantId, DateTimeOffset.UtcNow));
    }
}
