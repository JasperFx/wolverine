using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.Runtime;
using Wolverine.Transports;

namespace Wolverine.Actors;

/// <summary>
///     GH-6256. The background work of one slot while this node owns it: the eager load of the slot's registered actors
///     and the passivation loop. Started when the slot's listener starts here (<see cref="ActorSlot.AcquiredAsync" />)
///     and stopped when this node gives the slot up (<see cref="ActorSlot.ReleasedAsync" />).
/// </summary>
internal sealed class ActorSlotOwnership
{
    private readonly ActorSlot _slot;
    private readonly WolverineRuntime _runtime;
    private readonly CancellationTokenSource _cancellation;
    private readonly Task _background;
    private readonly Task _fenceWatch;

    // GH-6945. Completes the first time the slot's listener may do the owner's work: at once with the fence off, and
    // once the listener holds its database lock with the fence on
    private readonly TaskCompletionSource _fenceAllows = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    ///     GH-6945. How often a slot reads its listener's database fence, with
    ///     the database queue fence on for the slot (<c>DurabilitySettings.FencesListenerOn</c>)
    /// </summary>
    internal static readonly TimeSpan FencePollingTime = 100.Milliseconds();

    private ActorSlotOwnership(ActorSlot slot, WolverineRuntime runtime)
    {
        _slot = slot;
        _runtime = runtime;
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(runtime.Cancellation);
        var token = _cancellation.Token;

        // GH-7109. Slots that start together, on one node or on many, each read at a moment of their own from here on
        _nextReload = slot.Clock.GetUtcNow() + reloadTime * (1 - Random.Shared.NextDouble());

        // GH-6945. Only with the fence on: with it off, nothing here changes how a slot behaves. GH-7056: on for a slot
        // on PostgreSQL, SQL Server, MySQL or Oracle queues in Balanced mode, unless the application turned it off
        if (runtime.Options.Durability.FencesListenerOn(slot.External))
        {
            _fenceWatch = Task.Run(() => watchFenceAsync(token), CancellationToken.None);
        }
        else
        {
            _fenceAllows.TrySetResult();
            _fenceWatch = Task.CompletedTask;
        }

        // GH-6256 / E2. Eager load in the background; a message for an actor not loaded yet loads it on the spot
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Loaded = loaded.Task;
        var pauses = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PausesLoaded = pauses.Task;
        var reminders = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        RemindersLoaded = reminders.Task;
        _background = Task.Run(async () =>
        {
            var remindersLoaded = true;
            try
            {
                // GH-6339. First, and quickly: the mailboxes wait for it
                try
                {
                    // GH-6945. Not before the slot's listener holds its database lock: until then another node may
                    // still own the slot as far as the database is concerned
                    await _fenceAllows.Task.WaitAsync(token);
                    await loadPausedActorsAsync(token);
                }
                finally
                {
                    pauses.TrySetResult();
                }

                // GH-6944. With the eager load off, every actor is loaded by its first message
                if (actors.Options.EagerLoad) await loadRegisteredActorsAsync(token);
                remindersLoaded = await tryLoadRemindersAsync(0, token);
            }
            finally
            {
                if (remindersLoaded) reminders.TrySetResult();
                loaded.TrySetResult();
            }

            await Task.WhenAll(passivateIdleActorsAsync(token), fireRemindersAsync(token), enforceLoadedLimitAsync(token),
                remindersLoaded ? Task.CompletedTask : keepLoadingRemindersAsync(reminders, token));
        }, CancellationToken.None);
    }

    public static ActorSlotOwnership Start(ActorSlot slot, WolverineRuntime runtime) => new(slot, runtime);

    /// <summary>
    ///     GH-6339. Completes once the slot's paused actors are marked paused
    /// </summary>
    public Task PausesLoaded { get; }

