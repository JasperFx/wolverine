using System.Collections.Concurrent;
using System.Diagnostics;
using JasperFx.CommandLine.TextualDisplays;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Runtime.RemoteInvocation;
using Wolverine.Transports;
using Wolverine.Transports.Local;

namespace Wolverine.Tracking;

internal partial class TrackedSession : ITrackedSession
{
    private readonly IList<ITrackedCondition> _conditions = new List<ITrackedCondition>();

    private Cache<Guid, EnvelopeHistory> _envelopes = new(id => new EnvelopeHistory(id));

    // _statuses and _exceptions are appended from concurrent transport listener threads,
    // so all access is synchronized by locking on the collection instance itself
    private readonly List<EnvelopeRecord> _statuses = new();

    private readonly IList<Exception> _exceptions = new List<Exception>();

    // GH-4931: committed from handler threads too, so locked like _statuses
    private readonly List<AppendedEvents> _appended = new();
    private readonly List<ConcurrentAppendRecord> _concurrentAppends = new();

    // GH-4940: loaded from handler threads too, so locked the same way
    private readonly List<LoadedBoundary> _boundaries = new();

    private readonly IList<WolverineRuntime> _otherHosts = new List<WolverineRuntime>();
    private readonly IHost _primaryHost;
    private readonly WolverineRuntime _primaryLogger;

    private readonly TaskCompletionSource<TrackingStatus> _source;

    private bool _executionComplete;

    private Stopwatch _stopwatch = new();

    // Custom, test-supplied ignore rules (via IgnoreMessageTypes). Framework + system-command
    // filtering is handled directly in isIgnoredMessageType so the system-command rule can be
    // toggled off by IncludeSystemCommands().
    private readonly List<Func<Type, bool>> _ignoreMessageRules = [];

    // GH-4704. Test-supplied ignore rules that see the whole envelope rather than just its message type,
    // for when the same message type is legitimately in flight for more than one reason at once.
    private readonly List<Func<Envelope, bool>> _ignoreEnvelopeRules = [];

    // Host-wide ignore rules from WolverineOptions.Tracking, one set per host this session watches. Applied
    // unless a session opts back in with IncludeHostIgnoredTraffic().
    private readonly List<TrackingIgnoreRules> _hostRules = [];
    private bool _applyHostRules = true;

    // The ids of envelopes an ignore rule matched, so an exception reported against one of them by id alone
    // (IMessageTracker.LogException) is not attributed to the session either
    private readonly ConcurrentDictionary<Guid, byte> _ignoredEnvelopeIds = new();
    private int _ignoredRecordCount;

    private bool _ignoreSystemCommands = true;
    private CancellationTokenSource _cancellation = new();

    private TrackingStatus _status = TrackingStatus.Active;

    // Framework/infrastructure traffic should never hold a tracked session open.
    private bool isIgnoredMessageType(Type? messageType)
    {
        if (messageType == null)
        {
            return false;
        }

        // Acknowledgements are always tracked: the session's acknowledgement APIs
        // (SendMessageAndWaitForAcknowledgementAsync, AssertAnyFailureAcknowledgements) depend on them.
        if (messageType == typeof(Acknowledgement) || messageType == typeof(FailureAcknowledgement))
        {
            return false;
        }

        if (matchesIgnoredMessageType(messageType))
        {
            return true;
        }

        // A batch travels as an array of the batched message type, so a batch of ignored messages -- of
        // system commands, or from an ignored assembly -- is ignored too
        var elementType = messageType.IsArray ? messageType.GetElementType() : null;
        return elementType != null && matchesIgnoredMessageType(elementType);
    }

    private bool matchesIgnoredMessageType(Type messageType)
    {
        // Wolverine's own agent commands are framework chatter, never test-relevant activity.
        if (messageType.CanBeCastTo<IAgentCommand>())
        {
            return true;
        }

        // System commands — e.g. continuously-published monitoring telemetry — are ignored by default
        // so a never-ending feed can't keep IsCompleted() false until the session times out.
        // IncludeSystemCommands() opts them back in for tests that assert on that traffic. NOTE: this is
        // deliberately NOT keyed off INotToBeRouted; that marker governs conventional routing, not
        // tracking, and real messages (e.g. CritterWatch's monitoring commands) legitimately carry it
        // while still needing to be trackable.
        if (_ignoreSystemCommands && messageType.CanBeCastTo<ISystemCommand>())
        {
            return true;
        }

        if (_ignoreMessageRules.Any(x => x(messageType)))
        {
            return true;
        }

        return _applyHostRules && _hostRules.Any(rules => rules.MessageTypeRules.Any(x => x(messageType)));
    }

    /// <summary>
    /// GH-4704. The whole ignore decision for one envelope: the message-type rules above, then any
    /// envelope-level rules. Acknowledgements are checked first and never ignored, for the same reason
    /// <see cref="isIgnoredMessageType"/> exempts them -- the session's acknowledgement APIs depend on
    /// them being recorded, and an envelope predicate is far more likely to sweep one up by accident than
    /// a message-type predicate is.
    /// </summary>
    private bool isIgnored(Envelope envelope)
    {
        var messageType = envelope.Message?.GetType();

        if (messageType == typeof(Acknowledgement) || messageType == typeof(FailureAcknowledgement))
        {
            return false;
        }

        if (isFromBeforeTheSession(envelope) || isIgnoredMessageType(messageType) || _ignoreEnvelopeRules.Any(x => x(envelope)) ||
            (_applyHostRules && _hostRules.Any(rules => rules.EnvelopeRules.Any(x => x(envelope)))))
        {
            _ignoredEnvelopeIds.TryAdd(envelope.Id, 0);
            Interlocked.Increment(ref _ignoredRecordCount);
            return true;
        }

        return false;
    }

    // GH-6555. IgnoreEnvelopesFromBeforeTheSession(): when the session started, on the clock an envelope's SentAt is
    // stamped from, and the conversations of the envelopes it ignored for being older, whose cascades it ignores too
    private bool _ignoreFromBeforeTheSession;
    private DateTimeOffset _startedAt = DateTimeOffset.MinValue;
    private readonly ConcurrentDictionary<Guid, byte> _conversationsFromBefore = new();

    /// <summary>
    /// GH-6555. Ignore every envelope sent before the session started, and what its handling cascades into
    /// </summary>
    public void IgnoreEnvelopesFromBeforeTheSession()
    {
        _ignoreFromBeforeTheSession = true;
    }

    /// <summary>
    /// GH-7068. When the session started, on the application's clock, or <see cref="DateTimeOffset.MinValue" /> before
    /// it has
    /// </summary>
    internal DateTimeOffset StartedAt => _startedAt;

