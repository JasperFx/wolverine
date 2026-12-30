using JasperFx.Core;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Shouldly;
using System.Security.Claims;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;
using Wolverine.SignalR.Client;
using Wolverine.SignalR.Internals;
using Wolverine.Sqlite;
using Wolverine.Tracking;
using Wolverine.Util;

namespace Wolverine.SignalR.Tests;

// GH-7089. The hub has no [Authorize], so a connection with a bad token is let in as an anonymous one
public class reading_the_signalr_caller : WebSocketTestContextWithCustomHub<WolverineHub>
{
    [Fact]
    public async Task an_authenticated_connection()
    {
        var client = await StartClientHost();

        var tracked = await client.TrackActivity().IncludeExternalTransports().AlsoTrack(theWebApp)
            .SendMessageAndWaitAsync(new WhoIsCalling());

        var seen = tracked.Executed.SingleMessage<CallerSeen>();
        var caller = seen.Injected.ShouldNotBeNull();
        caller.ConnectionId.ShouldNotBeNullOrEmpty();
        caller.IsAuthenticated.ShouldBeTrue();
        caller.UserIdentifier.ShouldBe("wolverine");
        caller.User!.HasClaim("account", "acme").ShouldBeTrue();

        // The accessors agree with the parameter
        seen.FromEnvelope.ShouldBe(caller);
        seen.FromContext.ShouldBe(caller);
    }

