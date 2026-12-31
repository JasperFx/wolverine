using Wolverine.Runtime;
using Wolverine.Transports;

namespace Wolverine.Actors;

/// <summary>
///     GH-6257. The reminders of one slot's actors, held in memory by the node that owns the slot. Loaded with the slot's
///     actors and kept current by the messages that change them; a reminder that comes due is delivered from here into
///     its actor's mailbox, so it puts no load on the scheduled message poller and always fires on the actor's node.
/// </summary>
internal sealed class ActorSlotReminders
{
    private readonly object _locker = new();
    private readonly Dictionary<(string Uri, string Name), Entry> _entries = new();
    private readonly Func<DateTimeOffset> _now;

    /// <param name="now">The application's clock</param>
    public ActorSlotReminders(Func<DateTimeOffset> now)
    {
        _now = now;
    }

    private sealed class Entry
    {
        public Entry(ActorReminder reminder, DateTimeOffset? changedAt = null)
        {
            Reminder = reminder;
            ChangedAt = changedAt;
        }

        public ActorReminder Reminder { get; }

        // GH-7109. When this node put the reminder here, or null for one read from the message store
        public DateTimeOffset? ChangedAt { get; }
        public bool InFlight { get; set; }
        public DateTimeOffset? RetryAt { get; set; }

        // GH-6948. With the reminder's jitter
        public DateTimeOffset DueAt => RetryAt ?? Reminder.DueAt;
    }

    public int Count
    {
        get
        {
            lock (_locker) return _entries.Count;
        }
    }

    // What changed while the slot's reminders are being read from the message store. Null while they are not. Under
    // _locker
    private ChangedWhileLoading? _changed;

    /// <summary>
    ///     GH-7109. How long a change this node made to a reminder is trusted over what the message store says. The slot's
    ///     memory can be ahead of the store for a moment: a skipped occurrence is saved in the background, the rows of a
    ///     completed actor or a purged tenant are deleted right after, and a store can be slow to show what was written
    /// </summary>
    internal static readonly TimeSpan TrustedFor = TimeSpan.FromSeconds(30);

    // GH-7109. The removals of the last TrustedFor, oldest first. A reminder that was changed carries its time itself.
    // Under _locker
    private readonly Queue<(DateTimeOffset At, string? Uri, string? Name, string? Tenant)> _removed = new();

    private void removed(string? uri, string? name, string? tenant)
    {
        var now = _now();
        forgetOldRemovals(now);
        _removed.Enqueue((now, uri, name, tenant));
    }

    private void forgetOldRemovals(DateTimeOffset now)
    {
        while (_removed.TryPeek(out var oldest) && oldest.At < now - TrustedFor) _removed.Dequeue();
    }

    internal sealed class ChangedWhileLoading
    {
        public readonly HashSet<(string Uri, string Name)> Reminders = [];
        public readonly HashSet<string> Actors = [];
        public readonly HashSet<string> Tenants = [];

        public bool Covers(ActorReminder read) => Reminders.Contains((read.ActorUri, read.Name)) ||
                                                  Actors.Contains(read.ActorUri) ||
                                                  (read.TenantId != null && Tenants.Contains(read.TenantId));
    }

    /// <summary>
    ///     The slot is starting, and <see cref="Load" /> follows once its reminders are read. A message can change a
    ///     reminder in between, and the rows read may be from before that change, so what changes from here on wins over
    ///     what is read
    /// </summary>
    public void BeginLoad()
    {
        lock (_locker)
        {
            _entries.Clear();
            _changed = new ChangedWhileLoading();
        }
    }

    /// <summary>
    ///     Take over the reminders read from the message store, unless <paramref name="stillApplies" />, asked under the
    ///     lock, says no: the slot moved on, or was cleared, since they were read. False when it did
    /// </summary>
    public bool Load(IEnumerable<ActorReminder> reminders, Func<bool>? stillApplies = null)
    {
        lock (_locker)
        {
            if (stillApplies != null && !stillApplies()) return false;

            var changed = _changed;
            _changed = null;
            if (changed == null) _entries.Clear();

            foreach (var reminder in reminders)
            {
                if (changed != null && changed.Covers(reminder)) continue;
                _entries[(reminder.ActorUri, reminder.Name)] = new Entry(reminder);
            }

            return true;
        }
    }