    /// <summary>
    /// GH-7068. As <see cref="IgnoreEnvelopesFromBeforeTheSession" />, but from an earlier time than this session's
    /// start: WolverineFx.Bobcat's <c>ThenNeverCaused</c> watches what the act's cascades do after the act, so it
    /// ignores only what was sent before the act started
    /// </summary>
    internal void IgnoreEnvelopesSentBefore(DateTimeOffset startedAt)
    {
        _ignoreFromBeforeTheSession = true;
        _startedAt = startedAt;
    }

    /// <summary>
    /// GH-7068. Turn <see cref="IgnoreEnvelopesFromBeforeTheSession" /> back off: a <c>ThenNeverCaused</c> that follows
    /// no act watches every envelope of its type, whenever it was sent
    /// </summary>
    internal void RecordEnvelopesFromBeforeTheSession()
    {
        _ignoreFromBeforeTheSession = false;
    }

    private bool isFromBeforeTheSession(Envelope envelope)
    {
        if (!_ignoreFromBeforeTheSession) return false;

        // A cascade carries its parent's conversation, or the parent's id when the parent began one
        if (envelope.ConversationId != Guid.Empty && _conversationsFromBefore.ContainsKey(envelope.ConversationId))
        {
            return true;
        }

        if (envelope.SentAt == default || envelope.SentAt >= _startedAt) return false;

        _conversationsFromBefore.TryAdd(envelope.Id, 0);
        if (envelope.ConversationId != Guid.Empty) _conversationsFromBefore.TryAdd(envelope.ConversationId, 0);
        return true;
    }

    /// <summary>
    /// Track the traffic the host-wide rules in <see cref="WolverineOptions.Tracking" /> would otherwise
    /// ignore, for this session only. The session's own ignore rules still apply.
    /// </summary>
    public void IncludeHostIgnoredTraffic()
    {
        _applyHostRules = false;
    }

    private void addHostRules(WolverineRuntime runtime)
    {
        var rules = runtime.Options.Tracking.IgnoreRules;
        if (!rules.IsEmpty && !_hostRules.Contains(rules))
        {
            _hostRules.Add(rules);
        }
    }

    /// <summary>
    /// Stop ignoring <see cref="ISystemCommand"/> traffic so this session tracks and can assert on it.
    /// </summary>
    public void IncludeSystemCommands()
    {
        _ignoreSystemCommands = false;
    }

    public TrackedSession(IHost host)
    {
        _primaryHost = host ?? throw new ArgumentNullException(nameof(host));
        _source = new TaskCompletionSource<TrackingStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        _primaryLogger = host.GetRuntime();
        addHostRules(_primaryLogger);
    }

    public TrackedSession(IServiceProvider services) : this(new HostWrapper(services))
    {
        
    }

    private TrackedClock? _clock;

    // GH-5664. Made on first use, so the session's own clock (when the application has none it can move) starts at
    // the session's start rather than when the configuration was built
    internal TrackedClock clock
    {
        get
        {
            if (_clock != null) return _clock;
            Interlocked.CompareExchange(ref _clock, TrackedClock.For(_primaryHost.Services), null);
            return _clock!;
        }
        set => _clock = value;
    }

    /// <inheritdoc />
    public TimeProvider Clock => clock.Provider;

    // Actions to carry out first before execute and track
    public List<Func<IWolverineRuntime, CancellationToken, Task>> Befores { get; } = new();

    // All previous TrackedSessions
    public List<TrackedSession> Previous { get; } = new();
    public Queue<ISecondStateExecution> SecondaryStages { get; } = new();

    public TimeSpan Timeout { get; set; } = 5.Seconds();

    /// <summary>GH-4931. The correlation id the tracked work runs under, when one was given (GH-4939: exposed on <see cref="ITrackedSession" />).</summary>
    public string? CorrelationId { get; set; }

    public bool AssertNoExceptions { get; set; } = true;

    /// <summary>
    /// GH-4125: deliberately separate from <see cref="AssertNoExceptions" />. Suppressing the timeout
    /// assertion is a real requirement for a test that expects the activity NOT to happen -- asserting
    /// a message was filtered out, or that a listener paused before the envelope could finish -- but it
    /// has to be asked for by name. Sharing one flag with exception suppression meant a resiliency test
    /// opted out of it by accident and went permanently green over a session that did nothing.
    /// </summary>
    public bool AssertNoTimeout { get; set; } = true;

    public bool AssertAnyFailureAcknowledgements { get; set; } = true;

    /// <summary>
    /// GH-6386. Whether exceptions recorded while a secondary stage (<see cref="TrackedSessionConfiguration.AddStage" />)
    /// runs count against this session's <see cref="AssertNoExceptions" />, as exceptions in the main action do.
    /// True by default in 7.0; false restores the 6.x behaviour, where they were ignored.
    /// </summary>
    public bool AssertNoExceptionsInStages { get; set; } = true;

    public Func<IMessageContext, Task> Execution { get; set; } = _ => Task.CompletedTask;

    public bool AlwaysTrackExternalTransports { get; set; }

    public TrackingStatus Status
    {
        get => _status;
        private set
        {
            _status = value;
            _source.TrySetResult(value);

            if (value == TrackingStatus.Completed)
            {
                _stopwatch.Stop();
            }
        }
    }

    public T FindSingleTrackedMessageOfType<T>()
    {
        var messages = findPublishedMessagesOfType<T>(null);

        if (messages.Length == 0)
        {
            throw new InvalidOperationException(
                $"No message of type {typeof(T).FullNameInCode()} was detected");
        }

        if (messages.Length > 1)
        {
            throw new InvalidOperationException(
                $"Expected one message of type {typeof(T).FullNameInCode()}, but detected {messages.Length}: {messages.Select(x => x!.ToString())!.Join(", ")}");
        }

        return messages.Single();
    }

    public T FindSingleTrackedMessageOfType<T>(MessageEventType eventType)
    {
        var messages = findPublishedMessagesOfType<T>(eventType);

        return messages.Length switch
        {
            0 => throw new InvalidOperationException(
                BuildActivityMessage($"No message of type {typeof(T).FullNameInCode()} was detected")),
            > 1 => throw new InvalidOperationException(
                BuildActivityMessage(
                    $"Expected one message of type {typeof(T).FullNameInCode()}, but detected {messages.Length}: {messages.Select(x => x!.ToString())!.Join(", ")}")),
            _ => messages.Single()
        };
    }