    [Fact]
    public async Task an_anonymous_connection()
    {
        var client = await StartClientHost(accessToken: "not-a-valid-token");

        var tracked = await client.TrackActivity().IncludeExternalTransports().AlsoTrack(theWebApp)
            .SendMessageAndWaitAsync(new WhoIsCalling());

        var caller = tracked.Executed.SingleMessage<CallerSeen>().Injected.ShouldNotBeNull();
        caller.ConnectionId.ShouldNotBeNullOrEmpty();
        caller.IsAuthenticated.ShouldBeFalse();
        caller.UserIdentifier.ShouldBeNull();

        // SignalR's own behavior: an unauthenticated principal, not null
        caller.User.ShouldNotBeNull().Claims.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_message_that_did_not_come_over_signalr()
    {
        var tracked = await theWebApp.TrackActivity().InvokeMessageAndWaitAsync(new WhoIsCalling());

        var seen = tracked.Executed.SingleMessage<CallerSeen>();
        seen.Injected.ShouldBeNull();
        seen.FromEnvelope.ShouldBeNull();
        seen.FromContext.ShouldBeNull();
    }

    [Fact]
    public async Task the_caller_does_not_follow_a_cascaded_message()
    {
        var client = await StartClientHost();

        var tracked = await client.TrackActivity().IncludeExternalTransports().AlsoTrack(theWebApp)
            .SendMessageAndWaitAsync(new StartCallerCascade());

        tracked.Executed.SingleMessage<CallerSeen>().Injected.ShouldBeNull();
    }

    [Fact]
    public async Task the_caller_survives_a_scheduled_retry_held_in_memory()
    {
        var client = await StartClientHost();

        var tracked = await client.TrackActivity().IncludeExternalTransports().AlsoTrack(theWebApp)
            .DoNotAssertOnExceptionsDetected()
            .WaitForMessageToBeReceivedAt<RetriedCallerSeen>(theWebApp)
            .SendMessageAndWaitAsync(new FailsOnceOverSignalR());

        var seen = tracked.Received.SingleMessage<RetriedCallerSeen>();
        seen.Attempt.ShouldBe(2);
        seen.Caller.ShouldNotBeNull().UserIdentifier.ShouldBe("wolverine");
    }

    [Fact]
    public async Task checking_the_caller_before_joining_a_group()
    {
        var client = await StartClientHost();

        // The test user has the claim for "acme", and not for "globex"
        await client.TrackActivity().IncludeExternalTransports().AlsoTrack(theWebApp)
            .SendMessageAndWaitAsync(new WatchAccount("acme"));
        await client.TrackActivity().IncludeExternalTransports().AlsoTrack(theWebApp)
            .SendMessageAndWaitAsync(new WatchAccount("globex"));

        // The refused group goes first, so its message would be here by the time the other one is
        var tracked = await theWebApp.TrackActivity().IncludeExternalTransports().AlsoTrack(client)
            .WaitForMessageToBeReceivedAt<FromSecond>(client)
            .ExecuteAndWaitAsync(async Task (IMessageContext c) =>
            {
                await c.PublishAsync(new FromSecond("globex").ToWebSocketGroup("account:globex"));
                await c.PublishAsync(new FromSecond("acme").ToWebSocketGroup("account:acme"));
            });

        tracked.Received.SingleMessage<FromSecond>().Name.ShouldBe("acme");
    }

    [Fact]
    public void the_check_is_testable_without_signalr()
    {
        var acme = new SignalRCaller("conn-1",
            new ClaimsPrincipal(new ClaimsIdentity([new Claim("account", "acme")], "test")), "wolverine");

        WatchAccountHandler.Validate(new WatchAccount("acme"), acme).ShouldBeEmpty();
        WatchAccountHandler.Validate(new WatchAccount("globex"), acme).ShouldNotBeEmpty();
        WatchAccountHandler.Validate(new WatchAccount("acme"), null).ShouldNotBeEmpty();
    }

    [Fact]
    public void is_not_authenticated_without_a_principal()
    {
        var context = Substitute.For<HubCallerContext>();
        context.ConnectionId.Returns("conn-2");
        context.User.Returns((ClaimsPrincipal?)null);

        var caller = new SignalREnvelope(context, Substitute.For<IHubContext<Hub>>()).GetSignalRCaller()
            .ShouldNotBeNull();

        caller.ConnectionId.ShouldBe("conn-2");
        caller.User.ShouldBeNull();
        caller.IsAuthenticated.ShouldBeFalse();
    }
}

// GH-7089. A message that goes through the message store comes back with only what an Envelope persists
public class signalr_caller_of_a_stored_message : IAsyncLifetime
{
    private readonly int _port = PortFinder.GetAvailablePort();
    private readonly string _databaseFile = Path.Combine(Path.GetTempPath(), $"signalr_caller_{Guid.NewGuid():N}.db");
    private WebApplication _server = null!;
    private IHost _client = null!;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    private async Task startAsync(Action<SignalRListenerConfiguration>? configure = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(opts => opts.ListenLocalhost(_port));

        builder.Services
            .AddAuthentication("TestAuthScheme")
            .AddScheme<TestAuthenticationOptions, TestAuthenticationHandler>("TestAuthScheme", null, null);

        builder.Host.UseWolverine(opts =>
        {
            opts.ServiceName = "Server";
            opts.PersistMessagesWithSqlite($"Data Source={_databaseFile}");
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Durability.ScheduledJobFirstExecution = 100.Milliseconds();
            opts.Durability.ScheduledJobPollingTime = 250.Milliseconds();

            var signalr = opts.UseSignalR();
            configure?.Invoke(signalr);
        });

        _server = builder.Build();
        _server.MapWolverineSignalRHub();
        await _server.StartAsync();

        _client = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "Client";
                opts.UseClientToSignalR(_port,
                    accessTokenProvider: _ => () => Task.FromResult<string?>("supersecrettoken"));
                opts.PublishMessage<FailsOnceOverSignalR>().ToSignalRWithClient(_port);
                opts.PublishMessage<FailsForALiveCaller>().ToSignalRWithClient(_port);
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _client.StopAsync();
        _client.Dispose();
        await _server.StopAsync();
        await _server.DisposeAsync();

        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            try
            {
                File.Delete(_databaseFile + suffix);
            }
            catch (IOException)
            {
                // SQLite can still hold the file; it is in the temporary directory
            }
        }
    }

    [Fact]
    public async Task the_caller_is_gone_after_a_scheduled_retry_from_the_message_store()
    {
        // An inline SignalR endpoint has no in-memory queue to hold a scheduled retry, so it goes to the inbox
        await startAsync(signalr => signalr.ProcessInline());

        var tracked = await _client.TrackActivity().IncludeExternalTransports().AlsoTrack(_server)
            .DoNotAssertOnExceptionsDetected()
            .Timeout(30.Seconds())
            .WaitForMessageToBeReceivedAt<RetriedCallerSeen>(_server)
            .SendMessageAndWaitAsync(new FailsOnceOverSignalR());

        // Only a first attempt that has its caller fails, so a second attempt says that the caller was there before
        var seen = tracked.Received.SingleMessage<RetriedCallerSeen>();
        seen.Attempt.ShouldBe(2);
        seen.Caller.ShouldBeNull();
    }

