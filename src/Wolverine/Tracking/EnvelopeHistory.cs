using System.Diagnostics;
using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace Wolverine.Tracking;

internal class EnvelopeHistory
{
    // Records arrive concurrently from parallel transport listener threads (e.g. multiple
    // Rabbit MQ queues) when external transports are tracked, so every access to _records
    // has to be synchronized
    private readonly object _lock = new();
    private readonly List<EnvelopeRecord> _records = new();

    public EnvelopeHistory(Guid envelopeId)
    {
        EnvelopeId = envelopeId;
    }

    public Guid EnvelopeId { get; }

    public object? Message
    {
        get
        {
            lock (_lock)
            {
                return _records
                    .FirstOrDefault(x => x.Envelope!.Message != null)?.Envelope!.Message;
            }
        }
    }

    public IEnumerable<EnvelopeRecord> Records
    {
        get
        {
            lock (_lock)
            {
                return _records.ToArray();
            }
        }
    }

    private EnvelopeRecord? lastOf(MessageEventType eventType)
    {
        return _records.LastOrDefault(x => x.MessageEventType == eventType);
    }

    private void markLastCompleted(MessageEventType eventType)
    {
        var record = lastOf(eventType);
        if (record != null)
        {
            record.IsComplete = true;
        }
    }