    /// <summary>
    ///     GH-7109. The owner of the slot is about to read all of its reminders again, while it goes on working with the
    ///     ones it holds. Pass what this returns to <see cref="Reload" />, or to <see cref="EndReload" /> when they could not
    ///     be read. What this node changes until then, or changed so shortly before that the store may not have it yet, wins
    ///     over what is read
    /// </summary>
    /// <param name="trustedFor">
    ///     How recent a change of this node has to be to win, <see cref="TrustedFor" /> by default. GH-7105: zero after this
    ///     node was out of touch, when another owner may have changed the same reminder since
    /// </param>
    public ChangedWhileLoading BeginReload(TimeSpan? trustedFor = null)
    {
        lock (_locker)
        {
            var now = _now();
            var trustedSince = now - (trustedFor ?? TrustedFor);
            var changed = new ChangedWhileLoading();

            forgetOldRemovals(now);
            foreach (var (at, uri, name, tenant) in _removed)
            {
                if (at < trustedSince) continue;

                if (tenant != null) changed.Tenants.Add(tenant);
                else if (name != null) changed.Reminders.Add((uri!, name));
                else changed.Actors.Add(uri!);
            }

            foreach (var (key, entry) in _entries)
            {
                if (entry.ChangedAt >= trustedSince) changed.Reminders.Add(key);
            }

            return _changed = changed;
        }
    }

    /// <summary>
    ///     GH-7109. Make the reminders read from the message store the ones this slot holds: another writer may have added,
    ///     moved or deleted some. A reminder that is still at the same occurrence is left alone, with its retry time and a
    ///     delivery that is on its way, as <see cref="Refresh" /> does. How many reminders were different, or null, and
    ///     nothing changes, when the slot was given up, cleared or started again since <paramref name="reading" /> began.
    ///     GH-7121: <paramref name="dueBy" /> says <paramref name="stored" /> holds only the reminders due by then. One this
    ///     slot holds that is due later and did not come back is kept, because it was not asked for. One due by then that
    ///     did not come back was deleted, or moved later, and is dropped: it comes back with a later read once it is due
    ///     soon. A store keeps due times to within <paramref name="dueTolerance" />, so one held right at the edge is kept
    /// </summary>
    public int? Reload(ChangedWhileLoading reading, IReadOnlyList<ActorReminder> stored, TimeSpan? dueTolerance = null,
        DateTimeOffset? dueBy = null)
    {
        var names = stored.Select(x => (x.ActorUri, x.Name)).ToHashSet();
        var askedFor = dueBy - (dueTolerance ?? ActorReminderChange.DueTolerance);
        lock (_locker)
        {
            if (!ReferenceEquals(_changed, reading)) return null;
            _changed = null;

            var gone = _entries.Where(x => (askedFor == null || x.Value.Reminder.NextDue <= askedFor) &&
                                           !names.Contains(x.Key) && !reading.Covers(x.Value.Reminder))
                .Select(x => x.Key).ToArray();
            foreach (var key in gone) _entries.Remove(key);

            var different = gone.Length;
            foreach (var reminder in stored)
            {
                if (reading.Covers(reminder)) continue;

                var key = (reminder.ActorUri, reminder.Name);
                if (_entries.TryGetValue(key, out var entry) && isSame(entry.Reminder, reminder, dueTolerance)) continue;

                _entries[key] = new Entry(reminder);
                different++;
            }

            return different;
        }
    }

    /// <summary>
    ///     GH-7109. The reminders could not be read again. The slot keeps the ones it holds
    /// </summary>
    public void EndReload(ChangedWhileLoading reading)
    {
        lock (_locker)
        {
            if (ReferenceEquals(_changed, reading)) _changed = null;
        }
    }

