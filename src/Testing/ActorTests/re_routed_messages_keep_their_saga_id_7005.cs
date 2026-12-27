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

// GH-7005. A message for an actor with no actor id member of its own is placed by the saga id it is sent with. When it
// arrives on a listener outside the actor topology it is re-routed to the actor's own slot, as a message for it sent
// inside the application is
public abstract class re_routed_messages_keep_their_saga_id_7005<TBackend> : IAsyncLifetime
    where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();

    private static readonly string Schema = Backend.SchemaFor("actors_7005");

    private IHost _host = null!;
    private IHost _otherService = null!;

    public async ValueTask InitializeAsync()
    {
        PagerActor.Reset();
        var port = PortFinder.GetAvailablePort();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<PagerActor>();

                Backend.PersistMessages(opts, Schema);
                opts.AddSagaType<PagerActor>();

                opts.UseActors(actors => actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "pagers", 4)));

                opts.ListenAtPort(port);
            }).StartAsync();

        await _host.ResetResourceState();

        // It knows nothing of the actor, so it sends the message with a saga id and no group id
        _otherService = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.PublishMessage<PagePager>().ToPort(port);
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _otherService.StopAsync();
        _otherService.Dispose();
        await _host.StopAsync();
        _host.Dispose();
    }

    private Task<ITrackedSession> sendInsideAsync(object message, Guid id)
    {
        return _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .ExecuteAndWaitAsync(c => c.SendAsync(message, new DeliveryOptions { SagaId = id.ToString() }).AsTask());
    }

    // A tracked session cannot follow this one: the re-routed message has an id of its own
    private async Task sendFromTheOtherServiceAsync(PagePager message, Guid id)
    {
        await _otherService.MessageBus().SendAsync(message, new DeliveryOptions { SagaId = id.ToString() });
        await Poll.UntilAsync(() => PagerActor.Pages.TryGetValue(id, out var pages) && pages.Any(x => x.Text == message.Text),
            30.Seconds());
    }

    [Fact]
    public async Task a_re_routed_message_with_no_id_member_reaches_the_actor_it_is_for()
    {
        var id = Guid.NewGuid();
        await _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .ExecuteAndWaitAsync(c => c.SendAsync(new OpenPager(id)).AsTask());

        await sendInsideAsync(new PagePager("inside"), id);
        await sendFromTheOtherServiceAsync(new PagePager("outside"), id);

        var pages = PagerActor.Pages[id].ToArray();
        pages.Length.ShouldBe(2);

        var inside = pages.Single(x => x.Text == "inside");
        var outside = pages.Single(x => x.Text == "outside");

        // Without the saga id the re-route found no actor id, so the message went to an arbitrary slot with no actor
        // identity and was handled by another copy of the actor
        inside.ActorId.ShouldNotBeNull();
        outside.ActorId.ShouldBe(inside.ActorId);
        outside.GroupId.ShouldBe(inside.GroupId);
        outside.Copy.ShouldBe(inside.Copy);
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("pager")]
public class PagerActor : Actor
{
    // Every page, with the copy of the actor that handled it
    public static readonly ConcurrentDictionary<Guid, ConcurrentQueue<Page>> Pages = new();

    public static void Reset() => Pages.Clear();

    public Guid Id { get; set; }

    public static PagerActor Start(OpenPager command) => new() { Id = command.Id };

    public void Handle(PagePager command, Envelope envelope)
    {
        Pages.GetOrAdd(Id, _ => new ConcurrentQueue<Page>()).Enqueue(new Page(command.Text,
            RuntimeHelpers.GetHashCode(this), envelope.ActorId, envelope.GroupId));
    }
}

public record Page(string Text, int Copy, string? ActorId, string? GroupId);

public record OpenPager(Guid Id);

// No actor id member, so the actor is found by the saga id the message is sent with
public record PagePager(string Text);

// The backends this specification runs on
public class re_routed_messages_keep_their_saga_id_7005_on_postgresql
    : re_routed_messages_keep_their_saga_id_7005<PostgresqlActors>;

public class re_routed_messages_keep_their_saga_id_7005_on_sqlserver
    : re_routed_messages_keep_their_saga_id_7005<SqlServerActors>;