    // GH-5315: count published messages, not distinct message values. The old .Distinct() collapsed
    // two value-equal records (a double publish) into one. Instead, every envelope id is one envelope,
    // however many records it has (sent, received, execution started/finished, retries). Envelopes
    // that carry the very same message instance came from one publish routed to several destinations,
    // so they are counted once -- that keeps "one publish, two subscribers" passing. An envelope
    // received over an external transport holds a deserialized copy, but its id matches the sent
    // envelope, so it joins that publish through the sent record's instance.
    private T[] findPublishedMessagesOfType<T>(MessageEventType? eventType)
    {
        var publishes = new List<(HashSet<object> Instances, EnvelopeRecord First)>();

        foreach (var history in _envelopes)
        {
            var records = history.Records.Where(x => x.Envelope?.Message is T).OrderBy(x => x.Sequence).ToArray();

            var first = records.FirstOrDefault(x => eventType == null || x.MessageEventType == eventType);
            if (first == null) continue;

            var instances = new HashSet<object>(records.Select(x => x.Envelope!.Message!),
                ReferenceEqualityComparer.Instance);

            var overlapping = publishes.Where(x => x.Instances.Overlaps(instances)).ToArray();
            foreach (var publish in overlapping)
            {
                publishes.Remove(publish);
                instances.UnionWith(publish.Instances);
                if (publish.First.Sequence < first.Sequence)
                {
                    first = publish.First;
                }
            }

            publishes.Add((instances, first));
        }

        return publishes
            .OrderBy(x => x.First.Sequence)
            .Select(x => (T)x.First.Envelope!.Message!)
            .ToArray();
    }

    public EnvelopeRecord[] FindEnvelopesWithMessageType<T>(MessageEventType eventType)
    {
        return _envelopes
            .SelectMany(x => x.Records)
            .Where(x => x.MessageEventType == eventType)
            .Where(x => x.Envelope!.Message is T)
            .ToArray();
    }

    public EnvelopeRecord[] FindEnvelopesWithMessageType<T>()
    {
        return _envelopes
            .SelectMany(x => x.Records)
            .Where(x => x.Envelope!.Message is T)
            .ToArray();
    }

    // GH-3825: order by EnvelopeRecord.Sequence, not SessionTime. SessionTime is whole
    // milliseconds, so an entire receive batch shares one value and OrderBy falls back to the
    // enumeration order of _envelopes -- a Guid-keyed cache with no relationship to the order the
    // activity actually happened in. Every ordering assertion written against Received/Sent was
    // silently at the mercy of that.
    public EnvelopeRecord[] AllRecordsInOrder()
    {
        return _envelopes.SelectMany(x => x.Records).Concat(statusesSnapshot()).OrderBy(x => x.Sequence).ToArray();
    }

    public EnvelopeRecord[] AllRecordsInOrder(MessageEventType eventType)
    {
        return _envelopes
            .SelectMany(x => x.Records)
            .Concat(statusesSnapshot())
            .Where(x => x.MessageEventType == eventType)
            .OrderBy(x => x.Sequence)
            .ToArray();
    }

    public IReadOnlyList<Exception> AllExceptions()
    {
        // GH-6557. A Discarded record carries the exception an error policy discarded its message for, which is an
        // outcome the policy chose, not an exception detected. GH-7033: nor is an ExecutionFinished record's, which is
        // one attempt's. An error policy may still retry it, or the caller of an invoke may have handled it
        return _envelopes.SelectMany(x => x.Records)
            .Where(x => countsAsDetected(x.MessageEventType))
            .Select(x => x.Exception).Where(x => x != null).Concat(exceptionsSnapshot())
            .Distinct().ToList()!;
    }

    private static bool countsAsDetected(MessageEventType eventType)
        => eventType is not (MessageEventType.Discarded or MessageEventType.ExecutionFinished);

    private EnvelopeRecord[] statusesSnapshot()
    {
        lock (_statuses)
        {
            return _statuses.ToArray();
        }
    }

    private Exception[] exceptionsSnapshot()
    {
        lock (_exceptions)
        {
            return _exceptions.ToArray();
        }
    }

    public void AssertCondition(string message, Func<bool> condition)
    {
        if (condition()) return;

        var description = BuildActivityMessage(message);
        throw new Exception(description);
    }

    public Task<ITrackedSession> PlayScheduledMessagesAsync(TimeSpan timeout) => PlayScheduledMessagesAsync(timeout, false);

    public Task<ITrackedSession> PlayScheduledMessagesAsync(TimeSpan timeout, bool playInline)
    {
        var serviceName = _primaryHost.GetRuntime().Options.ServiceName;
        var recordsInOrder = _envelopes.SelectMany(x => x.Records).Where(x => x.MessageEventType == MessageEventType.Scheduled || x.Envelope!.Status == EnvelopeStatus.Scheduled || x.WasScheduled).ToArray();
        var records = recordsInOrder.Where(x => x.ServiceName == serviceName).ToArray();
        if (!records.Any())
        {
            var message = BuildActivityMessage("No scheduled messages recorded.");
            throw new Exception(message);
        }

        var trackedSessionConfiguration = _primaryHost.TrackActivity().Timeout(timeout).As<TrackedSessionConfiguration>();
        var replayed = trackedSessionConfiguration.Session;
        replayed.AlwaysTrackExternalTransports = AlwaysTrackExternalTransports;
        replayed.AssertAnyFailureAcknowledgements = AssertAnyFailureAcknowledgements;
        replayed.AssertNoExceptions = AssertNoExceptions;
        replayed.AssertNoTimeout = AssertNoTimeout;
        replayed._otherHosts.AddRange(_otherHosts);
        replayed.clock = clock;
        replayed._ignoreFromBeforeTheSession = _ignoreFromBeforeTheSession;
        
        return trackedSessionConfiguration.ExecuteAndWaitAsync(c => ReplayAll(c, records, playInline));
    }

    // GH-5664. Scheduled envelopes an earlier window left for later, carried from session to session, and the ones
    // this session has played, so neither a carried nor a newly recorded envelope plays twice
    private IReadOnlyList<PendingScheduledMessage> _carried = [];
    private readonly HashSet<Guid> _played = [];

    // GH-6347. Attempts is how many times a rescheduled retry has run already, so its replay keeps the retries it has
    // left. Zero for any other scheduled message
    internal sealed record PendingScheduledMessage(Envelope Envelope, DateTimeOffset DueAt, long Sequence, int Attempts = 0);

    public Task<ITrackedSession> PlayScheduledMessagesAsync(TimeSpan advanceBy, TimeSpan? timeout = null,
        bool playInline = false)
        => PlayScheduledMessagesAsync(advanceBy, timeout ?? Timeout, null, playInline);

