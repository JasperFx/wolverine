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

// An actor that parks itself holds its messages at once, but only its registry row lets it be resumed. When the parking
// was not on the row, every resume was refused and the actor held its messages until its slot started again
public class resuming_an_actor_whose_parking_was_not_recorded : IAsyncLifetime
{
    private const string Schema = "actor_parking_not_recorded";

    private readonly ParkingNotRecordedHost _app = new();
    private readonly Guid thePump = Guid.NewGuid();

    public ValueTask InitializeAsync() => _app.InitializeAsync();

    public async ValueTask DisposeAsync()
    {
        await executeAsync($"drop trigger if exists fail_parking on {Schema}.wolverine_actors; " +
                           $"drop function if exists {Schema}.fail_parking; drop sequence if exists {Schema}.parkings;");
        await _app.DisposeAsync();
    }

    [Fact]
    public async Task an_actor_whose_parking_could_not_be_written_at_first()
    {
        await _app.Host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new InstallPump(thePump));

        // A passing database problem: the first two attempts to write a parking fail
        await executeAsync($"""
            create sequence {Schema}.parkings;
            create function {Schema}.fail_parking() returns trigger language plpgsql as $f$
            begin
                if new.status = 'Paused' and nextval('{Schema}.parkings') <= 2 then
                    raise exception 'The test fails this write';
                end if;
                return new;
            end $f$;
            create trigger fail_parking before update on {Schema}.wolverine_actors
                for each row execute function {Schema}.fail_parking();
            """);

        await parkWithFailingMessagesAsync(-1);
        await _app.Host.MessageBus().SendAsync(new PumpReading(thePump, 20.5));
        await Poll.UntilAsync(() => theActivation.QueueCount == 1);

        await theResumeLetsItGoAgainAsync();
    }

    // Nothing is written to the registry before an actor's first message succeeds
    [Fact]
    public async Task an_actor_that_never_handled_a_message()
    {
        // Readings of a pump that nobody has installed yet
        await parkWithFailingMessagesAsync(20.5);
        await _app.Host.MessageBus().SendAsync(new InstallPump(thePump));
        await Poll.UntilAsync(() => theActivation.QueueCount == 1);

        await theResumeLetsItGoAgainAsync();
    }

    private ActorActivation theActivation
    {
        get
        {
            var actors = _app.Host.GetRuntime().ActorRuntime()!;
            var identity = $"actor://pump/{thePump}";
            actors.TryResolve(identity, out var type, out _, out var tenant).ShouldBeTrue();
            actors.SlotFor(type, identity, tenant).TryFind(identity, out var activation).ShouldBeTrue();
            return activation;
        }
    }

    // Five failures within a minute park a pump of this application
    private async Task parkWithFailingMessagesAsync(double reading)
    {
        await _app.Host.TrackActivity().DoNotAssertOnExceptionsDetected().IncludeExternalTransports().Timeout(30.Seconds())
            .ExecuteAndWaitAsync(async Task (IMessageContext context) =>
            {
                for (var i = 0; i < 5; i++) await context.SendAsync(new PumpReading(thePump, reading));
            });

        await Poll.UntilAsync(() => theActivation.IsParked);
    }

    private async Task theResumeLetsItGoAgainAsync()
    {
        var token = TestContext.Current.CancellationToken;
        var registry = _app.Host.Services.GetRequiredService<IActorRegistry>();
        var actor = new Uri($"actor://pump/{thePump}");

        var answer = await registry.ResumeAsync(actor, token).WaitAsync(30.Seconds(), token);
        answer.Outcome.ShouldBe(ActorControlOutcome.Accepted, answer.Message);

        await Poll.UntilAsync(() => theActivation.QueueCount == 0);
        theActivation.IsPaused.ShouldBeFalse();
        (await registry.FindAsync(actor, token))!.Record.Status.ShouldBe(ActorStatus.Active);
    }

    private static async Task executeAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    // A schema of its own. The specifications leave a message behind for a parked pump, and resetting the storage of a
    // running host that has recovered one forgets the pump but still counts its message, so the host's stop waits for it
    private class ParkingNotRecordedHost : FailureBudgetSpecHost
    {
        protected override string Schema => resuming_an_actor_whose_parking_was_not_recorded.Schema;
    }
}
