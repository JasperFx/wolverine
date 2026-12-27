using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Configuration;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports.Tcp;
using Wolverine.Util;

using ActorTests.Backends;

namespace ActorTests;

// GH-7006. A listener whose endpoint has a TenantId tags every message it receives with that tenant. A message for an
// actor that arrives on such a listener outside the actor topology is re-routed with the listener's tenant, so it
// reaches the tenant's actor, in the same slot, as a message for it sent inside the application
public abstract class re_routed_messages_take_their_listeners_tenant_7006<TBackend> : IAsyncLifetime
    where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();

    private static readonly string Schema = Backend.SchemaFor("actors_7006");

    private IHost _host = null!;
    private IHost _otherService = null!;

    public async ValueTask InitializeAsync()
    {
        LedgerActor.Reset();
        var port = PortFinder.GetAvailablePort();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<LedgerActor>();

                Backend.PersistMessages(opts, Schema);
                opts.AddSagaType<LedgerActor>();

                opts.UseActors(actors => actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "ledgers", 4)));

                opts.ListenAtPort(port);

                // Every message this listener receives belongs to acme
                opts.Policies.Add(new ListenerTenantPolicy(port, "acme"));
            }).StartAsync();

        await _host.ResetResourceState();

        // It knows nothing of tenants or actors, so it sends the message with neither a tenant nor a group id
        _otherService = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.PublishMessage<PostToLedger>().ToPort(port);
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
    private async Task sendFromTheOtherServiceAsync(PostToLedger message)
    {
        await _otherService.MessageBus().SendAsync(message);
        await Poll.UntilAsync(() => LedgerActor.Postings.TryGetValue(message.Id, out var postings) && !postings.IsEmpty,
            30.Seconds());
    }

    [Fact]
    public async Task a_re_routed_message_reaches_the_actor_of_the_listeners_tenant()
    {
        var id = Guid.NewGuid();
        await sendInsideAsync(new OpenLedger(id));
        await sendFromTheOtherServiceAsync(new PostToLedger(id, 5));
        await sendInsideAsync(new PostToLedger(id, 7));

        var postings = LedgerActor.Postings[id].ToArray();
        postings.Length.ShouldBe(2);

        foreach (var posting in postings)
        {
            posting.TenantId.ShouldBe("acme");
            posting.ActorId.ShouldBe($"actor://ledger/acme/{id}");
            posting.GroupId.ShouldBe($"actor://ledger/acme/{id}");
        }

        postings.Select(x => x.Copy).Distinct().Count().ShouldBe(1);
        LedgerActor.Balances[id].ShouldBe(12);
    }
}

public class ListenerTenantPolicy(int port, string tenantId) : IEndpointPolicy
{
    public void Apply(Endpoint endpoint, IWolverineRuntime runtime)
    {
        if (endpoint is TcpEndpoint && endpoint.Uri.Port == port) endpoint.TenantId = tenantId;
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("ledger")]
public class LedgerActor : Actor
{
    // Every posting, with the copy of the actor that handled it
    public static readonly ConcurrentDictionary<Guid, ConcurrentQueue<Posting>> Postings = new();
    public static readonly ConcurrentDictionary<Guid, int> Balances = new();

    public static void Reset()
    {
        Postings.Clear();
        Balances.Clear();
    }

    public Guid Id { get; set; }

    public int Balance { get; set; }

    public static LedgerActor Start(OpenLedger command) => new() { Id = command.Id };

    public void Handle(PostToLedger command, Envelope envelope)
    {
        Postings.GetOrAdd(Id, _ => new ConcurrentQueue<Posting>()).Enqueue(new Posting(RuntimeHelpers.GetHashCode(this),
            envelope.TenantId, envelope.ActorId, envelope.GroupId));

        Balance += command.Amount;
        Balances[Id] = Balance;
    }
}

public record Posting(int Copy, string? TenantId, string? ActorId, string? GroupId);

public record OpenLedger(Guid Id);

public record PostToLedger(Guid Id, int Amount);

// The backends this specification runs on
public class re_routed_messages_take_their_listeners_tenant_7006_on_postgresql
    : re_routed_messages_take_their_listeners_tenant_7006<PostgresqlActors>;

public class re_routed_messages_take_their_listeners_tenant_7006_on_sqlserver
    : re_routed_messages_take_their_listeners_tenant_7006<SqlServerActors>;
