using System.Buffers.Binary;
using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Logging;
using Wolverine.Util;

namespace Wolverine.Actors;

/// <summary>
///     GH-7088. What a reply given with a reply token (<see cref="IActorRegistry.ReplyToRequestAsync" />) came to
/// </summary>
public enum ActorReplyOutcome
{
    /// <summary>The actor handled the reply, and its state was saved</summary>
    Accepted,

    /// <summary>
    ///     No actor has a request for this token: it is not a token at all, it was never handed out, or the actor that
    ///     made the request has completed or its tenant was purged. Nothing was sent
    /// </summary>
    UnknownToken,

    /// <summary>The request was answered already. A token is good for one reply</summary>
    AlreadyAnswered,

    /// <summary>The request's timeout is up, whether or not the actor has handled its timeout yet</summary>
    TimedOut,

    /// <summary>
    ///     The token is good, but not for a reply of this type. The request is still pending, and a reply of the type it
    ///     was made for is accepted
    /// </summary>
    WrongReplyType
}

/// <summary>
///     GH-7088. The answer of <see cref="IActorRegistry.ReplyToRequestAsync" />
/// </summary>
/// <param name="Outcome">Whether the reply was accepted, or why it was not</param>
/// <param name="Message">The same in words. It never holds the token</param>
public sealed record ActorReplyResult(ActorReplyOutcome Outcome, string Message)
{
    /// <summary>Whether the actor handled the reply</summary>
    public bool IsAccepted => Outcome == ActorReplyOutcome.Accepted;
}

/// <summary>
///     GH-7088. The token of one pending request: the actor that made it, when it times out, the type of reply it takes,
///     and 256 random bits. The request's id is a hash of the random bits and the reply type, and the id is all that is
///     stored, as the name of the request's timeout reminder. So whoever reads the reminder table cannot make the token,
///     and a token with a changed reply type or actor names no stored request. The time is only used to tell a timed-out
///     token from an unknown one once its reminder is gone
/// </summary>
internal sealed class ActorReplyToken
{
    private const byte Format = 1;
    private const int TypeLength = 8;
    private const int TimeLength = 8;
    private const int SecretLength = 32;
    private const int HeaderLength = 1 + TypeLength + TimeLength + SecretLength;

    // An actor's identity is at most ActorIdentity.MaximumLength characters, all of them ASCII in an escaped Uri. Anything
    // much longer is not a token, and is turned away before it is decoded
    private const int MaximumTextLength = 4096;

    private readonly byte[] _replyType;
    private readonly byte[] _secret;

    private ActorReplyToken(byte[] replyType, byte[] secret)
    {
        _replyType = replyType;
        _secret = secret;
        RequestId = requestIdOf(replyType, secret);
    }

    public Guid RequestId { get; }

    /// <summary>The identity of the actor that made the request, on a token that was read</summary>
    public string Actor { get; private init; } = "";

    /// <summary>When the request times out, on a token that was read</summary>
    public DateTimeOffset ExpiresAt { get; private init; }

    public static ActorReplyToken New(Type replyType) => new(hashOf(replyType), RandomNumberGenerator.GetBytes(SecretLength));

    /// <summary>The token's text, once the actor's identity and the request's timeout are known</summary>
    public string TextFor(string actor, DateTimeOffset expiresAt)
    {
        var bytes = new byte[HeaderLength + Encoding.UTF8.GetByteCount(actor)];
        bytes[0] = Format;
        _replyType.CopyTo(bytes, 1);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(1 + TypeLength, TimeLength), expiresAt.ToUnixTimeMilliseconds());
        _secret.CopyTo(bytes, 1 + TypeLength + TimeLength);
        Encoding.UTF8.GetBytes(actor, bytes.AsSpan(HeaderLength));