    /// <summary>
    ///     The slot will not read its reminders, so there is nothing to guard against. Not for a read that failed and is
    ///     tried again (GH-7111): what changes until it succeeds has to win over it too
    /// </summary>
    public void EndLoad()
    {
        lock (_locker) _changed = null;
    }

    /// <summary>
    ///     Make this slot's reminders of one actor the ones <paramref name="stored" /> in the message store, after another
    ///     writer may have changed them, unless <paramref name="stillApplies" />, asked under the lock, says no. A reminder
    ///     that is still at the same occurrence is left alone, with its retry time and a delivery that is on its way. A
    ///     store that rounds due times off says by how much in <paramref name="dueTolerance" />
    /// </summary>
    public bool Refresh(string actorUri, IReadOnlyList<ActorReminder> stored, Func<bool> stillApplies,
        TimeSpan? dueTolerance = null)
    {
        lock (_locker)
        {
            if (!stillApplies()) return false;

            // The slot may still be reading all of its reminders, from before this
            _changed?.Actors.Add(actorUri);

            foreach (var key in _entries.Keys.Where(x => x.Uri == actorUri && stored.All(s => s.Name != x.Name)).ToArray())
            {
                _entries.Remove(key);
            }

            foreach (var reminder in stored)
            {
                if (_entries.TryGetValue((actorUri, reminder.Name), out var entry) &&
                    isSame(entry.Reminder, reminder, dueTolerance)) continue;

                _entries[(actorUri, reminder.Name)] = new Entry(reminder);
            }

            return true;
        }
    }

    private static bool isSame(ActorReminder held, ActorReminder stored, TimeSpan? dueTolerance) =>
        ActorReminderChange.IsSameOccurrence(held.NextDue, stored.NextDue, dueTolerance) && held.MessageType == stored.MessageType &&
        held.Body == stored.Body && held.Cron == stored.Cron && milliseconds(held.Interval) == milliseconds(stored.Interval) &&
        hasSamePolicy(held, stored);

    // As the message stores keep it
    private static long? milliseconds(TimeSpan? interval) => (long?)interval?.TotalMilliseconds;

    private static bool hasSamePolicy(ActorReminder held, ActorReminder stored)
    {
        if (held.Policy == null && stored.Policy == null) return held.Fired == stored.Fired;

        return ActorReminderPolicy.Write(held.Policy, held.Fired) == ActorReminderPolicy.Write(stored.Policy, stored.Fired);
    }

    public void Clear()
    {
        lock (_locker)
        {
            _entries.Clear();
            _removed.Clear();

            // What changed before counts for nothing now, but a read still to come has to be guarded from here on
            if (_changed != null) _changed = new ChangedWhileLoading();
        }
    }

    public ActorReminder? Find(string actorUri, string name)
    {
        lock (_locker)
        {
            return _entries.TryGetValue((actorUri, name), out var entry) ? entry.Reminder : null;
        }
    }

    public IReadOnlyList<ActorReminder> For(string actorUri)
    {
        lock (_locker)
        {
            return _entries.Values.Where(x => x.Reminder.ActorUri == actorUri).Select(x => x.Reminder).ToArray();
        }
    }

    public void Apply(IEnumerable<ActorReminderChange> changes) => Apply(changes, null);

    /// <summary>
    ///     GH-6412. Apply the changes unless <paramref name="stillApplies" />, asked under the same lock a tenant purge
    ///     forgets reminders under, says no. False when it did
    /// </summary>
    public bool Apply(IEnumerable<ActorReminderChange> changes, Func<bool>? stillApplies)
    {
        lock (_locker)
        {
            if (stillApplies != null && !stillApplies()) return false;

            foreach (var change in changes)
            {
                _changed?.Reminders.Add((change.ActorUri, change.Name));
                if (change.Upsert is { } reminder)
                {
                    _entries[(change.ActorUri, change.Name)] = new Entry(reminder, _now());
                }
                else
                {
                    _entries.Remove((change.ActorUri, change.Name));
                    removed(change.ActorUri, change.Name, null);
                }
            }

            return true;
        }
    }

