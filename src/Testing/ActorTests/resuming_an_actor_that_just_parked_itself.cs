using ActorTests.Specs;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace ActorTests;

// An actor that parks itself is held in memory at once, and its registry row says so a moment later: the row is written
// in the background. An operator told that the actor is parked (a refused ask, the log) could resume it inside that
// moment and was told it is not paused, while it was. The moment is held open here with a lock on the row
public class resuming_an_actor_that_just_parked_itself : IAsyncLifetime
{
    private readonly FailureBudgetSpecHost _app = new();
    private readonly Guid thePump = Guid.NewGuid();

    public ValueTask InitializeAsync() => _app.InitializeAsync();
    public ValueTask DisposeAsync() => _app.DisposeAsync();

    [Fact]
    public async Task the_resume_waits_until_the_parking_is_on_the_registry_row()
    {
        var token = TestContext.Current.CancellationToken;
        var registry = _app.Host.Services.GetRequiredService<IActorRegistry>();
        await _app.Host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new InstallPump(thePump));

        var actor = new Uri($"actor://pump/{thePump}");
        var identity = actor.ToString();
        var actors = _app.Host.GetRuntime().ActorRuntime()!;
        actors.TryResolve(identity, out var type, out _, out var tenant).ShouldBeTrue();
        actors.SlotFor(type, identity, tenant).TryFind(identity, out var activation).ShouldBeTrue();

        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync(token);
        await using var held = await conn.BeginTransactionAsync(token);
        await using (var hold = conn.CreateCommand())
        {
            hold.CommandText = "select status from actor_specs_failure_budget.wolverine_actors where uri = @uri for update";
            hold.Parameters.AddWithValue("uri", identity);
            (await hold.ExecuteScalarAsync(token)).ShouldBe(nameof(ActorStatus.Active));
        }

        // Five failures park a pump of this application
        for (var i = 0; i < 5; i++) await _app.Host.MessageBus().SendAsync(new PumpReading(thePump, -1));
        await Poll.UntilAsync(() => activation.IsParked);
        await _app.Host.MessageBus().SendAsync(new PumpReading(thePump, 20.5));
        await Poll.UntilAsync(() => activation.QueueCount == 1);

        var resume = registry.ResumeAsync(actor, token);

        // Not answered yet: whether the actor is paused is still being written
        await Task.WhenAny(resume, Task.Delay(1.Seconds(), token));
        resume.IsCompleted.ShouldBeFalse(resume.IsCompleted ? (await resume).Message : null);

        await held.RollbackAsync(token);

        var answer = await resume.WaitAsync(30.Seconds(), token);
        answer.Outcome.ShouldBe(ActorControlOutcome.Accepted, answer.Message);

        // It runs what it held, and the row agrees with it
        await Poll.UntilAsync(() => activation.QueueCount == 0);
        activation.IsPaused.ShouldBeFalse();
        (await registry.FindAsync(actor, token))!.Record.Status.ShouldBe(ActorStatus.Active);
    }
}
