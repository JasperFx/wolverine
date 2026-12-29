using System.Collections.Concurrent;
using ActorTests.Backends;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.RDBMS;
using Wolverine.Tracking;

namespace ActorTests;

// GH-7088. An actor's request answered from outside a Wolverine handler with the request's reply token, on every storage
// that keeps actors. What the behaviour is, is specified in Specs/answering_a_request_from_outside.cs. These tests prove
// that the pending request, the use of its token and the actor's state are saved together, or not at all, wherever the
// actor is kept
public static class ReplyTokenChecks
{
    /// <summary>
    ///     The same checks for any actor type: <paramref name="ask" /> makes it request an answer from the door,
    ///     <paramref name="reply" /> builds the answer, which fails its handler when asked to, and
    ///     <paramref name="answers" /> reads the saved answers
    /// </summary>
    public static async Task AssertAsync(IHost host, string alias, Guid id, object open, object ask,
        Func<string, bool, object> reply, Func<Task<string[]>> answers)
    {
        var token = TestContext.Current.CancellationToken;
        var registry = host.Services.GetRequiredService<IActorRegistry>();
        var actor = new Uri($"actor://{alias}/{id}");

        await sendAsync(host, open);
        await sendAsync(host, ask);
        var first = ReplyDoor.TokenFor(id);

        // The request's timeout is the record of the pending request, and it does not hold the token
        var pending = (await registry.RemindersAsync(actor, token)).ShouldHaveSingleItem();
        pending.Body.ShouldNotContain(first);
        pending.Name.ShouldNotContain(first);

        // Nothing of a reply whose handler failed is saved: the request is still pending
        await Should.ThrowAsync<ActorAskFailedException>(() =>
            registry.ReplyToRequestAsync(first, reply("nobody", true), 30.Seconds(), token));
        (await answers()).ShouldBeEmpty();
        (await registry.RemindersAsync(actor, token)).ShouldHaveSingleItem().Name.ShouldBe(pending.Name);

        // The reply, and the end of its timeout, are saved together
        (await registry.ReplyToRequestAsync(first, reply("Ann", false), 30.Seconds(), token)).Outcome
            .ShouldBe(ActorReplyOutcome.Accepted);
        (await answers()).ShouldBe(["Ann"]);
        (await registry.RemindersAsync(actor, token)).ShouldBeEmpty();

        // The token was used, and a later request has a token of its own
        (await registry.ReplyToRequestAsync(first, reply("Bob", false), 30.Seconds(), token)).Outcome
            .ShouldBe(ActorReplyOutcome.AlreadyAnswered);

        await sendAsync(host, ask);
        var second = ReplyDoor.TokenFor(id);
        second.ShouldNotBe(first);

        (await registry.ReplyToRequestAsync(first, reply("Bob", false), 30.Seconds(), token)).Outcome
            .ShouldBe(ActorReplyOutcome.AlreadyAnswered);
        (await registry.ReplyToRequestAsync(second, reply("Cat", false), 30.Seconds(), token)).Outcome
            .ShouldBe(ActorReplyOutcome.Accepted);
        (await answers()).ShouldBe(["Ann", "Cat"]);
    }

    private static Task sendAsync(IHost host, object message) => host.TrackActivity().IncludeExternalTransports()
        .Timeout(30.Seconds()).SendMessageAndWaitAsync(message);
}

public record KnockOnTheDoor(Guid Id, string Token);

/// <summary>Whoever is outside: keeps the last token each actor handed out</summary>
[WolverineIgnore]
public static class ReplyDoor
{
    private static readonly ConcurrentDictionary<Guid, string> Tokens = new();

    public static void Handle(KnockOnTheDoor knock) => Tokens[knock.Id] = knock.Token;

    public static string TokenFor(Guid id) => Tokens[id];
}

public abstract class reply_tokens_7088<TBackend> : IAsyncLifetime where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();
    private static readonly string Schema = Backend.SchemaFor("actors_7088");

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<VisitorBook>().IncludeType(typeof(ReplyDoor));

                Backend.PersistMessages(opts, Schema);
                opts.AddSagaType<VisitorBook>();

                opts.UseActors(actors => actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "books", 2)));
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public Task a_request_is_answered_once_with_its_token()
    {
        var id = Guid.NewGuid();
        var registry = _host.Services.GetRequiredService<IActorRegistry>();

        return ReplyTokenChecks.AssertAsync(_host, "visitor-book", id, new OpenVisitorBook(id), new AskWhoIsThere(id),
            (name, fails) => new VisitorAnswered(name, fails),
            async () => (await registry.StateAsync<VisitorBook>(id))!.Answers.ToArray());
    }

    [Fact]
    public async Task a_request_for_a_reply_its_actor_does_not_handle_fails_the_message_that_made_it()
    {
        var id = Guid.NewGuid();
        await _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new OpenVisitorBook(id));

        var session = await _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .DoNotAssertOnExceptionsDetected().SendMessageAndWaitAsync(new AskForAnUnknownReply(id));

        session.AllExceptions().OfType<InvalidActorException>().ShouldNotBeEmpty();
        session.Sent.MessagesOf<KnockOnTheDoor>().ShouldBeEmpty();
        (await _host.Services.GetRequiredService<IActorRegistry>()
            .RemindersAsync(new Uri($"actor://visitor-book/{id}"), TestContext.Current.CancellationToken)).ShouldBeEmpty();
    }
}

public record AskForAnUnknownReply(Guid Id);

public record NobodyHandlesThis;

public record OpenVisitorBook(Guid Id);

public record AskWhoIsThere(Guid Id);

public record VisitorAnswered(string Name, bool Fails);

// Ignored by conventional discovery so the other hosts in this assembly do not pick it up
[WolverineIgnore]
[Actor("visitor-book")]
public class VisitorBook : Actor
{
    public Guid Id { get; set; }
    public List<string> Answers { get; set; } = [];

    public static VisitorBook Start(OpenVisitorBook command) => new() { Id = command.Id };

    public void Handle(AskWhoIsThere command) =>
        Request<KnockOnTheDoor, VisitorAnswered>(token => new KnockOnTheDoor(Id, token), 1.Hours());

    public void Handle(AskForAnUnknownReply command) =>
        Request<KnockOnTheDoor, NobodyHandlesThis>(token => new KnockOnTheDoor(Id, token), 1.Hours());

    public void Handle(VisitorAnswered answer)
    {
        Answers.Add(answer.Name);
        if (answer.Fails) throw new InvalidOperationException("Nobody there");
    }
}

// The backends these tests run on
public class reply_tokens_7088_on_postgresql : reply_tokens_7088<PostgresqlActors>;

public class reply_tokens_7088_on_sqlserver : reply_tokens_7088<SqlServerActors>;
