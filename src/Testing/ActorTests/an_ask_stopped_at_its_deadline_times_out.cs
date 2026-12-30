using System.Collections.Concurrent;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.RDBMS;

using ActorTests.Backends;

namespace ActorTests;

// The handler of an ask is told to stop at the caller's deadline, which is set a moment before the caller's own timer
// starts. The failure of the handler that was stopped could reach the caller first, who was then told that the handler had
// failed instead of that the ask had timed out. Moving the application's clock on while the ask waits in the mailbox puts
// seconds between the two, as two nodes whose clocks differ would
public class an_ask_stopped_at_its_deadline_times_out : IAsyncLifetime
{
    private static readonly PostgresqlActors Backend = new();
    private static readonly string Schema = Backend.SchemaFor("actors_ask_deadline");

    private readonly MovedClock _clock = new();
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<SlowThinker>();
                opts.Services.AddSingleton<TimeProvider>(_clock);

                Backend.PersistMessages(opts, Schema);
                opts.AddSagaType<SlowThinker>();

                opts.UseActors(actors => actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "thinker", 2)));
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task the_caller_is_told_that_the_ask_timed_out(bool failsInItsOwnWay)
    {
        var id = "thinker-" + Guid.NewGuid().ToString("N");
        var token = TestContext.Current.CancellationToken;
        var gate = SlowThinker.Gates[id] = new ThinkerGate();
        await _host.MessageBus().SendAsync(new StartThinker(id));

        // Keeps the actor busy, so that the ask waits in its mailbox
        await _host.MessageBus().SendAsync(new KeepBusy(id));
        await gate.Busy.Task.WaitAsync(30.Seconds(), token);

        var ask = _host.MessageBus().AskActorAsync<Thought>(new ThinkAboutIt(id, failsInItsOwnWay), 6.Seconds(), token);

        // The ask has its deadline by now. Its handler gets about 2 of the 6 seconds that the caller waits
        await Task.Delay(500.Milliseconds(), token);
        _clock.Advance(3500.Milliseconds());
        gate.LetGo.SetResult();

        await gate.ToldToStop.Task.WaitAsync(30.Seconds(), token);
        ask.IsCompleted.ShouldBeFalse();

        await Should.ThrowAsync<ActorAskTimeoutException>(ask);
        gate.Runs.ShouldBe(1);
    }

    private sealed class MovedClock : TimeProvider
    {
        private long _offset;

        public void Advance(TimeSpan time) => Interlocked.Add(ref _offset, time.Ticks);

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow().AddTicks(Interlocked.Read(ref _offset));
    }
}

public class ThinkerGate
{
    public readonly TaskCompletionSource Busy = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource LetGo = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public readonly TaskCompletionSource ToldToStop = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Runs;
}

public record StartThinker(string Id);

public record KeepBusy(string Id);

public record ThinkAboutIt(string Id, bool FailsInItsOwnWay);

public record Thought(string Text);

public class SlowThinker : Actor
{
    public static readonly ConcurrentDictionary<string, ThinkerGate> Gates = new();

    public string Id { get; set; } = null!;

    public static SlowThinker Start(StartThinker command) => new() { Id = command.Id };

    public async Task Handle(KeepBusy command)
    {
        var gate = Gates[Id];
        gate.Busy.SetResult();
        await gate.LetGo.Task;
    }

    public async Task<Thought> Handle(ThinkAboutIt question, CancellationToken cancellation)
    {
        var gate = Gates[Id];
        Interlocked.Increment(ref gate.Runs);

        try
        {
            await Task.Delay(30.Seconds(), cancellation);
        }
        catch (OperationCanceledException e)
        {
            gate.ToldToStop.SetResult();

            // Some libraries report a cancelled call as an exception of their own
            if (question.FailsInItsOwnWay) throw new InvalidOperationException("The call was cancelled", e);
            throw;
        }

        return new Thought("done");
    }
}
