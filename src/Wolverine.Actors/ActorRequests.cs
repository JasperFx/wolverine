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
/// <param name="Id">What <c>Request()</c> returned</param>
/// <param name="Prepare">
///     The message to send and the timeout to set. Called once, as the message being handled is about to commit, with the
///     actor's identity and the time the request times out
/// </param>
/// <param name="ReplyType">GH-7088. The type of the reply a request with a reply token takes. Null for any other</param>
internal sealed record ActorOutgoingRequest(Guid Id, TimeSpan Timeout,
    Func<string, DateTimeOffset, PreparedActorRequest> Prepare, Type? ReplyType);

/// <param name="Token">GH-7088. The request's reply token, which must not be stored with its timeout</param>
internal sealed record PreparedActorRequest(object Message, object TimedOut, string? Token);

/// <summary>GH-6940. The requests an actor made while handling the current message</summary>
internal sealed class ActorOutgoingRequests
{
    private List<ActorOutgoingRequest>? _requests;

    public Guid Add<TRequest>(TRequest message, TimeSpan timeout) where TRequest : notnull
    {
        ArgumentNullException.ThrowIfNull(message);

        var id = Guid.NewGuid();
        var prepared = new PreparedActorRequest(message, new RequestTimedOut<TRequest>(id, message), null);
        return add(new ActorOutgoingRequest(id, timeout, (_, _) => prepared, null));
    }

    /// <summary>GH-7088. A request whose reply can also be given with a token</summary>
    public Guid Add<TRequest, TReply>(Func<string, TRequest> request, TimeSpan timeout) where TRequest : notnull
    {
        ArgumentNullException.ThrowIfNull(request);

        var token = ActorReplyToken.New(typeof(TReply));
        return add(new ActorOutgoingRequest(token.RequestId, timeout, (actor, expiresAt) =>
        {
            var text = token.TextFor(actor, expiresAt);
            var message = request(text) ??
                          throw new InvalidOperationException("The function given to Request() returned no request");
            return new PreparedActorRequest(message, new RequestTimedOut<TRequest>(token.RequestId, message), text);
        }, typeof(TReply)));
    }

    private Guid add(ActorOutgoingRequest request)
    {
        if (request.Timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException("timeout", "A request needs a positive timeout");
        }

        _requests ??= new List<ActorOutgoingRequest>();
        _requests.Add(request);
        return request.Id;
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
