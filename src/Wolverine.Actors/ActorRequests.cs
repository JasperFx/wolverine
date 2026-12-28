using JasperFx.Core;

namespace Wolverine.Actors;

/// <summary>
///     GH-6940. Delivered to an actor's own mailbox when no reply came in time for a request it made with
///     <c>Request()</c>. Exactly one of the reply or this is handled for a reply that arrives in time; a reply that
///     arrives after this was handled is still delivered, so its handler must allow for that
/// </summary>
/// <param name="RequestId">The id <c>Request()</c> returned</param>
/// <param name="Request">The request that got no reply in time</param>
public sealed record RequestTimedOut<TRequest>(Guid RequestId, TRequest Request);

/// <summary>
///     GH-6940. Reads the request-then-continue headers of an envelope
/// </summary>
public static class ActorRequests
{
    /// <summary>
    ///     The id of the request a reply answers, as <c>Request()</c> returned it, or null when the envelope is not a
    ///     request or a reply to one. Take the <see cref="Envelope" /> as an argument of the reply's handler to read it
    /// </summary>
    public static Guid? RequestIdOf(Envelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        if (!envelope.HasHeaders || !envelope.Headers.TryGetValue(EnvelopeConstants.ActorRequestIdKey, out var value))
        {
            return null;
        }

        return Guid.TryParse(value, out var id) ? id : null;
    }

    /// <summary>The name of the one-time reminder that delivers <see cref="RequestTimedOut{TRequest}" /> for a request</summary>
    internal static string ReminderNameFor(Guid requestId) => $"request:{requestId}";

    /// <summary>
    ///     Whether the envelope is a reply to one of the receiving actor's requests: it carries a request id and no call
    ///     chain. The request itself carries the asking actor as its call chain
    /// </summary>
    internal static bool IsReply(Envelope envelope) =>
        RequestIdOf(envelope) != null && ActorCallChain.Of(envelope).Count == 0;
}

internal interface IActorRequestSource
{
    List<ActorOutgoingRequest>? TakeOutgoingRequests();
}

/// <summary>GH-6940. A request an actor made while handling the current message, sent when the message commits</summary>
internal sealed record ActorOutgoingRequest(Guid Id, object Message, TimeSpan Timeout, object TimedOut);

/// <summary>GH-6940. The requests an actor made while handling the current message</summary>
internal sealed class ActorOutgoingRequests
{
    private List<ActorOutgoingRequest>? _requests;

    public Guid Add<TRequest>(TRequest message, TimeSpan timeout) where TRequest : notnull
    {
        ArgumentNullException.ThrowIfNull(message);
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "A request needs a positive timeout");
        }

        var id = Guid.NewGuid();
        _requests ??= new List<ActorOutgoingRequest>();
        _requests.Add(new ActorOutgoingRequest(id, message, timeout, new RequestTimedOut<TRequest>(id, message)));
        return id;
    }

    /// <summary>What is asked for so far, without taking it</summary>
    public IReadOnlyList<ActorOutgoingRequest> Peek() => _requests?.ToArray() ?? [];

    public List<ActorOutgoingRequest>? Take()
    {
        var requests = _requests;
        _requests = null;
        return requests;
    }
}