        // Only letters, digits, '-' and '_', so it goes in a URL or in JSON as it is
        return Base64Url.EncodeToString(bytes);
    }

    public static bool TryRead(string text, [NotNullWhen(true)] out ActorReplyToken? token)
    {
        token = null;
        if (text.Length is 0 or > MaximumTextLength || !Base64Url.IsValid(text)) return false;

        var bytes = Base64Url.DecodeFromChars(text);
        if (bytes.Length <= HeaderLength || bytes[0] != Format) return false;

        var milliseconds = BinaryPrimitives.ReadInt64BigEndian(bytes.AsSpan(1 + TypeLength, TimeLength));
        if (milliseconds < 0 || milliseconds > DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()) return false;

        token = new ActorReplyToken(bytes.AsSpan(1, TypeLength).ToArray(),
            bytes.AsSpan(1 + TypeLength + TimeLength, SecretLength).ToArray())
        {
            Actor = Encoding.UTF8.GetString(bytes.AsSpan(HeaderLength)),
            ExpiresAt = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds)
        };

        return true;
    }

    public bool Takes(Type replyType) => _replyType.AsSpan().SequenceEqual(hashOf(replyType));

    /// <summary>
    ///     Whether a request was made with a token. Its id is a version 8 Guid, and any other request's is a random one
    ///     (version 4)
    /// </summary>
    public static bool IsTokenRequest(Guid requestId) => requestId.Version == 8;

    // By the message type name, so a token outlives a renamed class with a [MessageIdentity]
    private static byte[] hashOf(Type replyType) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(replyType.ToMessageTypeName())).AsSpan(0, TypeLength).ToArray();

    private static Guid requestIdOf(byte[] replyType, byte[] secret)
    {
        Span<byte> input = stackalloc byte[TypeLength + SecretLength];
        replyType.CopyTo(input);
        secret.CopyTo(input[TypeLength..]);

        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(input, hash);

        // RFC 9562: a version 8 Guid, whose other 122 bits are the application's
        hash[6] = (byte)((hash[6] & 0x0F) | 0x80);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return new Guid(hash[..16], true);
    }
}

/// <summary>
///     GH-7088. Where the requests made with a reply token stand, from their timeout reminders: a pending request has its
///     timeout reminder, an answered one has a marker in the reminder's place until the timeout would have come due, and
///     a timed-out one has neither
/// </summary>
internal static class ActorReplyTokens
{
    /// <summary>The stored message type of an answered request's marker, which is never delivered</summary>
    internal const string AnsweredMarker = "wolverine-actor-request-answered";

    // A reminder past its Until is deleted when it comes due, without being delivered
    private static readonly ActorReminderPolicy NeverDelivered = new() { Until = DateTimeOffset.UnixEpoch };

    public static bool IsAnsweredMarker(ActorReminder reminder) => reminder.MessageType == AnsweredMarker;

    private static ActorReminder answered(ActorReminder pending) =>
        pending with { MessageType = AnsweredMarker, Body = "{}", Policy = NeverDelivered };

    /// <summary>
    ///     What a handled reply does to its request's timeout: cancel it, and for a request with a token, remember until
    ///     the timeout would have come due that the token was used. Null for no change
    /// </summary>
    public static async ValueTask<ActorReminderChange?> ChangeForReplyAsync(ActorRuntime actors, ActorSlot slot,
        string identity, Guid requestId, DateTimeOffset now, CancellationToken cancellation)
    {
        var name = ActorRequests.ReminderNameFor(requestId);
        if (!ActorReplyToken.IsTokenRequest(requestId)) return ActorReminderChange.Delete(identity, name);

        var current = slot.Reminders.Find(identity, name) ??
                      await findStoredAsync(actors, identity, name, cancellation).ConfigureAwait(false);

        // A second reply, from a Wolverine handler, leaves the marker of the first alone
        if (current != null && IsAnsweredMarker(current)) return null;

        return current == null || current.NextDue <= now
            ? ActorReminderChange.Delete(identity, name)
            : ActorReminderChange.Replace(answered(current));
    }