    // GH-6339. The pause is recorded on the registry row, so this node holds an actor the last owner held. GH-7127: until the
    // rows are read the slot's mailboxes wait, so a failed read is tried again, as the reminders are (GH-7111), for as long
    // as the slot is this node's. Before, the slot went on without them, and a paused or parked actor handled its messages
    private async Task loadPausedActorsAsync(CancellationToken token)
    {
        if (!actors.Store.Enabled) return;

        for (var failures = 0; ; failures++)
        {
            try
            {
                // Read anew on every attempt, as the reminders' attempts do
                await markPausedActorsAsync(actors.Store, token);
                if (failures > 0)
                {
                    _runtime.Logger.LogInformation(
                        "Read the paused actors of slot {Slot} after {Failures} failed attempt(s). Its mailboxes go on",
                        _slot.External.Uri, failures);
                }

                return;
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                givenUpWithoutPauses();
                return;
            }
            catch (Exception e)
            {
                // Once, however long the message store stays away
                if (failures == 0)
                {
                    _runtime.Logger.LogError(e,
                        "Could not read the paused actors of slot {Slot}. Its mailboxes wait until they are read; trying again until they are",
                        _slot.External.Uri);
                }
                else
                {
                    _runtime.Logger.LogDebug(e, "Could not read the paused actors of slot {Slot} after {Failures} failed attempts",
                        _slot.External.Uri, failures + 1);
                }
            }

            try
            {
                await Task.Delay(ReminderLoadDelay(failures + 1), token);
            }
            catch (OperationCanceledException)
            {
                givenUpWithoutPauses();
                return;
            }
        }
    }

    // GH-7127. The slot stops before it ever knew which of its actors are paused. Its mailboxes go on once the pauses count
    // as loaded, and the stop's drain would let them run what they hold, a paused actor's messages too. So every mailbox is
    // held, as without the database fence (GH-6945), and the drain hands what they hold back to the inbox
    private void givenUpWithoutPauses()
    {
        _slot.FenceLost();
        _runtime.Logger.LogInformation(
            "Actor slot {Slot} stops without having read its paused actors, so its mailboxes hand back what they hold",
            _slot.External.Uri);
    }

    private async Task markPausedActorsAsync(IActorStore store, CancellationToken token)
    {
        var aliases = actors.Types.Where(x => x.Topology == _slot.Topology).Select(x => x.Alias).ToArray();
        var rows = await store.LoadSlotAsync(aliases, _slot.Index, _slot.Topology.Slots.Length, ActorStatus.Paused,
            token);

        foreach (var row in rows)
        {
            // GH-6943. A parked actor stays parked on the slot's next owner
            var activation = row.IsParked
                ? _slot.Park(row.Uri, row.PausedReason ?? "Parked")
                : _slot.Pause(row.Uri, row.PausedReason);
            activation.IsRegistered = true;
        }
    }

    /// <summary>
    ///     GH-7105. This node was out of touch for a while and still owns the slot, but another node may have owned it in
    ///     between: read what the slot keeps in memory besides its actors again. The actors were forgotten, and each one loads
    ///     with its next message. Throws when it cannot be read, and the slot stays held
    /// </summary>
    internal async Task ReloadAsync(CancellationToken token)
    {
        var store = actors.Store;
        if (!store.Enabled) return;

        // The slot may have been given to this node only just now
        await Loaded.WaitAsync(token);
        await markPausedActorsAsync(store, token);

        // GH-7111. The slot never read them in the first place, and keeps trying to
        if (!RemindersLoaded.IsCompleted) return;

        var aliases = actors.Types.Where(x => x.Topology == _slot.Topology).Select(x => x.Alias).ToArray();
        int? different = null;
        while (different == null && !_cancellation.IsCancellationRequested)
        {
            // Null when the slot began to read them again for its own reasons (GH-7109) meanwhile
            var reading = _slot.Reminders.BeginReload(TimeSpan.Zero);
            try
            {
                different = _slot.Reminders.Reload(reading,
                    await store.LoadRemindersAsync(aliases, _slot.Index, _slot.Topology.Slots.Length, token),
                    store.ReminderDueTolerance);
            }
            finally
            {
                _slot.Reminders.EndReload(reading);
            }
        }
    }

    /// <summary>
    ///     Completes once the slot's registered actors have been loaded into memory. Also when they, or the slot's
    ///     reminders, could not be read: an actor is then loaded by its next message, and the reminders are read again until
    ///     they can be (GH-7111)
    /// </summary>
    public Task Loaded { get; }

    /// <summary>
    ///     GH-7111. Completes once the slot has read its reminders, however many attempts that took, or has been given up
    /// </summary>
    internal Task RemindersLoaded { get; }

    private ActorRuntime actors => ((ActorRuntime)_runtime.Actors!);

