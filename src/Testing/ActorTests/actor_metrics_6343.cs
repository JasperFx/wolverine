using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;

using ActorTests.Backends;

namespace ActorTests;

// GH-6343. The actor runtime's meters, and the actor alias on the existing handling instruments. The actor id and the
// tenant are never metric tags
public class actor_metrics_6343 : IAsyncLifetime
{
    private const string Schema = "actors_6343";
    private const string ServiceName = "ActorMetrics6343";

    private readonly ConcurrentQueue<(string Instrument, double Value, Dictionary<string, object?> Tags)> _measurements = new();
    private MeterListener _listener = null!;
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        CounterActor.Reset();
        BackfillActor.Reset();
        PurgeableActor.Reset();

        _listener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == MetricsConstants.MeterName) listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<int>((i, v, tags, _) => record(i, v, tags));
        _listener.SetMeasurementEventCallback<double>((i, v, tags, _) => record(i, v, tags));
        _listener.Start();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = ServiceName;
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<CounterActor>()
                    .IncludeType<BackfillActor>()
                    .IncludeType<PurgeableActor>();

                new PostgresqlActors().PersistMessages(opts, Schema);
                opts.AddSagaType<CounterActor>();
                opts.AddSagaType<BackfillActor>();
                opts.AddSagaType<PurgeableActor>();

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => new PostgresqlActors().UseSlots(opts, t, Schema, "metered", 2));
                    actors.ReminderPollingTime = 100.Milliseconds();
                });
            }).StartAsync();

        await _host.ResetResourceState();
    }

    private void record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var dictionary = new Dictionary<string, object?>();
        foreach (var tag in tags) dictionary[tag.Key] = tag.Value;

        // Only this host's measurements
        if (!Equals(dictionary.GetValueOrDefault(MetricsConstants.SourceKey), ServiceName)) return;

        _measurements.Enqueue((instrument.Name, value, dictionary));
    }

    public async ValueTask DisposeAsync()
    {
        _listener.Dispose();
        await _host.StopAsync();
        _host.Dispose();
    }

    private IActorRegistry theRegistry => _host.Services.GetRequiredService<IActorRegistry>();

    private Task sendAsync(object message) => _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
        .SendMessageAndWaitAsync(message);

    private (string Instrument, double Value, Dictionary<string, object?> Tags)[] measured(string instrument) =>
        _measurements.Where(x => x.Instrument == instrument).ToArray();

    private static object? tag((string, double, Dictionary<string, object?> Tags) measurement, string key) =>
        measurement.Tags.GetValueOrDefault(key);

    [Fact]
    public async Task the_actor_runtime_is_metered_by_alias_and_never_by_actor_id()
    {
        var id = Guid.NewGuid();
        var counter = new Uri($"actor://counter/{id}");
        await sendAsync(new StartCounter(id));
        await sendAsync(new Increment(id, 1));

        // An actor brought into memory, and the time its message waited in the mailbox
        measured(MetricsConstants.ActorActivations).ShouldContain(x => Equals(tag(x, MetricsConstants.ActorAliasKey), "counter"));
        measured(MetricsConstants.ActorMailboxWait).ShouldContain(x => Equals(tag(x, MetricsConstants.ActorAliasKey), "counter"));

        // The existing handling instruments carry the actor alias
        measured(MetricsConstants.ExecutionTime).ShouldContain(x => Equals(tag(x, MetricsConstants.ActorAliasKey), "counter"));
        measured(MetricsConstants.MessagesSucceeded).ShouldContain(x => Equals(tag(x, MetricsConstants.ActorAliasKey), "counter"));

        // Gauges: loaded actors per alias and topology, and the depth of each owned slot's mailboxes
        _listener.RecordObservableInstruments();
        measured(MetricsConstants.ActorsLoaded).ShouldContain(x =>
            Equals(tag(x, MetricsConstants.ActorAliasKey), "counter") && x.Value >= 1 &&
            Equals(tag(x, MetricsConstants.ActorTopologyKey), "metered"));
        measured(MetricsConstants.ActorMailboxDepth).Length.ShouldBe(2);

        // Passivated when asked to, then completed when stopped
        (await theRegistry.PassivateAsync(counter, TestContext.Current.CancellationToken)).Outcome.ShouldBe(ActorControlOutcome.Accepted);
        await Poll.UntilAsync(() => measured(MetricsConstants.ActorPassivations).Any(x =>
            Equals(tag(x, MetricsConstants.ActorPassivationReasonKey), ActorMetrics.Requested)));

        (await theRegistry.StopAsync(counter, TestContext.Current.CancellationToken)).Outcome.ShouldBe(ActorControlOutcome.Accepted);
        await Poll.UntilAsync(() => measured(MetricsConstants.ActorCompletions).Any(x =>
            Equals(tag(x, MetricsConstants.ActorAliasKey), "counter")));

        // Reminders fired, with how late they were
        var reminded = Guid.NewGuid();
        await _host.MessageBus().SendAsync(new StartPurgeable(reminded));
        await Poll.UntilAsync(() => measured(MetricsConstants.ActorRemindersFired).Any(x =>
            Equals(tag(x, MetricsConstants.ActorReminderKey), "tick")));
        measured(MetricsConstants.ActorReminderLateness).ShouldContain(x =>
            Equals(tag(x, MetricsConstants.ActorAliasKey), "purgeable"));

        // A step running, then ended by its transition
        var backfill = Guid.NewGuid();
        var backfillActor = new Uri($"actor://backfill/{backfill}");
        await sendAsync(new StartBackfill(backfill));
        await _host.MessageBus().SendAsync(new RunBackfill(backfill, 500));
        await Poll.UntilAsync(() => theRegistry.ProgressOf(backfillActor)?.Processed >= 2);

        _listener.RecordObservableInstruments();
        measured(MetricsConstants.ActorStepsRunning).ShouldContain(x =>
            Equals(tag(x, MetricsConstants.ActorAliasKey), "backfill") && x.Value == 1);

        await theRegistry.CancelStepAsync(backfillActor, TestContext.Current.CancellationToken);
        await Poll.UntilAsync(() => measured(MetricsConstants.ActorStepsEnded).Any(x =>
            Equals(tag(x, MetricsConstants.ActorStepTransitionKey), nameof(ActorProgressTransition.Cancelled))));

        // Never the actor id, or the tenant, in a metric tag
        foreach (var measurement in _measurements)
        {
            measurement.Tags.Keys.ShouldNotContain(WolverineTracing.ActorId);
            foreach (var value in measurement.Tags.Values.OfType<string>())
            {
                value.ShouldNotContain(id.ToString());
                value.ShouldNotContain(reminded.ToString());
                value.ShouldNotContain(backfill.ToString());
            }
        }
    }
}