    /// <summary>
    /// GH-5664. As the public overload, with <paramref name="clock" /> taking over as the session's clock: Bobcat passes
    /// its ambient clock, so the time a spec moves is the time the application reads. What is still scheduled keeps
    /// how long it has left to wait.
    /// </summary>
    /// <param name="applicationReadsClock">
    /// GH-6900. True when the application's clock is another object that reads <paramref name="clock" />, as the clock
    /// Bobcat's <c>services.ShareClock()</c> registers does, so the actors' reminders come due on it and are played with
    /// the scheduled messages. The application's clock being <paramref name="clock" /> itself needs no saying
    /// </param>
    internal async Task<ITrackedSession> PlayScheduledMessagesAsync(TimeSpan advanceBy, TimeSpan timeout, TimeProvider? clock,
        bool playInline = false, bool applicationReadsClock = false)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(advanceBy, TimeSpan.Zero);

        var current = this.clock;
        var pending = pendingScheduled();

        if (clock != null && !ReferenceEquals(clock, current.Provider))
        {
            var next = TrackedClock.Use(clock);
            var shift = next.Now - current.Now;
            pending = pending.Select(x => x with { DueAt = x.DueAt + shift }).ToList();
            current = next;
        }

        var windowEnd = current.Now + advanceBy;

        var configuration = _primaryHost.TrackActivity().Timeout(timeout).As<TrackedSessionConfiguration>();
        var replayed = configuration.Session;
        replayed.AlwaysTrackExternalTransports = AlwaysTrackExternalTransports;
        replayed.AssertAnyFailureAcknowledgements = AssertAnyFailureAcknowledgements;
        replayed.AssertNoExceptions = AssertNoExceptions;
        replayed.AssertNoTimeout = AssertNoTimeout;
        replayed._otherHosts.AddRange(_otherHosts);
        replayed.clock = current;
        replayed._applicationReadsClock = applicationReadsClock && clock != null;
        replayed._carried = pending;
        replayed._ignoreFromBeforeTheSession = _ignoreFromBeforeTheSession;