    /// <summary>
    ///     GH-6945. Follows the slot listener's database fence. While the listener is without its lock (lost, or not
    ///     taken yet) another session may hold it, and with it the slot, so the slot holds its mailboxes and keeps no
    ///     actor in memory until it has the lock again. Read on a short timer: the fence has no event to wait on
    /// </summary>
    private async Task watchFenceAsync(CancellationToken token)
    {
        var fencedOut = false;
        try
        {
            while (!token.IsCancellationRequested)
            {
                // A slot can start a moment before its listener is registered. With the fence on, no listener yet means
                // no lock yet: reading it as NotFenced loaded the slot's actors here while the old owner still held the
                // lock, until the next read found the listener Waiting (GH-6945, "A hung owner of an actor slot"). A slot
                // this node owned before is the same: its agent is still registered, and has no listener until it has
                // been built again. Only before the first lock: later on, back pressure and a pause take the listener
                // away from a slot that has to go on working through its mailboxes
                var agent = _runtime.Endpoints.FindListeningAgent(_slot.External.Uri);
                var notBuiltYet = agent is ListeningAgent { Listener: null } && !_fenceAllows.Task.IsCompleted;
                var status = agent == null || notBuiltYet ? ListenerFenceStatus.Waiting : agent.FenceStatus;

                if (status.AllowsExclusiveWork())
                {
                    if (fencedOut)
                    {
                        fencedOut = false;
                        _slot.FenceRegained();
                        _runtime.Logger.LogInformation(
                            "Actor slot {Slot} holds its database lock again. Its mailboxes go on", _slot.External.Uri);
                    }

                    _fenceAllows.TrySetResult();
                }
                else if (!fencedOut)
                {
                    fencedOut = true;
                    _slot.FenceLost();

                    if (status == ListenerFenceStatus.Lost)
                    {
                        _runtime.Logger.LogWarning(
                            "Actor slot {Slot} lost its database lock. It holds its mailboxes and keeps no actor in memory until it gets the lock back",
                            _slot.External.Uri);
                    }
                }

                await Task.Delay(FencePollingTime, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The slot moved on
        }
        catch (Exception e)
        {
            _runtime.Logger.LogError(e, "Error following the database fence of actor slot {Slot}", _slot.External.Uri);
        }
    }

    public async Task StopAsync()
    {
        await _cancellation.CancelAsync();

        try
        {
            await _fenceWatch.WaitAsync(5.Seconds());
        }
        catch (Exception)
        {
            // Cancelled
        }

        try
        {
            await _background.WaitAsync(5.Seconds());
        }
        catch (Exception)
        {
            // It is cancelled, and anything it would still put in memory is refused once the slot drops its actors
        }

        _cancellation.Dispose();
    }

    private async Task loadRegisteredActorsAsync(CancellationToken token)
    {
        var store = actors.Store;
        if (!store.Enabled) return;

        try
        {
            var aliases = actors.Types.Where(x => x.Topology == _slot.Topology).Select(x => x.Alias).ToArray();

            // GH-6944. With a limit on loaded actors, only the most recently active ones up to the limit
            var rows = _slot.Topology.MaxLoadedActorsPerSlot is { } limit
                ? await store.LoadMostRecentInSlotAsync(aliases, _slot.Index, _slot.Topology.Slots.Length,
                    ActorStatus.Active, limit, token)
                : await store.LoadSlotAsync(aliases, _slot.Index, _slot.Topology.Slots.Length, ActorStatus.Active,
                    token);

            var batchSize = Math.Max(1, actors.Options.LoadBatchSize);
            foreach (var batch in rows.Chunk(batchSize))
            {
                token.ThrowIfCancellationRequested();
                await Task.WhenAll(batch.Select(row => loadOneAsync(row, token)));
            }

            _runtime.Logger.LogDebug("Loaded {Count} registered actor(s) into actor slot {Slot}", rows.Count,
                _slot.External.Uri);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The slot moved on
        }
        catch (Exception e)
        {
            _runtime.Logger.LogError(e,
                "Could not load the registered actors of slot {Slot}; each one loads with its next message instead",
                _slot.External.Uri);
        }
    }

    private async Task loadOneAsync(ActorRecord row, CancellationToken token)
    {
        var type = actors.TypeForAlias(row.Alias);
        if (type?.Persistence == null) return;

        var activation = _slot.Activate(row.Uri);
        activation.IsRegistered = true;
        var stamp = activation.Stamp;

        // GH-6258 / C4. An event-sourced actor is held in memory with the stream version it reflects, which only the
        // event store's write cache knows, so it is loaded by its first message rather than eagerly
        if (type.Type.IsAssignableTo(typeof(EventSourcedActor))) return;

        var id = type.ParseId(row.Id);
        if (id == null) return;

        try
        {
            var instance = await type.Persistence.LoadActorAsync(_runtime, type.Type, id, row.TenantId, token);
            if (instance != null) activation.TryPreload(instance, stamp);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            actors.Metrics.LoadFailed(row.Alias, e);
            _runtime.Logger.LogWarning(e, "Could not load actor {Actor}; it loads with its next message instead", row.Uri);
        }
    }

    // GH-6257. The slot's reminders come into memory with its actors, passivated actors' included. True when they did, or
    // when the slot moved on and there is nothing left to do. GH-7111: after a failure the slot goes on without ending the
    // load, so that whatever changes a reminder before a later attempt succeeds still wins over what that attempt reads
    private async Task<bool> tryLoadRemindersAsync(int failures, CancellationToken token)
    {
        var store = actors.Store;
        if (!store.Enabled)
        {
            _slot.Reminders.EndLoad();
            return true;
        }

        try
        {
            var aliases = actors.Types.Where(x => x.Topology == _slot.Topology).Select(x => x.Alias).ToArray();
            while (true)
            {
                // The slot is cleared when the message storage is, and rows read before that are gone. And a read that
                // comes back after this node gave the slot up, and maybe took it again, is no longer this slot's
                var generation = _slot.Generation;
                var reminders = await store.LoadRemindersAsync(aliases, _slot.Index, _slot.Topology.Slots.Length, token);
                if (_slot.Reminders.Load(reminders, () => !token.IsCancellationRequested && _slot.Generation == generation))
                {
                    if (failures == 0)
                    {
                        _runtime.Logger.LogDebug("Loaded {Count} actor reminder(s) into actor slot {Slot}", reminders.Count,
                            _slot.External.Uri);
                    }
                    else
                    {
                        _runtime.Logger.LogInformation(
                            "Loaded {Count} actor reminder(s) into actor slot {Slot} after {Failures} failed attempt(s)",
                            reminders.Count, _slot.External.Uri, failures);
                    }

                    return true;
                }

                token.ThrowIfCancellationRequested();
            }
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            // The slot moved on
            return true;
        }
        catch (Exception e)
        {
            // Once, however long the message store stays away
            if (failures == 0)
            {
                _runtime.Logger.LogError(e,
                    "Could not load the actor reminders of slot {Slot}. They do not fire until they are loaded; trying again until they are",
                    _slot.External.Uri);
            }
            else
            {
                _runtime.Logger.LogDebug(e, "Could not load the actor reminders of slot {Slot} after {Failures} failed attempts",
                    _slot.External.Uri, failures + 1);
            }

            return false;
        }
    }

    /// <summary>
    ///     GH-7111. How long a slot that could not read its reminders waits before it tries again: half a second after the
    ///     first failure, twice as long after each one that follows, and never more than 30 seconds
    /// </summary>
    internal static TimeSpan ReminderLoadDelay(int failures)
    {
        // 500 ms * 2^6 is past the limit already
        var delay = 500.Milliseconds() * Math.Pow(2, Math.Clamp(failures - 1, 0, 6));
        return delay < 30.Seconds() ? delay : 30.Seconds();
    }

    // GH-7111. A slot reads its reminders only once, when it starts. Had it given up after a failure, none of its reminders
    // would fire until the slot moved or the node restarted
    private async Task keepLoadingRemindersAsync(TaskCompletionSource loaded, CancellationToken token)
    {
        try
        {
            var failures = 1;
            do
            {
                await Task.Delay(ReminderLoadDelay(failures), token);
            } while (!await tryLoadRemindersAsync(failures++, token));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The slot moved on
        }
        finally
        {
            loaded.TrySetResult();
        }
    }

    // GH-7109. When the slot reads its reminders again, on the application's clock
    private DateTimeOffset _nextReload;

    internal DateTimeOffset NextReload => _nextReload;

    // Whether the last attempt to read the reminders again failed: a message store that is away is logged once
    private bool _reloadFailed;

    private TimeSpan reloadTime => actors.Options.ReminderReloadTime switch
    {
        var time when time <= TimeSpan.Zero => TimeSpan.Zero,
        var time when time > 365.Days() => 365.Days(),
        var time => time
    };

    /// <summary>
    ///     GH-7121. How far ahead a slot that reads its reminders again reads, from <paramref name="now" /> on the
    ///     application's clock: two reload intervals, or one and a poll when a poll is the longer. The next read starts an
    ///     interval from now, at the first poll after that, so a reminder due before then is in memory in time, and one more
    ///     interval covers a read that takes a while or fails. Anything near the far end is that far from coming due, so
    ///     the next read puts right whatever a store rounded off there. The window is measured on the application's clock
    ///     of the node that reads, which is also the clock the reminders fire by, never on the database's. It has no start:
    ///     an overdue reminder, such as one written by a node whose clock is behind, is always read
    /// </summary>
    internal static DateTimeOffset ReminderReloadDueBy(DateTimeOffset now, TimeSpan interval, TimeSpan polling)
    {
        var ahead = interval + (polling > interval ? polling : interval);
        return now < DateTimeOffset.MaxValue - ahead ? now + ahead : DateTimeOffset.MaxValue;
    }

    /// <summary>
    ///     GH-7109. Read the slot's reminders from the message store again when it is time to, and take over what another
    ///     writer changed. Asked at every poll, one call at a time. False when it was not time yet. Never throws: a slot
    ///     that cannot read them goes on with the ones it holds
    /// </summary>
    internal async Task<bool> ReloadRemindersIfDueAsync(CancellationToken token)
    {
        var interval = reloadTime;
        if (interval == TimeSpan.Zero || !actors.Store.Enabled || !RemindersLoaded.IsCompleted) return false;

        // A clock that was set back does not put it off for longer than the interval
        var now = _slot.Clock.GetUtcNow();
        if (_nextReload > now + interval) _nextReload = now + interval;
        if (now < _nextReload) return false;

        _nextReload = now + interval;
        var reading = _slot.Reminders.BeginReload();
        try
        {
            // GH-7121. Only the reminders due soon: the slot took over all of them when it started, and holds on to the
            // ones due later until they are due soon too
            var dueBy = ReminderReloadDueBy(now, interval, actors.Options.ReminderPollingTime);
            var aliases = actors.Types.Where(x => x.Topology == _slot.Topology).Select(x => x.Alias).ToArray();
            var stored = await actors.Store.LoadRemindersDueByAsync(aliases, _slot.Index, _slot.Topology.Slots.Length,
                dueBy, token);
            token.ThrowIfCancellationRequested();

            var different = _slot.Reminders.Reload(reading, stored, actors.Store.ReminderDueTolerance, dueBy);
            _reloadFailed = false;

            if (different > 0)
            {
                _runtime.Logger.LogDebug(
                    "Found {Count} actor reminder(s) of slot {Slot} that another writer added, moved or deleted", different,
                    _slot.External.Uri);
            }
        }
        catch (Exception e)
        {
            _slot.Reminders.EndReload(reading);
            if (!token.IsCancellationRequested && !_reloadFailed)
            {
                _reloadFailed = true;
                _runtime.Logger.LogWarning(e,
                    "Could not read the actor reminders of slot {Slot} again. It goes on with the ones it has, and tries again every {Interval}",
                    _slot.External.Uri, interval);
            }
        }

        return true;
    }

    private async Task fireRemindersAsync(CancellationToken token)
    {
        // GH-7109. Beside the polls, so reading a slot with many reminders does not hold up the ones that are due
        var reloading = Task.CompletedTask;

        var polling = actors.Options.ReminderPollingTime;
        if (polling <= TimeSpan.Zero) return;

        // GH-6410. The poll runs on real time, like the scheduled message pollers, and judges what is due on the
        // application's clock, so a test clock moved forward is noticed at the next poll
        using var timer = new PeriodicTimer(polling);
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                if (reloading.IsCompleted) reloading = ReloadRemindersIfDueAsync(token);

                FireDueReminders(_slot.Clock.GetUtcNow());
            }
        }
        catch (OperationCanceledException)
        {
            // The slot moved on
        }

        await reloading;
    }

