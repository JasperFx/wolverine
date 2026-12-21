using System.Globalization;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.DeadLetterManagement;

namespace Wolverine.Transports;

public static class DeadLetterQueueConstants
{
    /// <summary>
    /// Stamps the envelope headers with standard failure metadata from the given exception:
    /// exception type, message, truncated stack trace, the time of the failure, and the
    /// original destination (plus partition/offset for partitioned brokers like Kafka)
    /// the message was received from. See GH-3474.
    /// </summary>
    public static void StampFailureMetadata(Envelope envelope, Exception exception)
    {
        StampFailureMetadata(envelope, exception, null);
    }

    /// <summary>
    /// Stamps the envelope headers with standard failure metadata from the given exception, including the
    /// failure group computed by <paramref name="fingerprinter"/> (GH-5209). See GH-3474.
    /// </summary>
    /// <param name="envelope"></param>
    /// <param name="exception"></param>
    /// <param name="fingerprinter">Computes the failure group. The default fingerprinter is used if this is null</param>
    public static void StampFailureMetadata(Envelope envelope, Exception exception,
        IDeadLetterFingerprinter? fingerprinter)
    {
        envelope.Headers[ExceptionTypeHeader] = exception.GetType().FullName ?? "Unknown";
        envelope.Headers[ExceptionMessageHeader] = exception.Message;
        envelope.Headers[ExceptionStackHeader] = TruncateStackTrace(exception.StackTrace);
        // GH-6821: the application's clock, which the runtime sets on every envelope it handles.
        // wall clock: only an envelope the runtime never touched has no Clock
        envelope.Headers[FailedAtHeader] = (envelope.Clock?.GetUtcNow() ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds()
            .ToString(CultureInfo.InvariantCulture);

        if (envelope.Destination != null)
        {
            envelope.Headers[OriginalDestinationHeader] = envelope.Destination.ToString();
        }

        if (envelope.PartitionId.HasValue)
        {
            envelope.Headers[OriginalPartitionHeader] =
                envelope.PartitionId.Value.ToString(CultureInfo.InvariantCulture);
            envelope.Headers[OriginalOffsetHeader] = envelope.Offset.ToString(CultureInfo.InvariantCulture);
        }

        DeadLetterFingerprinting.Apply(fingerprinter, envelope, exception);
    }

    /// <summary>
    /// Replaces the exception headers with the exception an <see cref="IDeadLetterInterceptor"/> chose to persist,
    /// honouring <see cref="IDeadLetterExceptionInfo"/>, and leaves every other failure header as stamped
    /// </summary>
    internal static void StampInterceptedException(Envelope envelope, Exception? exception)
    {
        if (exception == null)
        {
            envelope.Headers.Remove(ExceptionTypeHeader);
            envelope.Headers.Remove(ExceptionMessageHeader);
            envelope.Headers.Remove(ExceptionStackHeader);
            return;
        }

        envelope.Headers[ExceptionTypeHeader] = exception.DeadLetterExceptionType() ?? "Unknown";
        envelope.Headers[ExceptionMessageHeader] = exception.DeadLetterExceptionMessage();
        envelope.Headers[ExceptionStackHeader] = TruncateStackTrace(exception.StackTrace);
    }

    /// <summary>
    /// Caps the stamped stack trace so the header stays within broker header/attribute
    /// size limits
    /// </summary>
    public static string TruncateStackTrace(string? stackTrace)
    {
        if (stackTrace == null) return string.Empty;
        if (stackTrace.Length <= MaxStackTraceLength) return stackTrace;

        return stackTrace[..MaxStackTraceLength] + TruncationMarker;
    }

    /// <summary>
    /// Maximum number of characters of the exception stack trace that will be stamped
    /// into the exception-stack header
    /// </summary>
    public const int MaxStackTraceLength = 8192;

    /// <summary>
    /// Appended to the exception-stack header value when the stack trace was cut off
    /// at MaxStackTraceLength characters
    /// </summary>
    public const string TruncationMarker = "... (truncated)";

    /// <summary>
    /// All header keys stamped by StampFailureMetadata, for transports that need to copy
    /// the diagnostic headers onto a broker-native dead letter operation (e.g. Azure
    /// Service Bus propertiesToModify)
    /// </summary>
    public static readonly string[] DiagnosticHeaders =
    [
        ExceptionTypeHeader,
        ExceptionMessageHeader,
        ExceptionStackHeader,
        FailedAtHeader,
        OriginalDestinationHeader,
        OriginalPartitionHeader,
        OriginalOffsetHeader,
        FailureGroupHeader,
        FailureTitleHeader
    ];

    /// <summary>
    /// GH-5556. Header key for why Wolverine dead lettered the message, when it has more to say than the exception:
    /// <see cref="CompensatedTag"/>, <see cref="CompensationFailedTag"/> or <see cref="CompensationSagaMissingTag"/>.
    /// The message stores record it as <see cref="Wolverine.Persistence.Durability.DeadLetterEnvelope.Tag"/>
    /// </summary>
    public const string DeadLetterTagHeader = "wolverine.dead-letter.tag";

    /// <summary>
    /// GH-5556. A saga's own handler failed, and the saga compensated it
    /// </summary>
    public const string CompensatedTag = "compensated";

    /// <summary>
    /// GH-5556. A saga's compensation failed too: its own failed handler, or a failure a downstream step reported
    /// </summary>
    public const string CompensationFailedTag = "compensation-failed";

    /// <summary>
    /// GH-5556. A saga's own handler failed, and the saga was gone (completed or deleted) by the time it could be
    /// compensated
    /// </summary>
    public const string CompensationSagaMissingTag = "compensation-saga-missing";

    /// <summary>
    /// GH-5556. The widest tag the relational dead letter tables hold
    /// </summary>
    public const int MaxDeadLetterTagLength = 100;

    /// <summary>
    /// GH-5556. The tag to record for a dead letter, from <see cref="DeadLetterTagHeader"/>. A tag wider than
    /// <see cref="MaxDeadLetterTagLength"/> is left out rather than truncated, so the dead letter is never refused for it
    /// </summary>
    public static string? DeadLetterTagOf(Envelope envelope)
    {
        if (!envelope.HasHeaders || !envelope.Headers.TryGetValue(DeadLetterTagHeader, out var tag)) return null;
        return tag is { Length: > 0 and <= MaxDeadLetterTagLength } ? tag : null;
    }

    /// <summary>
    /// The default queue/topic name used for dead letter queues across all transports.
    /// </summary>
    public const string DefaultQueueName = "wolverine-dead-letter-queue";

    /// <summary>
    /// Header key for the full type name of the exception that caused the message to fail.
    /// </summary>
    public const string ExceptionTypeHeader = "exception-type";

    /// <summary>
    /// Header key for the exception message.
    /// </summary>
    public const string ExceptionMessageHeader = "exception-message";

    /// <summary>
    /// Header key for the exception stack trace, truncated to MaxStackTraceLength characters.
    /// </summary>
    public const string ExceptionStackHeader = "exception-stack";

    /// <summary>
    /// Header key for the Unix timestamp in milliseconds when the failure occurred.
    /// </summary>
    public const string FailedAtHeader = "failed-at";

    /// <summary>
    /// Header key for the Wolverine endpoint Uri the message was originally received from
    /// before it was moved to a dead letter or retry destination.
    /// </summary>
    public const string OriginalDestinationHeader = "original-destination";

    /// <summary>
    /// Header key for the broker partition the message was originally received from, when
    /// the transport is partitioned (e.g. Kafka).
    /// </summary>
    public const string OriginalPartitionHeader = "original-partition";

    /// <summary>
    /// Header key for the broker offset of the originally received message, when the
    /// transport tracks offsets (e.g. Kafka).
    /// </summary>
    public const string OriginalOffsetHeader = "original-offset";

    public const string OriginalExchangeHeader = "original-exchange";

    public const string OriginalRoutingKeyHeader = "original-routing-key";

    /// <summary>
    /// Header key for the failure group of a dead lettered message. See <see cref="IDeadLetterFingerprinter"/>.
    /// </summary>
    public const string FailureGroupHeader = "failure-group";

    /// <summary>
    /// Header key for the human readable title of the failure group of a dead lettered message.
    /// </summary>
    public const string FailureTitleHeader = "failure-title";
}
