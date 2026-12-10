using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Tracking;

// GH-6386. A secondary stage (AddStage(), and so PauseThenCatchUpOnMartenDaemonActivity()) runs in a child
// TrackedSession that never asserts on exceptions. The parent copied back the child's envelope history but not its
// exceptions, so a handler that threw during a stage never failed the session. In 7.0 it does, through the parent's
// own exception assertion; IgnoreExceptionsInStages() restores the 6.x behaviour.
public class stage_exceptions_fail_the_session_6386 : IAsyncLifetime
{
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(ThrowsInStage6386Handler))
                    .IncludeType(typeof(FineInStage6386Handler));
            })
            .StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private static Task publishThrowingMessage(IMessageContext context)
    {
        return context.PublishAsync(new ThrowsInStage6386()).AsTask();
    }

    [Fact]
    public async Task a_handler_that_throws_during_a_stage_fails_the_session()
    {
        var ex = await Should.ThrowAsync<AggregateException>(async () =>
        {
            await _host.TrackActivity()
                .AddStage((_, context, _) => publishThrowingMessage(context))
                .ExecuteAndWaitAsync(_ => Task.CompletedTask);
        });

        ex.InnerExceptions.ShouldContain(x => x is StageFailure6386);
    }

    [Fact]
    public async Task IgnoreExceptionsInStages_keeps_the_session_passing()
    {
        var session = await _host.TrackActivity()
            .IgnoreExceptionsInStages()
            .AddStage((_, context, _) => publishThrowingMessage(context))
            .ExecuteAndWaitAsync(_ => Task.CompletedTask);

        // The stage's activity is still in the session's history, as it was in 6.x
        session.MovedToErrorQueue.SingleMessage<ThrowsInStage6386>().ShouldNotBeNull();
    }

    [Fact]
    public async Task DoNotAssertOnExceptionsDetected_still_covers_a_stage()
    {
        var session = await _host.TrackActivity()
            .DoNotAssertOnExceptionsDetected()
            .AddStage((_, context, _) => publishThrowingMessage(context))
            .ExecuteAndWaitAsync(_ => Task.CompletedTask);

        // The stage's exception is reported like any other the session records
        session.AllExceptions().ShouldContain(x => x is StageFailure6386);
    }

    [Fact]
    public async Task an_exception_from_an_ignored_message_in_a_stage_is_still_ignored()
    {
        var session = await _host.TrackActivity()
            .IgnoreMessageType<ThrowsInStage6386>()
            .AddStage((_, context, _) => publishThrowingMessage(context))
            .ExecuteAndWaitAsync(_ => Task.CompletedTask);

        session.AllExceptions().ShouldBeEmpty();
    }

    [Fact]
    public async Task a_stage_with_no_exceptions_is_unaffected()
    {
        var session = await _host.TrackActivity()
            .AddStage((_, context, _) => context.PublishAsync(new FineInStage6386()).AsTask())
            .ExecuteAndWaitAsync(_ => Task.CompletedTask);

        session.Executed.SingleMessage<FineInStage6386>().ShouldNotBeNull();
        session.AllExceptions().ShouldBeEmpty();
    }

    [Fact]
    public async Task the_main_action_and_a_stage_both_count()
    {
        // The main action's exception was always asserted on; the stage's now joins it
        var ex = await Should.ThrowAsync<AggregateException>(async () =>
        {
            await _host.TrackActivity()
                .AddStage((_, context, _) => publishThrowingMessage(context))
                .PublishMessageAndWaitAsync(new ThrowsInStage6386());
        });

        ex.InnerExceptions.OfType<StageFailure6386>().Distinct().Count().ShouldBe(2);
    }
}

public record ThrowsInStage6386;

public record FineInStage6386;

public class StageFailure6386() : Exception("Thrown by a handler during a tracked session stage");

public static class ThrowsInStage6386Handler
{
    public static void Handle(ThrowsInStage6386 message) => throw new StageFailure6386();
}

public static class FineInStage6386Handler
{
    public static void Handle(FineInStage6386 message)
    {
    }
}