    /// <summary>
    ///     Tracks activity for coordinating the testing of a single Wolverine
    ///     application
    /// </summary>
    /// <param name="eventType"></param>
    /// <param name="envelope"></param>
    /// <param name="sessionTime"></param>
    /// <param name="serviceName"></param>
    /// <param name="exception"></param>
    // ReSharper disable once CyclomaticComplexity
    public void RecordLocally(EnvelopeRecord record)
    {
        lock (_lock)
        {
            switch (record.MessageEventType)
            {
                case MessageEventType.Sent:
                    // Not tracking anything outgoing
                    // when it's testing locally. GH-6517: a send to another transport is complete as soon as it is
                    // sent, but it is a send, not a scheduled message
                    if (record.Envelope!.Destination?.Scheme != TransportConstants.Local)
                    {
                        record.IsComplete = true;
                    }

                    // Scheduled for later: a scheduled envelope, or the wrapper a transport that cannot schedule
                    // natively hands to the local durable queue
                    if (record.Envelope.Status == EnvelopeStatus.Scheduled ||
                        record.Envelope.MessageType == TransportConstants.ScheduledEnvelope)
                    {
                        record.WasScheduled = true;
                        record.IsComplete = true;
                    }

                    break;

                case MessageEventType.Received:
                    if (record.Envelope!.Destination?.Scheme == TransportConstants.Local)
                    {
                        markLastCompleted(MessageEventType.Sent);
                    }

                    break;

                case MessageEventType.ExecutionStarted:
                    // Nothing special here
                    break;


                case MessageEventType.ExecutionFinished:
                    markLastCompleted(MessageEventType.ExecutionStarted);
                    record.IsComplete = true;
                    break;

                case MessageEventType.NoHandlers:
                case MessageEventType.NoRoutes:
                case MessageEventType.MessageFailed:
                case MessageEventType.MessageSucceeded:
                case MessageEventType.Discarded:
                case MessageEventType.MovedToErrorQueue:
                    // The message is complete
                    foreach (var envelopeRecord in _records) envelopeRecord.IsComplete = true;

                    record.IsComplete = true;

                    break;

                case MessageEventType.Requeued:
                    // Do nothing, just informative
                    break;

                case MessageEventType.Scheduled:
                    // GH-6347. Rescheduled for a retry the session would time out waiting for: this execution is
                    // settled, and the message is scheduled, like any other scheduled message
                    foreach (var envelopeRecord in _records) envelopeRecord.IsComplete = true;

                    record.WasScheduled = true;
                    record.IsComplete = true;
                    break;

                case MessageEventType.AutoFaultPublished:
                    // Informational marker derived from the outgoing Sent envelope; never blocks completion.
                    record.IsComplete = true;
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(record.MessageEventType), record.MessageEventType,
                        null);
            }

            _records.Add(record);
        }
    }

    /// <param name="record"></param>
    /// <param name="leavesTheTrackedApplications">
    ///     GH-6609. For a Sent record: no application the session tracks will receive the message, because its
    ///     destination is an external system or nothing tracked listens to it
    /// </param>
    public void RecordCrossApplication(EnvelopeRecord record, bool leavesTheTrackedApplications = false)
    {
        lock (_lock)
        {
            switch (record.MessageEventType)
            {
                case MessageEventType.Sent:
                    if (record.Envelope!.Status == EnvelopeStatus.Scheduled)
                    {
                        record.WasScheduled = true;
                        record.IsComplete = true;

                        record.TryUseInnerFromScheduledEnvelope();
                    }

                    // GH-6543. Sent through a stubbed transport (StubAllExternalTransports()), so it is never received:
                    // complete as soon as it is sent
                    if (NullSender.SendsNowhere(record.Envelope!.Sender))
                    {
                        record.IsComplete = true;
                    }

                    // GH-6609. Sent to an external system, or to a destination no tracked application listens to, so
                    // no tracked application will receive it: complete as soon as it is sent, as a stubbed send is
                    if (leavesTheTrackedApplications)
                    {
                        record.IsComplete = true;
                    }

                    // This can be out of order with Rabbit MQ *somehow*, so:
                    var received = _records.LastOrDefault(x => x.MessageEventType == MessageEventType.Received);
                    if (received != null)
                    {
                        record.IsComplete = true;
                    }

                    break;

                case MessageEventType.ExecutionStarted:
                    break;

                case MessageEventType.Received:
                    markLastCompleted(MessageEventType.Sent);
                    break;


                case MessageEventType.ExecutionFinished:
                    markLastCompleted(MessageEventType.ExecutionStarted, record.UniqueNodeId);
                    record.IsComplete = true;
                    break;

                case MessageEventType.MovedToErrorQueue:
                case MessageEventType.MessageFailed:
                case MessageEventType.Discarded:
                case MessageEventType.MessageSucceeded:
                    // The message is complete
                    for (var i = 0; i < _records.Count; i++)
                    {
                        if (_records[i].UniqueNodeId == record.UniqueNodeId)
                            _records[i].IsComplete = true;
                    }

                    record.IsComplete = true;

                    break;

                case MessageEventType.NoHandlers:
                case MessageEventType.NoRoutes:
                    record.IsComplete = true;
                    break;

                case MessageEventType.Requeued:
                    break;

                case MessageEventType.Scheduled:
                    // GH-6347. Rescheduled for a retry the session would time out waiting for: the execution on that
                    // node is settled, and the message is scheduled
                    for (var i = 0; i < _records.Count; i++)
                    {
                        if (_records[i].UniqueNodeId == record.UniqueNodeId)
                            _records[i].IsComplete = true;
                    }

                    record.WasScheduled = true;
                    record.IsComplete = true;
                    break;

                case MessageEventType.AutoFaultPublished:
                    // Informational marker derived from the outgoing Sent envelope; never blocks completion.
                    record.IsComplete = true;
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(record.MessageEventType), record.MessageEventType,
                        null);
            }

            _records.Add(record);
        }
    }

    private void markLastCompleted(MessageEventType eventType, Guid uniqueNodeId)
    {
        var record = _records.LastOrDefault(x => x.MessageEventType == eventType && x.UniqueNodeId == uniqueNodeId);
        if (record != null)
        {
            record.IsComplete = true;
        }
    }

    public bool IsComplete()
    {
        lock (_lock)
        {
            for (var i = 0; i < _records.Count; i++)
            {
                if (!_records[i].IsComplete) return false;
            }

            return true;
        }
    }

    public bool Has(MessageEventType eventType)
    {
        lock (_lock)
        {
            for (var i = 0; i < _records.Count; i++)
            {
                if (_records[i].MessageEventType == eventType) return true;
            }

            return false;
        }
    }

    public object? MessageFor(MessageEventType eventType)
    {
        lock (_lock)
        {
            return _records.Where(x => x.MessageEventType == eventType)
                .LastOrDefault(x => x.Envelope!.Message != null)?.Envelope!.Message;
        }
    }

    public override string ToString()
    {
        return $"{nameof(EnvelopeId)}: {EnvelopeId}";
    }
}