    public void RemoveActor(string actorUri)
    {
        lock (_locker)
        {
            _changed?.Actors.Add(actorUri);
            removed(actorUri, null, null);
            foreach (var key in _entries.Keys.Where(x => x.Uri == actorUri).ToArray())
            {
                _entries.Remove(key);
            }
        }
    }

    /// <summary>
    ///     GH-6339. Put back a reminder taken as due without delivering it, because its actor is paused. It stays due, so
    ///     it fires once when the actor is resumed
    /// </summary>
    public void Release(ActorReminder reminder)
    {
        lock (_locker)
        {
            if (_entries.TryGetValue((reminder.ActorUri, reminder.Name), out var entry) &&
                ReferenceEquals(entry.Reminder, reminder))
            {
                entry.InFlight = false;
            }
        }
    }

    /// <summary>
    ///     GH-6333. Whether a reminder delivered into a mailbox is still the one this slot holds. A reminder cancelled,
    ///     replaced or purged while its tick waited in the mailbox is not run
    /// </summary>
    public bool IsCurrent(ActorReminder delivered)
    {
        lock (_locker)
        {
            return _entries.TryGetValue((delivered.ActorUri, delivered.Name), out var entry) &&
                   ReferenceEquals(entry.Reminder, delivered);
        }
    }

    /// <summary>
    ///     GH-6333. Forget the reminders of every actor of one tenant, after the tenant was purged
    /// </summary>
    public int RemoveTenant(string tenantId)
    {
        lock (_locker)
        {
            _changed?.Tenants.Add(tenantId);
            removed(null, null, tenantId);
            var keys = _entries.Where(x => x.Value.Reminder.TenantId == tenantId).Select(x => x.Key).ToArray();
            foreach (var key in keys) _entries.Remove(key);
            return keys.Length;
        }
    }

    /// <summary>
    ///     The reminders due now that are not already on their way to their actor, marked as on their way
    /// </summary>
    public IReadOnlyList<ActorReminder> TakeDue(DateTimeOffset now, int? max = null)
    {
        lock (_locker)
        {
            IEnumerable<Entry> due = _entries.Values.Where(x => !x.InFlight && x.DueAt <= now);

            // GH-6948. A cap takes the earliest first, so a backlog is delivered in due order over several polls
            if (max is { } cap and > 0) due = due.OrderBy(x => x.DueAt).Take(cap);

            var taken = due.ToArray();
            foreach (var entry in taken) entry.InFlight = true;
            return taken.Select(x => x.Reminder).ToArray();
        }
    }

    /// <summary>
    ///     GH-6948. Replace a reminder taken as due with what is left of it after its occurrence was skipped, or forget it
    ///     when nothing is left. Nothing changes if the reminder was replaced or removed meanwhile. With
    ///     <paramref name="saving" /> the caller goes on to save the change, and it counts as in flight until
    ///     <see cref="SavedAsync" /> is done with it
    /// </summary>
    public bool ReplaceSkipped(ActorReminder taken, ActorReminder? next, bool saving = false)
    {
        lock (_locker)
        {
            if (!_entries.TryGetValue((taken.ActorUri, taken.Name), out var entry) ||
                !ReferenceEquals(entry.Reminder, taken)) return false;

            _changed?.Reminders.Add((taken.ActorUri, taken.Name));
            if (next == null)
            {
                _entries.Remove((taken.ActorUri, taken.Name));
                removed(taken.ActorUri, taken.Name, null);
            }
            else
            {
                _entries[(taken.ActorUri, taken.Name)] = new Entry(next, _now());
            }

            if (saving) _saving++;
            return true;
        }
    }

    // GH-7112. Skipped occurrences whose change is still being written to the message store. Under _locker
    private int _saving;

