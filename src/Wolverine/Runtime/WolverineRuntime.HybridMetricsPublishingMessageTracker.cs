using JasperFx.Blocks;
using JasperFx.Core.Reflection;
using Wolverine.Logging;
using Wolverine.Runtime.Metrics;

namespace Wolverine.Runtime;

public partial class WolverineRuntime
{
    internal class HybridMetricsPublishingMessageTracker : IMessageTracker
    {
        private readonly WolverineRuntime _runtime;
        private readonly IBlock<IHandlerMetricsData> _sink;

        public HybridMetricsPublishingMessageTracker(WolverineRuntime runtime, IBlock<IHandlerMetricsData> sink)
        {
            _runtime = runtime;
            _sink = sink;
        }
        
        public void LogException(Exception ex, object? correlationId = null, string message = "Exception detected:")
        {
            _runtime.LogException(ex, correlationId, message);
        }

        public void Sent(Envelope envelope)
        {
            _runtime.Sent(envelope);
        }

        public void Received(Envelope envelope)
        {
            _runtime.Received(envelope);
        }
        
        public void LogStatus(string message)
        {
            _runtime.ActiveSession?.LogStatus(message);
        }

        public void ExecutionStarted(Envelope envelope)
        {
            _runtime.ExecutionStarted(envelope);
        }

        public void ExecutionFinished(Envelope envelope)
        {
            var executionTime = envelope.StopTiming();
            recordExecutionTime(envelope, executionTime);
            _runtime.ExecutionFinished(envelope, executionTime);
        }

        // GH-5944: a failed attempt is still an execution, exactly as in the CritterWatch (Direct)
        // tracker, so Failures / Executions is a failure rate over attempts in both modes. Without
        // the execution, a message retried many times read as hundreds of failures against a
        // handful of executions.
        public void ExecutionFinished(Envelope envelope, Exception exception)
        {
            var executionTime = envelope.StopTiming();
            recordExecutionTime(envelope, executionTime);
            _runtime.ExecutionFinished(envelope, exception, executionTime);
            _sink.Post(new RecordFailure(exception.GetType().FullNameInCode(), envelope.TenantId!));
        }

        private void recordExecutionTime(Envelope envelope, double executionTime)
        {
            if (executionTime >= 0)
            {
                // RecordExecutionTime stays whole-ms (it's on the CritterWatch wire); rounding
                // instead of the old truncate-then-drop keeps sub-millisecond executions counted
                _sink.Post(new RecordExecutionTime((long)Math.Round(executionTime), envelope.TenantId!));
            }
        }

        public void MessageSucceeded(Envelope envelope)
        {
            if (envelope.SentAt != default)
            {
                var time = _runtime.DurabilitySettings.Clock.GetUtcNow().Subtract(envelope.SentAt.ToUniversalTime()).TotalMilliseconds;
                _sink.Post(new RecordEffectiveTime(time, envelope.TenantId!));
            }

            _runtime.MessageSucceeded(envelope);
        }

        public void MessageFailed(Envelope envelope, Exception ex)
        {
            if (envelope.SentAt != default)
            {
                var time = _runtime.DurabilitySettings.Clock.GetUtcNow().Subtract(envelope.SentAt.ToUniversalTime()).TotalMilliseconds;
                _sink.Post(new RecordEffectiveTime(time, envelope.TenantId!));
            }
            // Deliberately NOT posting RecordDeadLetter here — see the identical
            // note in WolverineRuntime.DirectMetrics.MessageFailed (CritterWatch
            // GH-721): only MovedToErrorQueue marks a real dead letter.

            _runtime.MessageFailed(envelope, ex);
        }

        public void NoHandlerFor(Envelope envelope)
        {
            _runtime.NoHandlerFor(envelope);
        }

        public void NoRoutesFor(Envelope envelope)
        {
            _runtime.NoRoutesFor(envelope);
        }

        public void MovedToErrorQueue(Envelope envelope, Exception ex)
        {
            _runtime.MovedToErrorQueue(envelope, ex);
            _sink.Post(new RecordDeadLetter(ex.GetType().FullNameInCode(), envelope.TenantId!));
        }

        public void DiscardedEnvelope(Envelope envelope)
        {
            _runtime.DiscardedEnvelope(envelope);
        }

        public void DiscardedEnvelope(Envelope envelope, Exception exception)
        {
            _runtime.DiscardedEnvelope(envelope, exception);
        }

        public void Requeued(Envelope envelope)
        {
            _runtime.Requeued(envelope);
        }
    }
}