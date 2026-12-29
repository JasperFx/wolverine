using ActorTests.Backends;
using IntegrationTests;
using JasperFx;
using JasperFx.Core;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Marten;

namespace ActorTests.Marten;

// GH-7088. Reply tokens (reply_tokens_7088.cs) for an actor kept as a Marten document and for an event-sourced actor
public abstract class marten_reply_tokens_7088<TBackend> : IAsyncLifetime where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();
    private static readonly string Schema = Backend.SchemaFor("marten_actors_7088");

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<MartenVisitorBook>()
                    .IncludeType<EventSourcedVisitorBook>()
                    .IncludeType(typeof(ReplyDoor));

                opts.Services.AddMarten(m =>
                {
                    m.DisableNpgsqlLogging = true;
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = Schema;
                }).IntegrateWithWolverine(x => x.TransportSchemaName = $"{Schema}_queues");

                opts.UseActors(actors => actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "books", 2)));

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private async Task<T> storedAsync<T>(Guid id) where T : class
    {
        await using var session = _host.Services.GetRequiredService<IDocumentStore>().QuerySession();
        return (await session.LoadAsync<T>(id, TestContext.Current.CancellationToken)).ShouldNotBeNull();
    }

    [Fact]
    public Task a_document_actors_request_is_answered_once_with_its_token()
    {
        var id = Guid.NewGuid();
        return ReplyTokenChecks.AssertAsync(_host, "marten-visitor-book", id, new OpenMartenVisitorBook(id),
            new AskMartenWhoIsThere(id), (name, fails) => new MartenVisitorAnswered(name, fails),
            async () => (await storedAsync<MartenVisitorBook>(id)).Answers.ToArray());
    }

    [Fact]
    public Task an_event_sourced_actors_request_is_answered_once_with_its_token()
    {
        var id = Guid.NewGuid();
        return ReplyTokenChecks.AssertAsync(_host, "event-sourced-visitor-book", id, new OpenEventSourcedVisitorBook(id),
            new AskEventSourcedWhoIsThere(id), (name, fails) => new EventSourcedVisitorAnswered(name, fails),
            async () => (await storedAsync<EventSourcedVisitorBook>(id)).Answers.ToArray());
    }
}

public record OpenMartenVisitorBook(Guid Id);

public record AskMartenWhoIsThere(Guid Id);

public record MartenVisitorAnswered(string Name, bool Fails);

[WolverineIgnore]
[Actor("marten-visitor-book")]
public class MartenVisitorBook : Actor, IRevisioned
{
    public Guid Id { get; set; }
    public List<string> Answers { get; set; } = [];

    public static MartenVisitorBook Start(OpenMartenVisitorBook command) => new() { Id = command.Id };

    public void Handle(AskMartenWhoIsThere command) =>
        Request<KnockOnTheDoor, MartenVisitorAnswered>(token => new KnockOnTheDoor(Id, token), 1.Hours());

    public void Handle(MartenVisitorAnswered answer)
    {
        Answers.Add(answer.Name);
        if (answer.Fails) throw new InvalidOperationException("Nobody there");
    }
}

public record OpenEventSourcedVisitorBook(Guid Id);

public record AskEventSourcedWhoIsThere(Guid Id);

public record EventSourcedVisitorAnswered(string Name, bool Fails);

public record VisitorBookOpened(Guid Id);

public record VisitorAsked;

public record VisitorWrittenDown(string Name);

[WolverineIgnore]
[Actor("event-sourced-visitor-book")]
public class EventSourcedVisitorBook : EventSourcedActor
{
    public Guid Id { get; set; }
    public List<string> Answers { get; set; } = [];

    public static VisitorBookOpened Start(OpenEventSourcedVisitorBook command) => new(command.Id);

    public VisitorAsked Handle(AskEventSourcedWhoIsThere command)
    {
        Request<KnockOnTheDoor, EventSourcedVisitorAnswered>(token => new KnockOnTheDoor(Id, token), 1.Hours());
        return new VisitorAsked();
    }

    public VisitorWrittenDown Handle(EventSourcedVisitorAnswered answer) =>
        answer.Fails ? throw new InvalidOperationException("Nobody there") : new VisitorWrittenDown(answer.Name);

    public void Apply(VisitorBookOpened e) => Id = e.Id;

    public void Apply(VisitorWrittenDown e) => Answers.Add(e.Name);
}

// The backends these tests run on
public class marten_reply_tokens_7088_on_postgresql : marten_reply_tokens_7088<PostgresqlActors>;
