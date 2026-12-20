using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Raven.Client.Documents;
using Raven.Client.Documents.Session;
using Raven.Client.Exceptions;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;
using Wolverine.RavenDb;
using Wolverine.Tracking;

namespace RavenDbTests;

[Collection("raven")]
public class on_commit_failed(DatabaseFixture fixture)
{
    private readonly RavenCommitLog _log = new();

    private Task<IHost> startAsync(IDocumentStore store, bool retry = false)
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Services.AddSingleton(store);
                opts.Services.AddSingleton(_log);
                opts.UseRavenDbPersistence();
                opts.Policies.AutoApplyTransactions();
                opts.Policies.UseDurableLocalQueues();
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(CreateTeamHandler))
                    .IncludeType(typeof(TeamNotificationHandler));
                opts.Policies.AddMiddleware<TeamCommitMiddleware>(c => c.MessageType == typeof(CreateTeam));
                if (retry) opts.Policies.OnException<ConcurrencyException>().RetryOnce();
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task a_rejected_insert_compensates_only_the_last_attempt_and_discards_its_outbox(bool retry)
    {
        using var store = fixture.StartRavenStore();
        using var host = await startAsync(store, retry);
        const string id = "teams/existing";
        using (var seed = store.OpenAsyncSession())
        {
            await seed.StoreAsync(new Team { Id = id, YearFounded = 1960 }, TestContext.Current.CancellationToken);
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var tracked = await host.TrackActivity().DoNotAssertOnExceptionsDetected()
            .InvokeMessageAndWaitAsync(new CreateTeam(id));

        _log.Attempts.Count.ShouldBe(retry ? 2 : 1);
        var failure = _log.Failures.ShouldHaveSingleItem();
        failure.Exception.Id.ShouldBe(id);
        failure.Attempt.ShouldBeSameAs(_log.Attempts.Last());
        _log.Committed.ShouldBeFalse();
        tracked.Sent.MessagesOf<TeamCreated>().ShouldBeEmpty();
        tracked.Sent.MessagesOf<TeamRejected>().ShouldHaveSingleItem().Id.ShouldBe(id);
        using var read = store.OpenAsyncSession();
        (await read.LoadAsync<Team>(id, TestContext.Current.CancellationToken)).YearFounded.ShouldBe(1960);
    }

    [Fact]
    public async Task a_successful_save_sends_the_notification_and_runs_after_commit()
    {
        using var store = fixture.StartRavenStore();
        using var host = await startAsync(store);
        const string id = "teams/new";

        var tracked = await host.TrackActivity().InvokeMessageAndWaitAsync(new CreateTeam(id));

        _log.Committed.ShouldBeTrue();
        _log.Failures.ShouldBeEmpty();
        tracked.Sent.MessagesOf<TeamCreated>().ShouldHaveSingleItem().Id.ShouldBe(id);
        tracked.Sent.MessagesOf<TeamRejected>().ShouldBeEmpty();
        using var read = store.OpenAsyncSession();
        (await read.LoadAsync<Team>(id, TestContext.Current.CancellationToken)).YearFounded.ShouldBe(2026);
    }

    [Theory]
    [InlineData(FailurePoint.Handler)]
    [InlineData(FailurePoint.AfterCommit)]
    public async Task a_concurrency_exception_outside_the_save_propagates_without_compensation(FailurePoint point)
    {
        using var store = fixture.StartRavenStore();
        using var host = await startAsync(store);
        const string id = "teams/other";

        var exception = await Should.ThrowAsync<ConcurrencyException>(() => host.InvokeAsync(new CreateTeam(id, point)));

        exception.Message.ShouldBe(point.ToString());
        _log.Failures.ShouldBeEmpty();
        using var read = store.OpenAsyncSession();
        (await read.Advanced.ExistsAsync(id, TestContext.Current.CancellationToken)).ShouldBe(point == FailurePoint.AfterCommit);
    }

    [Fact]
    public async Task an_unmatched_save_exception_propagates_without_compensation()
    {
        using var store = fixture.StartRavenStore();
        using var host = await startAsync(store);

        var exception = await Should.ThrowAsync<InvalidOperationException>(() =>
            host.InvokeAsync(new CreateTeam("teams/unmatched", FailurePoint.Save)));

        exception.Message.ShouldBe("before store");
        _log.Failures.ShouldBeEmpty();
        _log.Committed.ShouldBeFalse();
    }
}

public enum FailurePoint { None, Handler, Save, AfterCommit }
public record CreateTeam(string Id, FailurePoint Failure = FailurePoint.None);
public record TeamCreated(string Id);
public record TeamRejected(string Id);
public class TeamAttempt;

public class RavenCommitLog
{
    public List<TeamAttempt> Attempts { get; } = [];
    public List<(ConcurrencyException Exception, TeamAttempt Attempt)> Failures { get; } = [];
    public bool Committed { get; set; }
}

public class TeamCommitMiddleware
{
    public static TeamAttempt Before(RavenCommitLog log)
    {
        var attempt = new TeamAttempt();
        log.Attempts.Add(attempt);
        return attempt;
    }

    public static Task<TeamRejected> OnCommitFailedAsync(ConcurrencyException exception, TeamAttempt attempt,
        RavenCommitLog log)
    {
        log.Failures.Add((exception, attempt));
        return Task.FromResult(new TeamRejected(exception.Id));
    }
}

[WolverineIgnore]
public static class CreateTeamHandler
{
    public static async Task<TeamCreated> Handle(CreateTeam command, IAsyncDocumentSession session, CancellationToken token)
    {
        if (command.Failure == FailurePoint.Handler) throw new ConcurrencyException(nameof(FailurePoint.Handler));
        if (command.Failure == FailurePoint.Save)
        {
            session.Advanced.OnBeforeStore += (_, _) => throw new InvalidOperationException("before store");
        }

        // An empty change vector requires the document to be new at SaveChangesAsync.
        await session.StoreAsync(new Team { Id = command.Id, YearFounded = 2026 }, string.Empty, command.Id, token);
        return new TeamCreated(command.Id);
    }

    public static void AfterCommit(CreateTeam command, RavenCommitLog log)
    {
        log.Committed = true;
        if (command.Failure == FailurePoint.AfterCommit) throw new ConcurrencyException(nameof(FailurePoint.AfterCommit));
    }
}

[WolverineIgnore]
public static class TeamNotificationHandler
{
    public static void Handle(TeamCreated message) { }
    public static void Handle(TeamRejected message) { }
}
