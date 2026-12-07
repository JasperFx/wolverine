using System.Collections.Concurrent;
using JasperFx;
using JasperFx.Core;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Transports;

namespace Wolverine.Actors;

/// <summary>
///     GH-6255 / decision A. One <c>actors://{topology}/{slot}</c> agent per slot of the actor topology, not one per
///     actor, so the leader's work grows with the slot count rather than the actor count. The node running a slot's
///     agent owns every actor in that slot.
/// </summary>
internal sealed class ActorSlotAgentFamily : IStaticAgentFamily
{
    public const string SchemeName = "actors";

    private readonly IWolverineRuntime _runtime;
    private readonly ConcurrentDictionary<Uri, ActorSlotAgent> _agents = new();

    public ActorSlotAgentFamily(IWolverineRuntime runtime)
    {
        _runtime = runtime;
    }

    public string Scheme => SchemeName;

    private ActorRuntime? actors => (_runtime as WolverineRuntime)?.Actors;

    public ValueTask<IReadOnlyList<Uri>> AllKnownAgentsAsync()
    {
        var uris = actors?.AllSlots().Select(x => x.AgentUri).ToArray() ?? [];
        return ValueTask.FromResult<IReadOnlyList<Uri>>(uris);
    }

    public ValueTask<IAgent> BuildAgentAsync(Uri uri, IWolverineRuntime wolverineRuntime)
    {
        var slot = actors?.AllSlots().FirstOrDefault(x => x.AgentUri == uri)
                   ?? throw new InvalidAgentException($"'{uri}' is not a known actor slot");

        var agent = _agents.GetOrAdd(uri, _ => new ActorSlotAgent(slot, _runtime));
        return ValueTask.FromResult<IAgent>(agent);
    }

    public ValueTask<IReadOnlyList<Uri>> SupportedAgentsAsync() => AllKnownAgentsAsync();

    public ValueTask EvaluateAssignmentsAsync(AssignmentGrid assignments)
    {
        assignments.DistributeEvenly(SchemeName);
        return ValueTask.CompletedTask;
    }
}

/// <summary>
///     GH-6255. Owns one actor slot on this node: listens to the slot's endpoint, keeps the slot's actors in memory,
///     and on stop drains the slot before forgetting them (decision C3)
/// </summary>
internal sealed class ActorSlotAgent : IAgent
{
    private readonly ActorSlot _slot;
    private readonly IWolverineRuntime _runtime;

    public ActorSlotAgent(ActorSlot slot, IWolverineRuntime runtime)
    {
        _slot = slot;
        _runtime = runtime;
        Uri = slot.AgentUri;
    }

    public Uri Uri { get; }

    public AgentStatus Status { get; private set; } = AgentStatus.Stopped;

    public string Description =>
        $"Actor slot {_slot.Index} of the '{_slot.Topology.Name}' actor topology ({_slot.Endpoint.Uri}): this node owns every actor placed in the slot, keeps them in memory and runs each one's mailbox.";

    internal ActorSlot Slot => _slot;

    private CancellationTokenSource? _cancellation;
    private Task? _background;

    /// <summary>
    ///     GH-6256. Completes once the slot's registered actors have been loaded into memory after it started
    /// </summary>
    internal Task Loaded { get; private set; } = Task.CompletedTask;

    private ActorRuntime actors => ((WolverineRuntime)_runtime).Actors!;

