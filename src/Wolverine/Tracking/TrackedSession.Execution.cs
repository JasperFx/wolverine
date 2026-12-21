using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Runtime;

namespace Wolverine.Tracking;

internal partial class TrackedSession
{
    internal TrackedSession(TrackedSession parent,
        Func<IWolverineRuntime, IMessageContext, CancellationToken, Task> func)
    {
        _stopwatch = parent._stopwatch;
        _primaryHost = parent._primaryHost;
        _otherHosts.AddRange(parent._otherHosts);
        _primaryLogger = parent._primaryLogger;
        _ignoreMessageRules.AddRange(parent._ignoreMessageRules);
        _ignoreEnvelopeRules.AddRange(parent._ignoreEnvelopeRules);
        _ignoreSystemCommands = parent._ignoreSystemCommands;
        _hostRules.AddRange(parent._hostRules);
        _applyHostRules = parent._applyHostRules;
        _source = new();

        // GH-6376. A stage runs under the session's own limits: without these it kept the 5 second default
        // Timeout and asserted on a timeout the session had opted out of with DoNotAssertOnTimeout()
        Timeout = parent.Timeout;
        AssertNoTimeout = parent.AssertNoTimeout;

        AssertAnyFailureAcknowledgements = parent.AssertAnyFailureAcknowledgements;
        AssertNoExceptions = false;
        AlwaysTrackExternalTransports = parent.AlwaysTrackExternalTransports;
        CorrelationId = parent.CorrelationId;
        _clock = parent.clock;

        // GH-6555. A stage is part of the session it belongs to
        _ignoreFromBeforeTheSession = parent._ignoreFromBeforeTheSession;
        _startedAt = parent._startedAt;

        Execution = c => func(_primaryLogger, c, _cancellation.Token);
    }
    
    internal async Task executeStageAsync(Func<IMessageContext, Task> execution)
    {
        await using var scope = _primaryHost.Services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<IMessageContext>();
        if (CorrelationId is not null) context.CorrelationId = CorrelationId;
        await execution(context).WaitAsync(Timeout).ConfigureAwait(false);
    }
    
    public async Task ExecuteAndTrackAsync()
    {
        // GH-6555. Before anything can be recorded: an envelope sent before now is from before the session. A stage
        // keeps the start of the session it belongs to
        // GH-6821: on the application's clock, which stamps every envelope's SentAt
        if (_startedAt == DateTimeOffset.MinValue) _startedAt = _primaryLogger.DurabilitySettings.Clock.GetUtcNow();
        setActiveSession(this);

        // GH-5664. Fix the session's clock before anything is recorded against it
        _ = clock;
        
        foreach (var before in Befores)
        {
            await before(_primaryLogger, _cancellation.Token).ConfigureAwait(false);
        }

        _stopwatch.Start();

        try
        {
            await executeStageAsync(Execution).ConfigureAwait(false);
            _executionComplete = true;
        }
        catch (TimeoutException e)
        {
            cleanUp();

            var message =
                BuildActivityMessage($"This {nameof(TrackedSession)} timed out before all activity completed.");

            throw new TimeoutException(message, e);
        }
        catch (Exception)
        {
            cleanUp();
            throw;
        }

        // This is for race conditions if the activity manages to finish really fast
        if (IsCompleted())
        {
            Status = TrackingStatus.Completed;
        }
        else
        {
            startTimeoutTracking();
            await _source.Task.ConfigureAwait(false);
        }

        while (SecondaryStages.Any())
        {
            var child = SecondaryStages.Dequeue();
            await child.ExecuteAsync().ConfigureAwait(false);
        }
        
        cleanUp();

        if (AssertNoExceptions)
        {
            AssertNoExceptionsWereThrown();
        }

        if (AssertAnyFailureAcknowledgements)
        {
            AssertNoFailureAcksWereSent();
        }

        // GH-4125: gated on its own flag, deliberately NOT on AssertNoExceptions. The session's own timeout is
        // not one of the "exceptions detected during the message activity" that
        // DoNotAssertOnExceptionsDetected() opts out of -- it is this harness reporting that the
        // activity never finished. Sharing the flag meant a resiliency test, which reaches for that
        // method for its documented reason (handlers are *expected* to throw), silently also opted out
        // of the only assertion that would catch the session completing none of its work. The failure
        // mode was a permanently green test over a session that did nothing, so it could sit in a suite
        // indefinitely. The TimeoutException carries the full activity grid, conditions and captured
        // exceptions, so throwing it loses nothing a returned session would have shown. A test that
        // genuinely expects the activity not to happen opts out by name with DoNotAssertOnTimeout().
        if (AssertNoTimeout)
        {
            AssertNotTimedOut();
        }
    }

    internal interface ISecondStateExecution
    {
        Task ExecuteAsync();
    }

    internal class SecondaryAction : ISecondStateExecution
    {
        private readonly TrackedSession _parent;
        private readonly Func<IWolverineRuntime, CancellationToken, Task> _func;

        public SecondaryAction(TrackedSession parent, Func<IWolverineRuntime, CancellationToken, Task> func)
        {
            _parent = parent;
            _func = func;
        }

        public async Task ExecuteAsync()
        {
            await _func(_parent._primaryLogger, _parent._cancellation.Token).ConfigureAwait(false);
        }
    }

    internal class SecondaryStage : ISecondStateExecution
    {
        private readonly TrackedSession _parent;
        private readonly Func<IWolverineRuntime, IMessageContext, CancellationToken, Task> _func;

        public SecondaryStage(TrackedSession parent, Func<IWolverineRuntime, IMessageContext, CancellationToken, Task> func)
        {
            _parent = parent;
            _func = func;
        }

        public async Task ExecuteAsync()
        {
            var child = new TrackedSession(_parent, _func);
            await child.ExecuteAndTrackAsync().ConfigureAwait(false);

            // Copy in children data
            foreach (var envelopeHistory in child._envelopes)
            {
                _parent._envelopes[envelopeHistory.EnvelopeId] = envelopeHistory;
            }

            // GH-6386. The child never asserts on exceptions itself. Hand what it recorded to the parent, whose own
            // assertion (and DoNotAssertOnExceptionsDetected()) governs them exactly as it does the main action's.
            // The child applied the parent's ignore rules while recording, so an ignored envelope's exception is
            // not here. IgnoreExceptionsInStages() restores the 6.x behaviour of dropping them.
            if (_parent.AssertNoExceptionsInStages)
            {
                var exceptions = child.exceptionsSnapshot();
                lock (_parent._exceptions)
                {
                    foreach (var exception in exceptions) _parent._exceptions.Add(exception);
                }
            }
        }
    }
}