    /// <summary>
    ///     GH-7112. A change that <see cref="ReplaceSkipped" /> counted as in flight is no longer, once
    ///     <paramref name="save" /> has finished, however it ended. Nor is it after <paramref name="limit" />: a message
    ///     store that does not answer must not make this slot look busy for good. Never throws
    /// </summary>
    public async Task SavedAsync(Task save, TimeSpan limit, TimeProvider time)
    {
        try
        {
            await save.WaitAsync(limit, time).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Too late, or failed. Whoever started it has logged why it failed
        }
        finally
        {
            lock (_locker) _saving--;
        }
    }

    /// <summary>
    ///     A delivered reminder's message finished. If it succeeded, the message already replaced the reminder with its
    ///     next occurrence (or removed it); if the reminder is still the one delivered, the message failed and the
    ///     reminder is tried again after <paramref name="retryAt" />
    /// </summary>
    public void Finished(ActorReminder delivered, DateTimeOffset retryAt)
    {
        lock (_locker)
        {
            if (!_entries.TryGetValue((delivered.ActorUri, delivered.Name), out var entry)) return;
            if (!ReferenceEquals(entry.Reminder, delivered) || !entry.InFlight) return;

            entry.InFlight = false;
            entry.RetryAt = retryAt;
        }
    }

    /// <summary>
    ///     GH-6410. When the earliest reminder not already on its way comes due, skipping the reminders of the actors
    ///     <paramref name="isHeld" /> says are held still (paused). Null for none
    /// </summary>
    public DateTimeOffset? NextDue(Func<string, bool> isHeld)
    {
        lock (_locker)
        {
            DateTimeOffset? next = null;
            foreach (var entry in _entries.Values)
            {
                if (entry.InFlight || isHeld(entry.Reminder.ActorUri)) continue;
                if (next == null || entry.DueAt < next) next = entry.DueAt;
            }

            return next;
        }
    }

    /// <summary>
    ///     GH-6410. Whether a delivered reminder's message has not finished yet, or (GH-7112) a skipped occurrence is still
    ///     being saved
    /// </summary>
    public bool AnyInFlight
    {
        get
        {
            lock (_locker) return _saving > 0 || _entries.Values.Any(x => x.InFlight);
        }
    }
}

/// <summary>
///     GH-6257. Builds the in-memory envelope that delivers a reminder to its actor's mailbox
/// </summary>
internal static class ActorReminderTicks
{
    public static Envelope? Build(WolverineRuntime runtime, ActorRuntime actors, ActorSlot slot, ActorReminder reminder)
    {
        if (!actors.TryResolve(reminder.ActorUri, out var type, out var id, out var tenant)) return null;
        if (!runtime.Options.HandlerGraph.TryFindMessageType(reminder.MessageType, out var messageType)) return null;

        var message = type.ReminderBodies.Read(reminder.Body, messageType);
        if (message == null) return null;

        var envelope = new Envelope(message)
        {
            TenantId = tenant,
            SagaId = id,
            GroupId = type.PlacementKeyFor(reminder.ActorUri, tenant),
            Destination = slot.Companion.Uri,
            Serializer = runtime.Options.DefaultSerializer,
            ContentType = runtime.Options.DefaultSerializer.ContentType,
            SentAt = actors.Clock.GetUtcNow(),
            ActorReminderTick = reminder
        };

        envelope.ActorId = reminder.ActorUri;
        envelope.Headers[EnvelopeConstants.ActorReminderKey] = reminder.Name;

        return envelope;
    }
}

/// <summary>
///     The channel a reminder's in-memory envelope runs against. Nothing to acknowledge: the envelope never touched the
///     inbox, and a failed reminder is simply delivered again later
/// </summary>
internal sealed class ActorReminderChannel : IChannelCallback
{
    public ActorReminderChannel(IHandlerPipeline pipeline)
    {
        Pipeline = pipeline;
    }

    public IHandlerPipeline? Pipeline { get; }

    public ValueTask CompleteAsync(Envelope envelope) => ValueTask.CompletedTask;

    public ValueTask DeferAsync(Envelope envelope) => ValueTask.CompletedTask;
}