    // GH-6259. The node's own health check can restart a slot while an operator or the leader starts it too. Two starts
    // running together would each drop the actors the other just loaded, and could start the listener twice
    private readonly SemaphoreSlim _lifecycle = new(1, 1);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            if (Status == AgentStatus.Running) return;
            await startAsync(cancellationToken);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _lifecycle.WaitAsync(cancellationToken);
        try
        {
            if (Status == AgentStatus.Stopped) return;
            await stopAsync(cancellationToken);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private async Task startAsync(CancellationToken cancellationToken)
    {
        // Anything still in memory from an earlier ownership of this slot is stale by now
        _slot.DropAll();

        await _runtime.Endpoints.StartListenerAsync(_slot.Endpoint, cancellationToken);
        Status = AgentStatus.Running;

        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(_runtime.Cancellation);
        var token = _cancellation.Token;

        // GH-6256 / E2. Eager load in the background; a message for an actor not loaded yet loads it on the spot
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Loaded = loaded.Task;
        _background = Task.Run(async () =>
        {
            try
            {
                await loadRegisteredActorsAsync(token);
                await loadRemindersAsync(token);
            }
            finally
            {
                loaded.TrySetResult();
            }

            await Task.WhenAll(passivateIdleActorsAsync(token), fireRemindersAsync(token));
        }, CancellationToken.None);

        _runtime.Logger.LogInformation("Started actor slot {Slot} on node {Node}", Uri,
            _runtime.Options.Durability.AssignedNodeNumber);
    }

    private async Task stopAsync(CancellationToken cancellationToken)
    {
        if (_cancellation != null)
        {
            await _cancellation.CancelAsync();
        }

        if (_background != null)
        {
            try
            {
                await _background.WaitAsync(5.Seconds(), cancellationToken);
            }
            catch (Exception)
            {
                // It is cancelled, and anything it would still put in memory is refused once the slot drops its actors
            }
        }

        // 1. stop taking messages, 2. wait for the running handlers up to the drain timeout. A handler that outlives the
        // timeout fails the version check when it writes, and its message is retried on the slot's next owner
        await _runtime.Endpoints.StopListenerAsync(_slot.Endpoint, cancellationToken);

        // 3. forget every actor, 4. report the slot stopped
        _slot.DropAll();
        Status = AgentStatus.Stopped;

        _runtime.Logger.LogInformation("Stopped actor slot {Slot} on node {Node}", Uri,
            _runtime.Options.Durability.AssignedNodeNumber);
    }

    private async Task loadRegisteredActorsAsync(CancellationToken token)
    {
        var store = actors.Store;
        if (!store.Enabled) return;

        try
        {
            var aliases = actors.Types.Where(x => x.Topology == _slot.Topology).Select(x => x.Alias).ToArray();
            var rows = await store.LoadSlotAsync(aliases, _slot.Index, _slot.Topology.Slots.Length, ActorStatus.Active,
                token);

            var batchSize = Math.Max(1, actors.Options.LoadBatchSize);
            foreach (var batch in rows.Chunk(batchSize))
            {
                token.ThrowIfCancellationRequested();
                await Task.WhenAll(batch.Select(row => loadOneAsync(row, token)));
            }

            _runtime.Logger.LogDebug("Loaded {Count} registered actor(s) into actor slot {Slot}", rows.Count, Uri);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The slot stopped
        }
        catch (Exception e)
        {
            _runtime.Logger.LogError(e,
                "Could not load the registered actors of slot {Slot}; each one loads with its next message instead", Uri);
        }
    }

    private async Task loadOneAsync(ActorRecord row, CancellationToken token)
    {
        var type = actors.TypeForAlias(row.Alias);
        if (type?.Persistence == null) return;

        var activation = _slot.Activate(row.Uri);
        activation.IsRegistered = true;
        var stamp = activation.Stamp;

        var id = type.ParseId(row.Id);
        if (id == null) return;

        try
        {
            var instance = await type.Persistence.LoadActorAsync(_runtime, type.Type, id, row.TenantId, token);
            if (instance != null) activation.TryPreload(instance, stamp);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            _runtime.Logger.LogWarning(e, "Could not load actor {Actor}; it loads with its next message instead", row.Uri);
        }
    }

    // GH-6257. The slot's reminders come into memory with its actors, passivated actors' included
    private async Task loadRemindersAsync(CancellationToken token)
    {
        var store = actors.Store;
        if (!store.Enabled) return;

        try
        {
            var aliases = actors.Types.Where(x => x.Topology == _slot.Topology).Select(x => x.Alias).ToArray();
            var reminders = await store.LoadRemindersAsync(aliases, _slot.Index, _slot.Topology.Slots.Length, token);
            _slot.Reminders.Load(reminders);

            _runtime.Logger.LogDebug("Loaded {Count} actor reminder(s) into actor slot {Slot}", reminders.Count, Uri);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The slot stopped
        }
        catch (Exception e)
        {
            _runtime.Logger.LogError(e, "Could not load the actor reminders of slot {Slot}", Uri);
        }
    }

    private async Task fireRemindersAsync(CancellationToken token)
    {
        var polling = actors.Options.ReminderPollingTime;
        if (polling <= TimeSpan.Zero) return;

        using var timer = new PeriodicTimer(polling);
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                FireDueReminders(DateTimeOffset.UtcNow);
            }
        }
        catch (OperationCanceledException)
        {
            // The slot stopped
        }
    }

    /// <summary>
    ///     GH-6257. Deliver every reminder that has come due into its actor's mailbox. A reminder missed while nothing
    ///     ran is simply due, so it fires once, and its next occurrence is the first one after now
    /// </summary>
    internal int FireDueReminders(DateTimeOffset now)
    {
        var due = _slot.Reminders.TakeDue(now);
        var fired = 0;
        foreach (var reminder in due)
        {
            var envelope = ActorReminderTicks.Build((WolverineRuntime)_runtime, actors, _slot, reminder);
            if (envelope != null && _slot.Mailbox?.PostReminder(envelope) == true)
            {
                fired++;
                continue;
            }

            // Not deliverable now: try again later rather than every tick
            _slot.Reminders.Finished(reminder, now.Add(actors.Options.ReminderRetryDelay));
            if (envelope == null)
            {
                _runtime.Logger.LogWarning("Could not build the message of reminder {Reminder} of actor {Actor}",
                    reminder.Name, reminder.ActorUri);
            }
        }

        return fired;
    }

    private async Task passivateIdleActorsAsync(CancellationToken token)
    {
        var polling = actors.Options.PassivationPollingTime;
        if (polling <= TimeSpan.Zero) return;

        using var timer = new PeriodicTimer(polling);
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                await PassivateIdleActorsAsync(DateTimeOffset.UtcNow, token);
                await PurgeCompletedAsync(DateTimeOffset.UtcNow, token);
            }
        }
        catch (OperationCanceledException)
        {
            // The slot stopped
        }
    }

    /// <summary>
    ///     GH-5632. Each slot purges its own Completed registry rows once their retention ran out, so the work is spread
    ///     over the cluster with the slots and never done twice
    /// </summary>
    internal async Task<int> PurgeCompletedAsync(DateTimeOffset now, CancellationToken token)
    {
        if (!actors.Store.Enabled) return 0;

        try
        {
            var aliases = actors.Types.Where(x => x.Topology == _slot.Topology && x.KeepCompletedFor.HasValue)
                .Select(x => x.Alias).ToArray();
            if (aliases.Length == 0) return 0;

            var purged = await actors.Store.PurgeCompletedAsync(aliases, _slot.Index, _slot.Topology.Slots.Length, now,
                token);
            if (purged > 0)
            {
                _runtime.Logger.LogDebug("Purged {Count} completed actor(s) from slot {Slot}", purged, Uri);
            }

            return purged;
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            _runtime.Logger.LogWarning(e, "Could not purge the completed actors of slot {Slot}", Uri);
            return 0;
        }
    }

    /// <summary>
    ///     GH-6256 / E3. Drop from memory every actor idle longer than its type's idle timeout, and forget the empty
    ///     activations an earlier failure or completion left behind
    /// </summary>
    internal async Task PassivateIdleActorsAsync(DateTimeOffset now, CancellationToken token)
    {
        foreach (var activation in _slot.Activations.ToArray())
        {
            if (!activation.IsLoaded)
            {
                _slot.TryRemoveIdle(activation, false);
                continue;
            }

            var timeout = actors.TypeForAlias(activation.Alias)?.IdleTimeout;
            if (timeout == null || now - activation.LastActivity < timeout.Value) continue;

            if (!_slot.TryRemoveIdle(activation, true)) continue;

            try
            {
                if (actors.Store.Enabled)
                {
                    await actors.Store.SetStatusAsync(activation.ActorUri, ActorStatus.Passivated, now, token);
                }

                _runtime.Logger.LogDebug("Passivated idle actor {Actor}", activation.ActorUri);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                _runtime.Logger.LogWarning(e, "Could not mark passivated actor {Actor} in the actor registry",
                    activation.ActorUri);
            }
        }
    }

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        if (Status != AgentStatus.Running)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy($"Actor slot {Uri} is {Status}"));
        }

        var listener = _runtime.Endpoints.FindListeningAgent(_slot.Endpoint.Uri);
        return Task.FromResult(listener?.Status switch
        {
            ListeningStatus.TooBusy => HealthCheckResult.Degraded($"Actor slot {Uri} is too busy"),
            ListeningStatus.GloballyLatched => HealthCheckResult.Unhealthy($"Actor slot {Uri} is latched"),
            _ => HealthCheckResult.Healthy()
        });
    }
}