    [Fact]
    public async Task the_caller_is_gone_when_a_dead_letter_is_replayed()
    {
        await startAsync();

        await _client.TrackActivity().IncludeExternalTransports().AlsoTrack(_server)
            .DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new FailsForALiveCaller("Hollywood Brown"));

        var deadLetters = _server.Services.GetRequiredService<IWolverineRuntime>().Storage.DeadLetters;
        var stored = (await deadLetters.QueryAsync(new DeadLetterEnvelopeQuery(), CancellationToken.None))
            .Envelopes.ShouldHaveSingleItem();
        stored.ExceptionType.ShouldContain(nameof(FirstAttemptException));

        var tracked = await _server.TrackActivity()
            .Timeout(30.Seconds())
            .WaitForMessageToBeReceivedAt<ReplayedCallerSeen>(_server)
            .ExecuteAndWaitAsync(Task (IMessageContext _) =>
                deadLetters.ReplayAsync(new DeadLetterEnvelopeQuery([stored.Id]), CancellationToken.None));

        var seen = tracked.Received.SingleMessage<ReplayedCallerSeen>();
        seen.Caller.ShouldBeNull();
        seen.Name.ShouldBe("Hollywood Brown");
    }
}

public record WhoIsCalling : WebSocketMessage;

public record CallerSeen(SignalRCaller? Injected, SignalRCaller? FromEnvelope, SignalRCaller? FromContext);

public static class WhoIsCallingHandler
{
    public static CallerSeen Handle(WhoIsCalling message, SignalRCaller? caller, Envelope envelope,
        IMessageContext context)
        => new(caller, envelope.GetSignalRCaller(), context.GetSignalRCaller());

    public static void Handle(CallerSeen message)
    {
    }
}

public record StartCallerCascade : WebSocketMessage;

public record CallerCascaded;

public static class CallerCascadeHandler
{
    public static CallerCascaded Handle(StartCallerCascade message) => new();

    public static CallerSeen Handle(CallerCascaded message, SignalRCaller? caller) => new(caller, null, null);
}

public record FailsOnceOverSignalR : WebSocketMessage;

public record RetriedCallerSeen(SignalRCaller? Caller, int Attempt);

public class FirstAttemptException(string? userIdentifier) : Exception(userIdentifier);

public static class FailsOnceOverSignalRHandler
{
    public static void Configure(HandlerChain chain)
        => chain.OnException<FirstAttemptException>().ScheduleRetry(50.Milliseconds());

    public static RetriedCallerSeen Handle(FailsOnceOverSignalR message, SignalRCaller? caller, Envelope envelope)
    {
        if (envelope.Attempts == 1 && caller != null) throw new FirstAttemptException(caller.UserIdentifier);

        return new RetriedCallerSeen(caller, envelope.Attempts);
    }
}

public record FailsForALiveCaller(string Name) : WebSocketMessage;

public record ReplayedCallerSeen(SignalRCaller? Caller, string Name);

public static class FailsForALiveCallerHandler
{
    public static ReplayedCallerSeen Handle(FailsForALiveCaller message, SignalRCaller? caller)
    {
        if (caller != null) throw new FirstAttemptException(caller.UserIdentifier);

        return new ReplayedCallerSeen(caller, message.Name);
    }

    public static void Handle(ReplayedCallerSeen message)
    {
    }
}

public static class RetriedCallerSeenHandler
{
    public static void Handle(RetriedCallerSeen message)
    {
    }
}

#region sample_checking_the_signalr_caller

public record WatchAccount(string AccountId) : WebSocketMessage;

public static class WatchAccountHandler
{
    // Runs before Handle(). Any message returned here is logged,
    // and Handle() is never called
    public static IEnumerable<string> Validate(WatchAccount command, SignalRCaller? caller)
    {
        // The caller is null if this message didn't come straight from a
        // SignalR connection, and that has to be refused too
        if (caller?.User?.HasClaim("account", command.AccountId) != true)
        {
            yield return $"The caller may not watch account {command.AccountId}";
        }
    }

    // Only reached for a caller who may see the account
    public static AddConnectionToGroup Handle(WatchAccount command)
        => new($"account:{command.AccountId}");
}

#endregion