        return await configuration.ExecuteAndWaitAsync(c => replayed.playWindowAsync(c, windowEnd, playInline));
    }

    private async Task playWindowAsync(IMessageContext context, DateTimeOffset windowEnd, bool playInline)
    {
        var actors = actorsOnTheSessionClock();
        DateTimeOffset? stalledAt = null;

        while (true)
        {
            var next = pendingScheduled().FirstOrDefault(x => x.DueAt <= windowEnd);

            // GH-6410. Actor reminders are held in their slot's memory rather than scheduled as messages, so they are
            // played in due order with the scheduled messages: the clock moves to the reminder's due time and the
            // slot delivers it into its actor's mailbox. A reminder that could not be delivered at this instant (its
            // actor's slot is stopping) is not tried again until the clock moves on
            if (actors?.NextReminderDue() is { } reminderDue && reminderDue <= windowEnd &&
                (next == null || reminderDue <= next.DueAt) &&
                !(stalledAt == clock.Now && reminderDue <= clock.Now))
            {
                clock.AdvanceTo(reminderDue);
                if (actors.FireDueReminders() == 0) stalledAt = clock.Now;

                await waitForActorRemindersAsync(actors);
                continue;
            }

            if (next == null) break;

            _played.Add(next.Envelope.Id);

            // GH-6853. Before the clock moves: the application's clock still reads a time before the due time, so the
            // scheduled job poll has not delivered the stored row yet
            await removeStoredRowAsync(next.Envelope);

            // The handler runs at the instant its message was due
            clock.AdvanceTo(next.DueAt);
            var inline = await replayAsync(context, next.Envelope, playInline, next.Attempts);

            // A message delivered to a queue, local or not, is handled there, so let that settle -- its retries,
            // dead-lettering and compensation included -- before looking for what it scheduled within the window
            if (!inline) await waitForInFlightWorkAsync();
        }

        clock.AdvanceTo(windowEnd);
    }

    // GH-6900. The caller said the application's clock reads this session's clock, though it is another object
    private bool _applicationReadsClock;

    // GH-6410. The primary host's actors, when they judge their reminders on this session's clock. A session clock the
    // application does not read cannot bring an actor's reminder due. GH-6900: the application's clock may be another
    // object that reads the session's clock, such as the one Bobcat's ShareClock() registers
    private Wolverine.Actors.IActorsRuntime? actorsOnTheSessionClock()
    {
        var runtime = _primaryHost.GetRuntime();
        return runtime.Actors != null &&
               (_applicationReadsClock || ReferenceEquals(runtime.DurabilitySettings.Clock, clock.Provider))
            ? runtime.Actors
            : null;
    }

    // GH-6410. Let a delivered reminder's message finish, and whatever it caused settle, before looking for what is due
    // next. Never the whole timeout, which would fail the window's own act
    private async Task waitForActorRemindersAsync(Wolverine.Actors.IActorsRuntime actors)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Timeout / 2 && actors.HasRemindersInFlight())
        {
            await Task.Delay(10.Milliseconds());
        }

        await waitForInFlightWorkAsync();
    }

    /// <summary>
    /// GH-5664. Everything still scheduled, on this session's clock and in due order: what earlier windows left, then
    /// what the initial IHost scheduled during this session, less what this session has already played.
    /// </summary>
    internal List<PendingScheduledMessage> pendingScheduled()
    {
        var serviceName = _primaryLogger.Options.ServiceName;

        var records = _envelopes
            .ToArray()
            .SelectMany(x => x.Records)
            .Where(x => x.ServiceName == serviceName && x.Envelope != null)
            .Where(x => x.MessageEventType == MessageEventType.Scheduled || x.Envelope!.Status == EnvelopeStatus.Scheduled || x.WasScheduled)
            .ToArray();

        // GH-6347. A rescheduled retry is due when its latest reschedule says, not when the records of the execution
        // that failed were made
        var retries = records.Where(x => x.IsScheduledRetry)
            .GroupBy(x => x.Envelope!.Id)
            .ToDictionary(x => x.Key, x => x.MaxBy(r => r.Sequence)!);

        var recorded = records
            .Where(x => !retries.TryGetValue(x.Envelope!.Id, out var retry) || ReferenceEquals(x, retry))
            .Select(x => new PendingScheduledMessage(x.Envelope!, x.DueAt ?? clock.Now, x.Sequence,
                x.IsScheduledRetry ? x.AttemptNumber : 0));

        return _carried
            .Concat(recorded)
            .Where(x => !_played.Contains(x.Envelope.Id))
            .OrderBy(x => x.DueAt)
            .ThenBy(x => x.Sequence)
            .DistinctBy(x => x.Envelope.Id)
            .ToList();
    }

    // When an envelope is due on the session's clock, or null when it is not scheduled. A delay counts from now. An
    // absolute time is on the session's clock when the application reads that clock too, and otherwise came from the
    // real clock, so it counts from now by however long it was from the real now
    private DateTimeOffset? dueAtOf(Envelope envelope)
    {
        var inner = envelope.MessageType == TransportConstants.ScheduledEnvelope ? envelope.Message as Envelope : null;
        var now = clock.Now;

        if ((envelope.ScheduleDelay ?? inner?.ScheduleDelay) is { } delay)
        {
            return addWithoutOverflow(now, delay);
        }

        if ((envelope.ScheduledTime ?? inner?.ScheduledTime) is { } time)
        {
            return dueAtOf(time);
        }

        return null;
    }

    // GH-6542. Envelope.IsScheduledForLater, on the session's clock
    private bool isScheduledForLater(Envelope envelope)
    {
        if (envelope.Status == EnvelopeStatus.Scheduled) return true;
        return envelope.ScheduledTime is { } time && dueAtOf(time) > clock.Now;
    }

    // An absolute scheduled time, on the session's clock
    private DateTimeOffset dueAtOf(DateTimeOffset time)
    {
        if (clock.SharedWithApplication) return time;

        // A time already in the past (DateTimeOffset.MinValue is a common "right away") is due now
        // GH-6821: the time was computed from the application's clock, so the delay left is measured on it
        var now = clock.Now;
        var remaining = time - _primaryLogger.DurabilitySettings.Clock.GetUtcNow();
        return remaining <= TimeSpan.Zero ? now : addWithoutOverflow(now, remaining);
    }

    // Schedules at the edges (DateTimeOffset.MinValue / MaxValue, TimeSpan.MaxValue) must never throw from the session's
    // bookkeeping: an overdue message is due now, and a far-future one is due at the end of time
    private static DateTimeOffset addWithoutOverflow(DateTimeOffset at, TimeSpan by)
    {
        if (by <= TimeSpan.Zero) return at;
        return by >= DateTimeOffset.MaxValue - at ? DateTimeOffset.MaxValue : at + by;
    }

    internal async Task ReplayAll(IMessageContext context, EnvelopeRecord[] records, bool playInline = false)
    {
        var envelopes = records.Select(x => x.Envelope!).Distinct().ToArray();

        foreach (var capturedEnvelope in envelopes)
        {
            // GH-6347. A rescheduled retry keeps the retries it has left
            var attempts = records.LastOrDefault(x => x.IsScheduledRetry && ReferenceEquals(x.Envelope, capturedEnvelope))
                ?.AttemptNumber ?? 0;
            await removeStoredRowAsync(capturedEnvelope);
            await replayAsync(context, capturedEnvelope, playInline, attempts);
        }
    }

    /// <summary>
    /// GH-6853. When the application has a message store, a message scheduled for a local queue (or a scheduled retry)
    /// is also stored as a row in the inbox with the status Scheduled, and the scheduled job poll delivers that row
    /// when it is due. A replay sends the message to its queue as a new envelope, so the row is deleted first, or the
    /// handler runs a second time. CancelAsync deletes only a row that is still Scheduled: a message sent to a broker
    /// that schedules natively, or any message in an application without a message store, has no such row, and the
    /// inbox is left as it was.
    /// </summary>
    private async Task removeStoredRowAsync(Envelope scheduled)
    {
        var runtime = _primaryHost.GetRuntime();
        var store = scheduled.Store ?? runtime.Storage;

        var query = new ScheduledMessageQuery
        {
            MessageIds = [scheduled.Id],
            PageSize = 1,

            // Routes the delete to the tenant's own database. A store with one database would filter on it instead,
            // and the id alone already names the row
            TenantId = store is MultiTenantedMessageStore ? scheduled.TenantId : null
        };

        try
        {
            await store.ScheduledMessages.CancelAsync(query, runtime.Cancellation);
        }
        catch (Exception e)
        {
            runtime.Logger.LogWarning(e,
                "Could not delete the stored row of the scheduled envelope {EnvelopeId} before playing it; the scheduled job poll may deliver it again",
                scheduled.Id);
        }
    }

    private async Task waitForInFlightWorkAsync()
    {
        // Never the whole timeout, which would fail the window's own act
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < Timeout / 2 && !_envelopes.ToArray().All(x => x.IsComplete()))
        {
            await Task.Delay(25.Milliseconds());
        }
    }

    // True when the message was handled inline, false when it was delivered to its queue
    private async Task<bool> replayAsync(IMessageContext context, Envelope capturedEnvelope, bool playInline,
        int attempts = 0)
    {
        var bus = context as MessageBus;
        // Captured records for scheduled sends to non-native-scheduling
        // transports are wrappers around the original envelope (see
        // EnvelopeScheduleExtensions.ForScheduledSend). In production the
        // durable scheduler eventually fires the wrapper through
        // ScheduledSendEnvelopeHandler, which unwraps the inner and
        // copies the wrapper's context-correlation fields onto it before
        // forwarding. Replay doesn't go through that round-trip — there's
        // no broker, no serialization — so we have to do the same unwrap
        // and stamp here so the inner envelope's destination + tenant /
        // correlation / user fields drive the replay. See GH-2571 / PR #2572.
        var dispatched = capturedEnvelope;
        if (capturedEnvelope.MessageType == TransportConstants.ScheduledEnvelope &&
            capturedEnvelope.Message is Envelope inner)
        {
            inner.CopyContextCorrelationFrom(capturedEnvelope);
            dispatched = inner;
        }

        // The replay context is fresh — its bus.TenantId / CorrelationId /
        // UserName start out null. Propagate the dispatched envelope's
        // values onto the bus so the outgoing envelope that InvokeAsync /
        // SendAsync builds picks them up via TrackEnvelopeCorrelation.
        // Without this, a scheduled message published under
        // TenantId="red" would replay under no tenant.
        if (bus != null)
        {
            bus.TenantId = dispatched.TenantId;
            bus.CorrelationId = dispatched.CorrelationId;
            bus.UserName = dispatched.UserName;
        }

        // GH-5674: a saga timeout that replaces earlier ones is told apart by its headers, which the replay keeps
        var options = Persistence.Sagas.SagaTimeouts.ReplayOptionsFor(dispatched);

        if (playInline && dispatched.Destination!.Scheme == TransportConstants.Local)
        {
            if (options == null)
            {
                await context.InvokeAsync(dispatched.Message!);
            }
            else
            {
                await context.InvokeAsync(dispatched.Message!, options);
            }

            return true;
        }

        // GH-5700: delivered to its queue as if its time had come, so the endpoint's retries, dead-lettering and a
        // saga's compensation apply to it as they would in production. It keeps the saga it was scheduled for
        if (dispatched.SagaId.IsNotEmpty())
        {
            options ??= new DeliveryOptions();
            options.SagaId = dispatched.SagaId;
        }

        if (dispatched.Destination!.Scheme == TransportConstants.Local && bus != null)
        {
            // A local queue runs it through its own pipeline in this async flow, so a test clock the session moved is
            // the time the handler reads, whatever thread the queue's worker is on
            var routed = new List<Envelope>();
            bus.CapturedOutgoing = routed;
            try
            {
                await context.EndpointFor(dispatched.Destination).SendAsync(dispatched.Message, options);
            }
            finally
            {
                bus.CapturedOutgoing = null;
            }

            foreach (var envelope in routed)
            {
                // GH-6347. A rescheduled retry runs as the attempt it was rescheduled for, so the error policy picks
                // up where it left off: the next delay, and the dead letter queue once the retries run out
                if (attempts > 0) envelope.Attempts = attempts;

                if (envelope.Sender is IPlaysScheduledMessages queue)
                {
                    await queue.PlayNowAsync(envelope);
                }
                else
                {
                    await envelope.StoreAndForwardAsync();
                }
            }

            return true;
        }

        await context.EndpointFor(dispatched.Destination).SendAsync(dispatched.Message, options);
        return false;
    }

    public RecordCollection Scheduled => new ScheduledActivityRecordCollection(MessageEventType.Scheduled, this);

    public RecordCollection Received => new(MessageEventType.Received, this);
    public RecordCollection Sent => new(MessageEventType.Sent, this);
    public RecordCollection ExecutionStarted => new(MessageEventType.ExecutionStarted, this);
    public RecordCollection ExecutionFinished => new(MessageEventType.ExecutionFinished, this);
    public RecordCollection MessageSucceeded => new(MessageEventType.MessageSucceeded, this);
    public RecordCollection MessageFailed => new(MessageEventType.MessageFailed, this);
    public RecordCollection NoHandlers => new(MessageEventType.NoHandlers, this);
    public RecordCollection NoRoutes => new(MessageEventType.NoRoutes, this);
    public RecordCollection MovedToErrorQueue => new(MessageEventType.MovedToErrorQueue, this);
    public RecordCollection AutoFaultsPublished => new(MessageEventType.AutoFaultPublished, this);
    public RecordCollection Requeued => new(MessageEventType.Requeued, this);
    public RecordCollection Executed => new(MessageEventType.ExecutionFinished, this);

    public RecordCollection Discarded => new(MessageEventType.Discarded, this);

    public void WatchOther(IHost host)
    {
        if (ReferenceEquals(host, _primaryHost))
        {
            return;
        }

        var runtime = host.GetRuntime();
        _otherHosts.Add(runtime);
        addHostRules(runtime);
    }

    public void WatchOther(IServiceProvider services)
    {
        if (ReferenceEquals(services, _primaryHost.Services))
        {
            return;
        }
        
        var runtime = (WolverineRuntime)services.GetRequiredService<IWolverineRuntime>();
        _otherHosts.Add(runtime);
        addHostRules(runtime);
    }
    
    public void AssertNoExceptionsWereThrown()
    {
        var exceptions = exceptionsSnapshot();
        if (exceptions.Length > 0)
        {
            throw new AggregateException(exceptions);
        }
    }

    public void AssertNotTimedOut()
    {
        if (IsCompleted())
        {
            return;
        }

        if (Status == TrackingStatus.TimedOut)
        {
            var message =
                BuildActivityMessage($"This {nameof(TrackedSession)} timed out before all activity completed.");

            throw new TimeoutException(message);
        }
    }

    /// <summary>
    /// Cap the diagnostic envelope-record grid at this many rows when reporting a timeout.
    /// A noisy test (e.g. a chaos-monkey'd integration scenario emitting thousands of
    /// alert / heartbeat / DLQ envelopes during the tracked window) can otherwise OOM
    /// the StringBuilder.ToString() inside Grid.Write before the timeout message is
    /// ever surfaced to the test — the OOM masks the real timeout cause.
    /// Truncate to the last <see cref="ActivityGridRowLimit"/> records (most recent
    /// = most useful for diagnosing where things hung), and surface the omitted count.
    /// </summary>
    internal const int ActivityGridRowLimit = 500;

    internal string BuildActivityMessage(string description)
    {
        var writer = new StringWriter();
        writer.WriteLine(description);
        writer.WriteLine("Activity detected:");

        var grid = new Grid<EnvelopeRecord>();

        var records = AllRecordsInOrder();

        if (records.Length == 0)
        {
            writer.WriteLine("No activity detected!");
        }
        else
        {
            if (records.Length > ActivityGridRowLimit)
            {
                var skipped = records.Length - ActivityGridRowLimit;
                writer.WriteLine($"(showing last {ActivityGridRowLimit} of {records.Length} envelope records — earlier {skipped} omitted for readability)");
                records = records[^ActivityGridRowLimit..];
            }
            writeGrid(grid, records, writer);
        }

        var ignored = Volatile.Read(ref _ignoredRecordCount);
        if (ignored > 0)
        {
            writer.WriteLine($"({ignored} envelope event(s) matched an ignore rule and are not shown or waited on)");
        }

        if (_conditions.Any())
        {
            writer.WriteLine();
            writer.WriteLine("Conditions:");
            foreach (var condition in _conditions) writer.WriteLine($"{condition} ({condition.IsCompleted()})");
        }

        var exceptions = exceptionsSnapshot();
        if (exceptions.Any())
        {
            writer.WriteLine();
            writer.WriteLine("Exceptions detected: ");
            foreach (var exception in exceptions)
            {
                writer.WriteLine(exception.ToString());
                writer.WriteLine();
            }
        }

        return writer.ToString();
    }

    private void writeGrid(Grid<EnvelopeRecord> grid, EnvelopeRecord[] records, StringWriter writer)
    {
        if (_otherHosts.Any())
        {
            grid.AddColumn("Service (Node Id)", x => $"{x.ServiceName} ({x.UniqueNodeId})");
        }

        grid.AddColumn("Message Id", x => x.Envelope?.Id.ToString() ?? string.Empty);
        grid.AddColumn("Message Type", x => x.Envelope?.MessageType ?? string.Empty);
        grid.AddColumn("Time (ms)", x => x.SessionTime.ToString(), true);

        grid.AddColumn("Event", x => x.MessageEventType.ToString());

        var text = grid.Write(records);
        writer.WriteLine(text);
    }

    private void setActiveSession(TrackedSession? session)
    {
        _primaryLogger.ActiveSession = session;
        foreach (var runtime in _otherHosts) runtime.ActiveSession = session;
    }
    
    public void AssertNoFailureAcksWereSent()
    {
        var records = AllRecordsInOrder().Where(x => x.Message is FailureAcknowledgement).ToArray();
        if (records.Any())
        {
            var writer = new StringWriter();
            writer.WriteLine($"{nameof(FailureAcknowledgement)} messages were detected. ");
            writer.WriteLine($"Configure the tracked activity with {nameof(TrackedSessionConfiguration.IgnoreFailureAcks)}() to ignore these failure acks in the test.");
            foreach (EnvelopeRecord record in records)
            {
                writer.WriteLine(record.Message!.As<FailureAcknowledgement>().Message);
            }

            throw new Exception(writer.ToString());
        }
        
    }

    public Task TrackAsync()
    {
        return ExecuteAndTrackAsync();
    }

    private void cleanUp()
    {
        setActiveSession(null);

        _stopwatch.Stop();
    }

    private void startTimeoutTracking()
    {
#pragma warning disable 4014
#pragma warning disable VSTHRD110
        Task.Factory.StartNew(async () =>
#pragma warning restore VSTHRD110
#pragma warning restore 4014
        {
            await Task.Delay(Timeout);

            Status = TrackingStatus.TimedOut;

            await _cancellation.CancelAsync();
        }, CancellationToken.None, TaskCreationOptions.RunContinuationsAsynchronously, TaskScheduler.Default);
    }
    
    public void MaybeRecord(MessageEventType messageEventType, Envelope envelope, string serviceName, Guid uniqueNodeId)
    {
        if (envelope.Message is ValueTask)
        {
            throw new Exception("Whatcha you doing Willis?");
        }

        // Ignore these
        if (isIgnored(envelope))
        {
            return;
        }

        // Really just doing this idempotently
        var history = _envelopes[envelope.Id];
        if (history.Records.Any(r =>
                r.MessageEventType == messageEventType && object.ReferenceEquals(r.Envelope, envelope)))
        {
            return;
        }
        
        Record(messageEventType, envelope, serviceName, uniqueNodeId);
    }

    public void Record(MessageEventType eventType, Envelope envelope, string? serviceName, Guid uniqueNodeId,
        Exception? ex = null)
    {
        // Ignore these
        if (isIgnored(envelope))
        {
            return;
        }

        var history = _envelopes[envelope.Id];

        var record = new EnvelopeRecord(eventType, envelope, _stopwatch.ElapsedMilliseconds, ex)
        {
            ServiceName = serviceName,
            UniqueNodeId = uniqueNodeId
        };
        record.DueAt = dueAtOf(envelope);

        // GH-6542. Judged on the session's clock, as DueAt is: a ScheduledTime comes from the application's clock
        // (GH-6174), so judged on the real clock, a native scheduled send under a clock pinned in the past was only Sent
        record.WasScheduled = isScheduledForLater(envelope);

        if (AlwaysTrackExternalTransports || _otherHosts.Any())
        {
            history.RecordCrossApplication(record,
                eventType == MessageEventType.Sent && leavesTheTrackedApplications(envelope));
        }
        else
        {
            history.RecordLocally(record);
        }

        foreach (var condition in _conditions) condition.Record(record);

        // GH-6557. Not a Discarded record's, GH-7033 nor an ExecutionFinished record's: see AllExceptions()
        if (ex != null && countsAsDetected(eventType))
        {
            lock (_exceptions)
            {
                _exceptions.Add(ex);
            }
        }

        // Auto-fault detection: if this is a Sent event for an envelope that the failure
        // pipeline auto-published as a Fault<T>, also record an AutoFaultPublished event
        // for assertion via ITrackedSession.AutoFaultsPublished.
        if (eventType == MessageEventType.Sent
            && envelope.Headers.TryGetValue(FaultHeaders.AutoPublished, out var marker)
            && marker == "true")
        {
            var autoFaultRecord = new EnvelopeRecord(MessageEventType.AutoFaultPublished, envelope,
                _stopwatch.ElapsedMilliseconds, null)
            {
                ServiceName = serviceName,
                UniqueNodeId = uniqueNodeId
            };

            if (AlwaysTrackExternalTransports || _otherHosts.Any())
            {
                history.RecordCrossApplication(autoFaultRecord);
            }
            else
            {
                history.RecordLocally(autoFaultRecord);
            }

            foreach (var condition in _conditions) condition.Record(autoFaultRecord);
        }

        if (IsCompleted())
        {
            Status = TrackingStatus.Completed;
        }
    }

    // GH-6609. Whether a message sent to a real transport leaves the applications this session tracks, so that no
    // tracked host will ever receive it and the send is complete as soon as it is sent. True when no tracked host
    // listens at the destination itself and either the destination names an external system (.ExternalSystem(...))
    // or no listener of any tracked host could receive it (Endpoint.couldBeReceivedAt). A send that a tracked host
    // could receive, such as a round trip through a broker, still waits for that host to receive it
    private bool leavesTheTrackedApplications(Envelope envelope)
    {
        if (envelope.Destination is not { } destination) return false;
        if (destination.Scheme == TransportConstants.Local) return false;

        var endpoint = envelope.Sender?.Endpoint ?? endpointFor(destination);
        if (endpoint == null) return false;

        Endpoint[] listeners;
        try
        {
            listeners = trackedListeners().ToArray();
        }
        catch (InvalidOperationException)
        {
            // A transport's endpoints changed while they were read, as an endpoint built at runtime can: wait for the
            // receive, as a session always did, rather than fail the send being recorded
            return false;
        }

        if (listeners.Any(x => x.Uri == destination || x.Uri == endpoint.Uri)) return false;

        if (endpoint.ExternalSystemName.IsNotEmpty()) return true;

        // A system listener (a reply or control queue) is never the target of an application's routing
        return !listeners.Any(x => x.Role == EndpointRole.Application && endpoint.couldBeReceivedAt(x, envelope));
    }

    private IEnumerable<WolverineRuntime> trackedRuntimes()
    {
        yield return _primaryLogger;
        foreach (var runtime in _otherHosts) yield return runtime;
    }

    private Endpoint? endpointFor(Uri destination)
    {
        foreach (var runtime in trackedRuntimes())
        {
            // Another tracked host may not have the destination's transport at all
            if (runtime.Options.Transports.ForScheme(destination.Scheme) is not { } transport) continue;
            if (transport.TryGetEndpoint(destination) is { } endpoint) return endpoint;
        }

        return null;
    }

    // Every listener of every tracked host: the configured ones, and any started at runtime
    private IEnumerable<Endpoint> trackedListeners()
    {
        foreach (var runtime in trackedRuntimes())
        {
            foreach (var endpoint in runtime.Options.Transports.AllEndpoints())
            {
                if (endpoint.IsListener) yield return endpoint;
            }

            foreach (var agent in runtime.Endpoints.ActiveListeners()) yield return agent.Endpoint;
        }
    }

    /// <summary>
    /// GH-6347. The envelope's error policy rescheduled it to run again at <paramref name="scheduledTime" />. A retry that
    /// comes due before this session would time out keeps the session waiting for it, as it always has. One that does
    /// not is the message being scheduled: its execution is settled, <see cref="Scheduled" /> shows it, and
    /// <see cref="PlayScheduledMessagesAsync(TimeSpan, TimeSpan?, bool)" /> plays it with the retries it has left
    /// </summary>
    internal void RecordScheduledRetry(Envelope envelope, DateTimeOffset scheduledTime, string? serviceName,
        Guid uniqueNodeId)
    {
        if (isIgnored(envelope)) return;

        // The application's scheduler waits this long, in real time, before it runs the retry
        var dueAt = dueAtOf(scheduledTime);
        if (dueAt - clock.Now < Timeout - _stopwatch.Elapsed) return;

        var history = _envelopes[envelope.Id];
        var record = new EnvelopeRecord(MessageEventType.Scheduled, envelope, _stopwatch.ElapsedMilliseconds, null)
        {
            ServiceName = serviceName,
            UniqueNodeId = uniqueNodeId,
            IsScheduledRetry = true,
            DueAt = dueAt
        };

        if (AlwaysTrackExternalTransports || _otherHosts.Any())
        {
            history.RecordCrossApplication(record);
        }
        else
        {
            history.RecordLocally(record);
        }

        foreach (var condition in _conditions) condition.Record(record);

        if (IsCompleted())
        {
            Status = TrackingStatus.Completed;
        }
    }

    public bool IsCompleted()
    {
        if (!_executionComplete) return false;

        if (_conditions.Any())
        {
            // ALL of the conditions, not ANY. This used to short-circuit on the first satisfied
            // condition, which made the final All(...) check below unreachable and silently broke
            // every session that registers more than one condition -- e.g. three chained
            // WaitForMessageToBeReceivedAt calls for a fan-out exchange returned as soon as the
            // FIRST receiver handled the message, so assertions against the other two receivers'
            // state raced the handlers that were still running. With a single condition ANY and ALL
            // are the same, which is why this survived: almost every session registers just one.
            // GH-3824.
            return _conditions.All(x => x.IsCompleted());
        }

        // The envelope histories are a snapshot, so a handler can send cascading messages and then finish
        // while this check runs. Histories are only ever added, so check again until none appeared meanwhile.
        while (true)
        {
            var histories = _envelopes.ToArray();
            if (!histories.All(x => x.IsComplete())) return false;
            if (_envelopes.Count == histories.Length) return true;
        }
    }

    public void LogException(Exception exception, string? serviceName, object? correlationId = null)
    {
        // The pipeline reports an exception it could not otherwise attribute by the envelope's id alone. If
        // an ignore rule already matched that envelope, the exception belongs to ignored traffic too.
        if (correlationId is Guid envelopeId && _ignoredEnvelopeIds.ContainsKey(envelopeId))
        {
            return;
        }

        Debug.WriteLine($"Exception Occurred in {serviceName}: {exception}");
        lock (_exceptions)
        {
            _exceptions.Add(exception);
        }
    }

    public void AddCondition(ITrackedCondition condition)
    {
        Debug.WriteLine($"Condition Added: {condition}");
        _conditions.Add(condition);
    }

    public override string ToString()
    {
        var conditions = $"Conditions:\n{_conditions.Select(x => x.ToString())!.Join("\n")}";
        var activity = $"Activity:\n{AllRecordsInOrder().Select(x => x.ToString()).Join("\n")}";
        var exceptions = $"Exceptions:\n{exceptionsSnapshot().Select(x => x.ToString()).Join("\n")}";

        return $"{conditions}\n\n{activity}\\{exceptions}";
    }

    public void IgnoreMessageTypes(Func<Type, bool> filter)
    {
        _ignoreMessageRules.Add(filter);
    }

    public void IgnoreEnvelopes(Func<Envelope, bool> filter)
    {
        _ignoreEnvelopeRules.Add(filter);
    }

    public IReadOnlyList<AppendedEvents> AppendedEvents
    {
        get
        {
            lock (_appended)
            {
                return _appended.ToArray();
            }
        }
    }

    public IReadOnlyList<ConcurrentAppendRecord> ConcurrentAppends
    {
        get
        {
            lock (_concurrentAppends)
            {
                return _concurrentAppends.ToArray();
            }
        }
    }

    internal void RecordConcurrentAppend(ConcurrentAppendRecord record)
    {
        lock (_concurrentAppends)
        {
            _concurrentAppends.Add(record);
        }
    }

    internal void RecordAppendedEvents(AppendedEvents appended)
    {
        if (appended.Envelope is not null && isIgnored(appended.Envelope)) return;

        lock (_appended)
        {
            _appended.Add(appended);
        }
    }

    public IReadOnlyList<LoadedBoundary> LoadedBoundaries
    {
        get
        {
            lock (_boundaries)
            {
                return _boundaries.ToArray();
            }
        }
    }

    internal void RecordLoadedBoundary(LoadedBoundary boundary)
    {
        if (boundary.Envelope is not null && isIgnored(boundary.Envelope)) return;

        lock (_boundaries)
        {
            _boundaries.Add(boundary);
        }
    }

    public void LogStatus(string message)
    {
        var record = new EnvelopeRecord(MessageEventType.Status, null, _stopwatch.ElapsedMilliseconds, null);
        lock (_statuses)
        {
            _statuses.Add(record);
        }
    }
}

internal class HostWrapper : IHost
{
    public HostWrapper(IServiceProvider services)
    {
        Services = services;
    }

    public void Dispose()
    {
        if (Services is IDisposable disposable) disposable.Dispose();
    }

    public Task StartAsync(CancellationToken cancellationToken = new CancellationToken())
    {
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken = new CancellationToken())
    {
        return Task.CompletedTask;
    }

    public IServiceProvider Services { get; }
}