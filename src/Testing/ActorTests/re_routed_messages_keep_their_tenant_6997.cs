using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.RDBMS;
using Wolverine.Tracking;
using Wolverine.Transports.Tcp;
using Wolverine.Util;

using ActorTests.Backends;

namespace ActorTests;

// GH-6997. A tenant's message for an actor that arrives on a listener outside the actor topology is re-routed to the
// same actor, in the same slot, as a message for it sent inside the application
public abstract class re_routed_messages_keep_their_tenant_6997<TBackend> : IAsyncLifetime
    where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();

    private static readonly string Schema = Backend.SchemaFor("actors_6997");

    private IHost _host = null!;
    private IHost _otherService = null!;

    public async ValueTask InitializeAsync()
    {
        WalletActor.Reset();
        var port = PortFinder.GetAvailablePort();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<WalletActor>();

                Backend.PersistMessages(opts, Schema);
                opts.AddSagaType<WalletActor>();

                opts.UseActors(actors => actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "wallets", 4)));

                opts.ListenAtPort(port);
            }).StartAsync();

        await _host.ResetResourceState();

        // It knows nothing of the actor, so it sends the message with a tenant and no group id
        _otherService = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.PublishMessage<TopUpWallet>().ToPort(port);
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _otherService.StopAsync();
        _otherService.Dispose();
        await _host.StopAsync();
        _host.Dispose();
    }

    private Task<ITrackedSession> sendInsideAsync(object message)
    {
        return _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .ExecuteAndWaitAsync(c => c.SendAsync(message, new DeliveryOptions { TenantId = "acme" }).AsTask());
    }

    // A tracked session cannot follow this one: the re-routed message has an id of its own
    private async Task sendFromTheOtherServiceAsync(TopUpWallet message)
    {
        await _otherService.MessageBus().SendAsync(message, new DeliveryOptions { TenantId = "acme" });
        await Poll.UntilAsync(() => WalletActor.TopUps.TryGetValue(message.Id, out var topUps) && !topUps.IsEmpty,
            30.Seconds());
    }

    [Fact]
    public async Task a_re_routed_message_carries_the_actors_identity_with_its_tenant()
    {
        var id = Guid.NewGuid();
        await sendInsideAsync(new OpenWallet(id));
        await sendFromTheOtherServiceAsync(new TopUpWallet(id, 5));

        var topUp = WalletActor.TopUps[id].ShouldHaveSingleItem();
        topUp.TenantId.ShouldBe("acme");
        topUp.ActorId.ShouldBe($"actor://wallet/acme/{id}");
        topUp.GroupId.ShouldBe($"actor://wallet/acme/{id}");
    }

    [Fact]
    public async Task messages_from_outside_and_inside_reach_the_same_copy_of_the_actor()
    {
        var id = Guid.NewGuid();
        await sendInsideAsync(new OpenWallet(id));
        await sendFromTheOtherServiceAsync(new TopUpWallet(id, 5));
        await sendInsideAsync(new TopUpWallet(id, 7));

        // With two identities there were two copies, and the last message failed on the one left a version behind
        WalletActor.TopUps[id].Count.ShouldBe(2);
        WalletActor.TopUps[id].Select(x => x.Copy).Distinct().Count().ShouldBe(1);
        WalletActor.Balances[id].ShouldBe(12);
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("wallet")]
public class WalletActor : Actor
{
    // Every attempt to top a wallet up, failed ones included, with the copy of the actor that ran it
    public static readonly ConcurrentDictionary<Guid, ConcurrentQueue<TopUp>> TopUps = new();
    public static readonly ConcurrentDictionary<Guid, int> Balances = new();

    public static void Reset()
    {
        TopUps.Clear();
        Balances.Clear();
    }

    public Guid Id { get; set; }

    public int Balance { get; set; }

    public static WalletActor Start(OpenWallet command) => new() { Id = command.Id };

    public void Handle(TopUpWallet command, Envelope envelope)
    {
        TopUps.GetOrAdd(Id, _ => new ConcurrentQueue<TopUp>()).Enqueue(new TopUp(RuntimeHelpers.GetHashCode(this),
            envelope.TenantId, envelope.ActorId, envelope.GroupId));

        Balance += command.Amount;
        Balances[Id] = Balance;
    }
}

public record TopUp(int Copy, string? TenantId, string? ActorId, string? GroupId);

public record OpenWallet(Guid Id);

public record TopUpWallet(Guid Id, int Amount);

// The backends this specification runs on
public class re_routed_messages_keep_their_tenant_6997_on_postgresql
    : re_routed_messages_keep_their_tenant_6997<PostgresqlActors>;

public class re_routed_messages_keep_their_tenant_6997_on_sqlserver
    : re_routed_messages_keep_their_tenant_6997<SqlServerActors>;