    /// <summary>
    ///     GH-6257. Deliver every reminder that has come due into its actor's mailbox. A reminder missed while nothing
    ///     ran is simply due, so it fires once, and its next occurrence is the first one after now
    /// </summary>
    internal int FireDueReminders(DateTimeOffset now)
    {
        // GH-7105. They stay due, and go out once this node knows the slot is still its own
        if (_slot.IsOutOfTouch) return 0;

        var due = _slot.Reminders.TakeDue(now, actors.Options.MaxRemindersPerPoll);
        var fired = 0;

        foreach (var reminder in due)
        {
            // GH-6339. A paused actor's reminder waits, and fires once when the actor is resumed
            if (_slot.TryFind(reminder.ActorUri, out var target) && target.IsPaused)
            {
                _slot.Reminders.Release(reminder);
                continue;
            }

            // GH-6948. Ended, or later than its delivery window: skipped, not fired
            if (reminder.ShouldSkipAt(now))
            {
                skip(reminder, now);
                continue;
            }

            var envelope = ActorReminderTicks.Build(_runtime, actors, _slot, reminder);
            if (envelope != null && _slot.Mailbox?.PostReminder(envelope) == true)
            {
                fired++;
                actors.Metrics.ReminderFired(reminder, reminder.NextDue, now);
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

    /// <summary>
    ///     GH-7112. How long a skipped occurrence that is being saved counts as a reminder in flight. The write itself is not
    ///     bounded by this
    /// </summary>
    internal static readonly TimeSpan SkippedSaveLimit = 5.Seconds();

    // GH-6948. The skipped occurrence is gone from memory at once, and from the message store right after. GH-7112: until
    // that is done, or the actor's reminders have been read again because another node was first, it counts as in flight, so
    // a test that lets time pass finds the stored reminder moved on
    private void skip(ActorReminder reminder, DateTimeOffset now)
    {
        var next = reminder.Policy?.Until is { } until && now > until ? null : reminder.Skipped(now);
        var saving = actors.Store.Enabled;
        if (!_slot.Reminders.ReplaceSkipped(reminder, next, saving)) return;

        _runtime.Logger.LogDebug("Skipped the occurrence of reminder {Reminder} of actor {Actor} due at {Due}",
            reminder.Name, reminder.ActorUri, reminder.DueAt);

        if (!saving) return;

        // Only if the stored reminder is still at the skipped occurrence: another node that owns the slot at the same time
        // may have moved it on, and this write must not set it back
        var change = (next == null
            ? ActorReminderChange.Delete(reminder.ActorUri, reminder.Name)
            : ActorReminderChange.Replace(next)) with { IfStillDueAt = reminder.NextDue };

        var generation = _slot.Generation;
        var save = Task.Run(async () =>
        {
            try
            {
                await actors.Store.ApplyReminderChangesAsync([change], _runtime.Cancellation);
            }
            catch (StaleActorReminderException)
            {
                await actors.RefreshRemindersAsync(_slot, reminder.ActorUri,
                    () => _slot.Generation == generation, _runtime.Cancellation);
            }
            catch (Exception e) when (!_runtime.Cancellation.IsCancellationRequested)
            {
                _runtime.Logger.LogWarning(e,
                    "Could not save the skipped occurrence of reminder {Reminder} of actor {Actor}; it is skipped again when found",
                    reminder.Name, reminder.ActorUri);
            }
        });

        // On real time: a test's clock does not move while the test waits for this
        _ = _slot.Reminders.SavedAsync(save, SkippedSaveLimit, TimeProvider.System);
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
                // GH-6821. Idle passivation and the completed purge judge time on the application's clock, the one
                // that stamps LastActivity and keep_until
                var now = actors.Clock.GetUtcNow();
                await PassivateIdleActorsAsync(now, token);
                await PurgeCompletedAsync(now, token);
            }
        }
        catch (OperationCanceledException)
        {
            // The slot moved on
        }
    }

    // GH-6944. Raised when an actor becomes resident in a slot with a limit on loaded actors
    private readonly SemaphoreSlim _limitCheck = new(0, 1);

    /// <summary>
    ///     GH-6944. Ask for the slot's limit on loaded actors to be checked soon. Cheap and never blocks, so an actor
    ///     becoming resident can call it under its own lock
    /// </summary>
    internal void RequestLimitCheck()
    {
        try
        {
            if (_limitCheck.CurrentCount == 0) _limitCheck.Release();
        }
        catch (SemaphoreFullException)
        {
            // A check is already asked for
        }
        catch (ObjectDisposedException)
        {
            // The slot moved on
        }
    }

    private async Task enforceLoadedLimitAsync(CancellationToken token)
    {
        if (_slot.Topology.MaxLoadedActorsPerSlot == null) return;

        try
        {
            while (!token.IsCancellationRequested)
            {
                // Checked when an actor becomes resident, and on the passivation poll as well
                var polling = actors.Options.PassivationPollingTime;
                if (polling > TimeSpan.Zero)
                {
                    await _limitCheck.WaitAsync(polling, token);
                }
                else
                {
                    await _limitCheck.WaitAsync(token);
                }

                await EnforceLoadedLimitAsync(actors.Clock.GetUtcNow(), token);
            }
        }
        catch (OperationCanceledException)
        {
            // The slot moved on
        }
    }

    /// <summary>
    ///     GH-6944. Drop the actors that have gone longest without a message until the slot is back at its limit. An actor
    ///     that is running, has messages waiting or is paused is never dropped, so a slot whose every actor is busy stays
    ///     over its limit until some of them are idle
    /// </summary>
    internal async Task<int> EnforceLoadedLimitAsync(DateTimeOffset now, CancellationToken token)
    {
        if (_slot.Topology.MaxLoadedActorsPerSlot is not { } limit) return 0;

        var loaded = _slot.Activations.Where(x => x.IsLoaded).ToArray();
        var over = loaded.Length - limit;
        if (over <= 0) return 0;

        var dropped = 0;
        foreach (var activation in loaded
                     .Where(x => !x.IsPaused && !x.IsRunning && x.QueueCount == 0)
                     .OrderBy(x => x.LastActivity))
        {
            if (dropped >= over) break;

            // Checked again under the activation's lock: a message may have arrived since. GH-6957: an actor with an
            // OnPassivating method is passivated in a turn of its own
            if (!await _slot.TryPassivateIdleAsync(activation, () => afterPassivatedAsync(activation, ActorMetrics.Limit, now, token),
                    token))
            {
                continue;
            }

            dropped++;

            _runtime.Logger.LogDebug("Passivated actor {Actor}: slot {Slot} is over its limit of {Limit} loaded actors",
                activation.ActorUri, _slot.External.Uri, limit);
        }

        return dropped;
    }

    // What follows an actor leaving memory for being idle or over the slot's limit: the metric, and its registry row
    private async Task afterPassivatedAsync(ActorActivation activation, string cause, DateTimeOffset now,
        CancellationToken token)
    {
        actors.Metrics.Passivated(activation.Alias, cause);

        try
        {
            if (actors.Store.Enabled)
            {
                await actors.Store.SetStatusAsync(activation.ActorUri, ActorStatus.Passivated, now, token);
            }
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            _runtime.Logger.LogWarning(e, "Could not mark passivated actor {Actor} in the actor registry",
                activation.ActorUri);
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
                _runtime.Logger.LogDebug("Purged {Count} completed actor(s) from slot {Slot}", purged, _slot.External.Uri);
            }

            return purged;
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            _runtime.Logger.LogWarning(e, "Could not purge the completed actors of slot {Slot}", _slot.External.Uri);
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
            // GH-6339. A paused actor stays in memory, or its pause and its held messages would be forgotten
            if (activation.IsPaused) continue;

            if (!activation.IsLoaded)
            {
                _slot.TryRemoveIdle(activation, false);
                continue;
            }

            var timeout = actors.TypeForAlias(activation.Alias)?.IdleTimeout;
            if (timeout == null || now - activation.LastActivity < timeout.Value) continue;

            // GH-6343 for the metric. GH-6957: an actor with an OnPassivating method is passivated in a turn of its own
            if (!await _slot.TryPassivateIdleAsync(activation, () => afterPassivatedAsync(activation, ActorMetrics.Idle, now, token),
                    token))
            {
                continue;
            }

            _runtime.Logger.LogDebug("Passivated idle actor {Actor}", activation.ActorUri);
        }
    }
}
