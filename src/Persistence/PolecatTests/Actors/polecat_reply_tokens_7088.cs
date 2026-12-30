using System.Collections.Concurrent;
using JasperFx;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Polecat;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Tracking;

namespace PolecatTests.Actors;

// GH-7088. An actor's request answered with its reply token, for an actor kept as a Polecat document: the use of the
// token is saved in the Polecat session that saves the actor. The behaviour is specified in ActorTests
// (Specs/answering_a_request_from_outside.cs)
public class polecat_reply_tokens_7088 : IAsyncLifetime
{
    private const string Schema = "polecat_replies_7088";

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<PolecatVisitorBook>()
                    .IncludeType(typeof(PolecatDoor));
                PolecatActorHost.Configure(opts, Schema, "books", 1);
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private async Task<List<string>> answersAsync(Guid id)
    {
        await using var session = _host.Services.GetRequiredService<IDocumentStore>().QuerySession();
        var book = await session.LoadAsync<PolecatVisitorBook>(id, TestContext.Current.CancellationToken);
        return book.ShouldNotBeNull().Answers;
    }

    [Fact]
    public async Task a_request_is_answered_once_with_its_token()
    {
        var cancellation = TestContext.Current.CancellationToken;
        var registry = _host.Services.GetRequiredService<IActorRegistry>();
        var id = Guid.NewGuid();
        var actor = new Uri($"actor://polecat-visitor-book/{id}");

        await _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new OpenPolecatVisitorBook(id));
        var token = PolecatDoor.Tokens[id];
        (await registry.RemindersAsync(actor, cancellation)).ShouldHaveSingleItem().Body.ShouldNotContain(token);

        // A failed handler saves nothing, and leaves the token good
        await Should.ThrowAsync<ActorAskFailedException>(() =>
            registry.ReplyToRequestAsync(token, new PolecatVisitorAnswered("nobody", true), 30.Seconds(), cancellation));
        (await registry.RemindersAsync(actor, cancellation)).ShouldHaveSingleItem();

        (await registry.ReplyToRequestAsync(token, new PolecatVisitorAnswered("Ann", false), 30.Seconds(), cancellation))
            .Outcome.ShouldBe(ActorReplyOutcome.Accepted);
        (await registry.RemindersAsync(actor, cancellation)).ShouldBeEmpty();

        (await registry.ReplyToRequestAsync(token, new PolecatVisitorAnswered("Bob", false), 30.Seconds(), cancellation))
            .Outcome.ShouldBe(ActorReplyOutcome.AlreadyAnswered);
        (await answersAsync(id)).ShouldBe(["Ann"]);
    }
}

public record OpenPolecatVisitorBook(Guid Id);

public record KnockOnThePolecatDoor(Guid Id, string Token);

public record PolecatVisitorAnswered(string Name, bool Fails);

[WolverineIgnore]
public static class PolecatDoor
{
    public static readonly ConcurrentDictionary<Guid, string> Tokens = new();

    public static void Handle(KnockOnThePolecatDoor knock) => Tokens[knock.Id] = knock.Token;
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("polecat-visitor-book")]
public class PolecatVisitorBook : Actor, IRevisioned
{
    public Guid Id { get; set; }
    public List<string> Answers { get; set; } = [];

    public static PolecatVisitorBook Start(OpenPolecatVisitorBook command)
    {
        var book = new PolecatVisitorBook { Id = command.Id };
        book.Request<KnockOnThePolecatDoor, PolecatVisitorAnswered>(
            token => new KnockOnThePolecatDoor(command.Id, token), 1.Hours());
        return book;
    }

    public void Handle(PolecatVisitorAnswered answer)
    {
        Answers.Add(answer.Name);
        if (answer.Fails) throw new InvalidOperationException("Nobody there");
    }
}
