using System.Collections.Concurrent;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Tracking;

namespace PolecatTests.Actors;

// GH-7097. ReloadOnEveryMessage rebuilds an event-sourced actor from its events, not from the inline snapshot: the
// snapshot can hold a member a handler set without an event, which is the mistake the switch is there to catch
public class polecat_reload_rebuilds_from_the_events_7097 : IAsyncLifetime
{
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType<PolecatPosterActor>();
                PolecatActorHost.Configure(opts, "polecat_7097", "posters", 2,
                    actors => actors.ReloadOnEveryMessage = true);
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private Task<ITrackedSession> sendAsync(object message) => _host.TrackActivity().IncludeExternalTransports()
        .Timeout(30.Seconds()).SendMessageAndWaitAsync(message);

    [Fact]
    public async Task a_member_set_without_an_event_is_lost_by_the_next_message()
    {
        var id = Guid.NewGuid();
        await sendAsync(new PrintPolecatPoster(id, "Hamlet"));
        await sendAsync(new ScribblePolecatPoster(id, "sold out"));
        await sendAsync(new ReadPolecatPoster(id));
        await sendAsync(new ReadPolecatPoster(id));

        // The title came from an event, and the scribble did not
        PolecatPosterActor.Read[id].ShouldBe(["Hamlet, ", "Hamlet, "]);
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("polecat-poster")]
public class PolecatPosterActor : EventSourcedActor
{
    public static readonly ConcurrentDictionary<Guid, ConcurrentQueue<string>> Read = new();

    public Guid Id { get; set; }
    public string Title { get; set; } = "";

    // A mistake on purpose: set by a handler, not by an Apply method
    public string Scribble { get; set; } = "";

    public static PolecatPosterPrinted Start(PrintPolecatPoster command) => new(command.Id, command.Title);

    public PolecatPosterScribbled Handle(ScribblePolecatPoster command)
    {
        Scribble = command.Text;
        return new PolecatPosterScribbled(command.Text);
    }

    public PolecatPosterRead Handle(ReadPolecatPoster command)
    {
        Read.GetOrAdd(command.Id, _ => new ConcurrentQueue<string>()).Enqueue($"{Title}, {Scribble}");
        return new PolecatPosterRead();
    }

    public void Apply(PolecatPosterPrinted e)
    {
        Id = e.Id;
        Title = e.Title;
    }

    // The mistake: the handler kept the text, and this does not
    public void Apply(PolecatPosterScribbled e)
    {
    }

    public void Apply(PolecatPosterRead e)
    {
    }
}

public record PrintPolecatPoster(Guid Id, string Title);

public record ScribblePolecatPoster(Guid Id, string Text);

public record ReadPolecatPoster(Guid Id);

public record PolecatPosterPrinted(Guid Id, string Title);

public record PolecatPosterScribbled(string Text);

public record PolecatPosterRead;