    /// <summary>
    ///     Why a request takes no reply any more, or null while it is pending. Read from the message store: a request that
    ///     is not pending there never becomes pending again, and a slot that is just starting may not have its reminders
    ///     in memory yet
    /// </summary>
    public static async ValueTask<ActorReplyOutcome?> RefusalOfAsync(ActorRuntime actors, string identity,
        Guid requestId, DateTimeOffset expiresAt, CancellationToken cancellation)
    {
        var name = ActorRequests.ReminderNameFor(requestId);
        var current = actors.Store.Enabled
            ? await findStoredAsync(actors, identity, name, cancellation).ConfigureAwait(false)
            : findInMemory(actors, identity, name);

        var now = actors.Clock.GetUtcNow();
        if (now >= (current?.NextDue ?? expiresAt)) return ActorReplyOutcome.TimedOut;
        if (current == null) return ActorReplyOutcome.UnknownToken;
        return IsAnsweredMarker(current) ? ActorReplyOutcome.AlreadyAnswered : null;
    }

    public static bool IsTokenReply(Envelope envelope) =>
        envelope.HasHeaders && envelope.Headers.ContainsKey(EnvelopeConstants.ActorReplyTokenExpiryKey);

    /// <summary>
    ///     Asked in the actor's mailbox, right before a reply given with a token would run: two replies with one token run
    ///     one after the other, so the second finds the request answered. The refusal goes back to the caller, and the
    ///     reply's handler is not called
    /// </summary>
    public static async Task RefuseUnlessPendingAsync(ActorRuntime actors, Envelope envelope)
    {
        if (await refusalOfAsync(actors, envelope, actors.Runtime.Cancellation).ConfigureAwait(false) is { } outcome)
        {
            envelope.ActorAskRefusal = new ActorAskRefusalNotice(outcome.ToString(), Describe(outcome));
        }
    }

    /// <summary>
    ///     Asked again before a retried reply commits. A reply is retried when another copy of the actor saved first, such
    ///     as the slot's last owner, and that copy may have handled another reply with the same token
    /// </summary>
    public static async ValueTask AssertStillPendingAsync(ActorRuntime actors, Envelope envelope,
        CancellationToken cancellation)
    {
        if (envelope.Attempts <= 1 || !IsTokenReply(envelope)) return;

        if (await refusalOfAsync(actors, envelope, cancellation).ConfigureAwait(false) is { } outcome)
        {
            throw new InvalidOperationException(Describe(outcome));
        }
    }

    private static async ValueTask<ActorReplyOutcome?> refusalOfAsync(ActorRuntime actors, Envelope envelope,
        CancellationToken cancellation)
    {
        if (ActorRequests.RequestIdOf(envelope) is not { } requestId || envelope.ActorId is not { } identity) return null;

        envelope.Headers.TryGetValue(EnvelopeConstants.ActorReplyTokenExpiryKey, out var value);
        var expiresAt = long.TryParse(value, out var milliseconds)
            ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds)
            : DateTimeOffset.MaxValue;

        return await RefusalOfAsync(actors, identity, requestId, expiresAt, cancellation).ConfigureAwait(false);
    }

    public static ActorReplyResult Result(ActorReplyOutcome outcome) => new(outcome, Describe(outcome));

    public static string Describe(ActorReplyOutcome outcome) => outcome switch
    {
        ActorReplyOutcome.Accepted => "The actor handled the reply",
        ActorReplyOutcome.UnknownToken => "No actor is waiting for a reply with this token",
        ActorReplyOutcome.AlreadyAnswered => "The request was already answered",
        ActorReplyOutcome.TimedOut => "The time to answer the request is up",
        _ => "The request does not take a reply of this type"
    };

    private static async Task<ActorReminder?> findStoredAsync(ActorRuntime actors, string identity, string name,
        CancellationToken cancellation)
    {
        if (!actors.Store.Enabled) return null;

        var reminders = await actors.Store.RemindersForAsync(identity, cancellation).ConfigureAwait(false);
        return reminders.FirstOrDefault(x => x.Name == name);
    }

    private static ActorReminder? findInMemory(ActorRuntime actors, string identity, string name) =>
        actors.TryResolve(identity, out var type, out _, out var tenant)
            ? actors.SlotFor(type, identity, tenant).Reminders.Find(identity, name)
            : null;
}
