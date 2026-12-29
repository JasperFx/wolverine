using System.Collections.Concurrent;
using Fisher;
using JasperFx;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Tracking;

namespace FisherTests.Actors;

// GH-7088. An actor's request answered with its reply token, for an actor kept as a Fisher document: the use of the
// token is saved in the Fisher session that saves the actor. The behaviour is specified in ActorTests
// (Specs/answering_a_request_from_outside.cs)
public class fisher_reply_tokens_7088 : IAsyncLifetime
{
    private const string Schema = "fisher_replies_7088";

    private IHost _host = null!;
    private FisherTestDatabase? _database;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<FisherVisitorBook>()
                    .IncludeType(typeof(FisherDoor));
                _database = FisherActorHost.Configure(opts, Schema, "books", 1);
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        _database?.Dispose();
    }

    private async Task<List<string>> answersAsync(Guid id)
    {
        await using var session = _host.Services.GetRequiredService<IDocumentStore>().QuerySession();
        var book = await session.LoadAsync<FisherVisitorBook>(id, TestContext.Current.CancellationToken);
        return book.ShouldNotBeNull().Answers;
    }

    [Fact]
    public async Task a_request_is_answered_once_with_its_token()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var registry = _host.Services.GetRequiredService<IActorRegistry>();
        var id = Guid.NewGuid();
        var actor = new Uri($"actor://fisher-visitor-book/{id}");

        await _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new OpenFisherVisitorBook(id));
        var token = FisherDoor.Tokens[id];
        (await registry.RemindersAsync(actor, cancellation)).ShouldHaveSingleItem().Body.ShouldNotContain(token);

        // A failed handler saves nothing, and leaves the token good
        await Should.ThrowAsync<ActorAskFailedException>(() =>
            registry.ReplyToRequestAsync(token, new FisherVisitorAnswered("nobody", true), 30.Seconds(), cancellation));
        (await registry.RemindersAsync(actor, cancellation)).ShouldHaveSingleItem();

        (await registry.ReplyToRequestAsync(token, new FisherVisitorAnswered("Ann", false), 30.Seconds(), cancellation))
            .Outcome.ShouldBe(ActorReplyOutcome.Accepted);
        (await registry.RemindersAsync(actor, cancellation)).ShouldBeEmpty();

        (await registry.ReplyToRequestAsync(token, new FisherVisitorAnswered("Bob", false), 30.Seconds(), cancellation))
            .Outcome.ShouldBe(ActorReplyOutcome.AlreadyAnswered);
        (await answersAsync(id)).ShouldBe(["Ann"]);
    }
}

public record OpenFisherVisitorBook(Guid Id);

public record KnockOnTheFisherDoor(Guid Id, string Token);

public record FisherVisitorAnswered(string Name, bool Fails);

[WolverineIgnore]
public static class FisherDoor
{
    public static readonly ConcurrentDictionary<Guid, string> Tokens = new();

    public static void Handle(KnockOnTheFisherDoor knock) => Tokens[knock.Id] = knock.Token;
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("fisher-visitor-book")]
public class FisherVisitorBook : Actor, IRevisioned
{
    public Guid Id { get; set; }
    public List<string> Answers { get; set; } = [];

    public static FisherVisitorBook Start(OpenFisherVisitorBook command)
    {
        var book = new FisherVisitorBook { Id = command.Id };
        book.Request<KnockOnTheFisherDoor, FisherVisitorAnswered>(
            token => new KnockOnTheFisherDoor(command.Id, token), 1.Hours());
        return book;
    }

    public void Handle(FisherVisitorAnswered answer)
    {
        Answers.Add(answer.Name);
        if (answer.Fails) throw new InvalidOperationException("Nobody there");
    }
}
