using JasperFx.Core;

namespace Wolverine.Actors;

/// <summary>
///     Actors wave 2 (GH-6939 / GH-6940). The call chain an envelope carries in its
///     <see cref="EnvelopeConstants.ActorCallChainKey" /> header: the identities of the actors the envelope acts for,
///     oldest first, the last one being the actor that sent it.
/// </summary>
/// <remarks>
///     The rules, decided once for both the ask through an actor's mailbox and request-then-continue:
///     <list type="bullet">
///         <item>
///             The value is actor identities (<c>actor://{name}/{id}</c>, or with a tenant) separated by a single
///             space. An identity is a Uri with its id and tenant escaped, so it never holds a space
///         </item>
///         <item>An envelope with no actor behind it has no header, never an empty one</item>
///         <item>
///             An ask sent from outside any actor's mailbox starts no chain. An ask sent by a handler running in an
///             actor's mailbox carries the actors still waiting behind the message that handler runs (the incoming
///             chain when that message is itself an ask, and none otherwise), then the asking actor
///         </item>
///         <item>A request-then-continue request carries exactly one identity: the asking actor, which does not wait</item>
///         <item>
///             The header is never copied onto the messages a handler sends or cascades. Only an ask or a request
///             writes it
///         </item>
///     </list>
/// </remarks>
public static class ActorCallChain
{
    /// <summary>The envelope header that carries the call chain</summary>
    public const string HeaderName = EnvelopeConstants.ActorCallChainKey;

    private const char Separator = ' ';

    /// <summary>
    ///     The identities of the actors this envelope acts for, oldest first. Empty when it carries no call chain
    /// </summary>
    public static IReadOnlyList<string> Of(Envelope envelope)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        return Parse(envelope.HasHeaders && envelope.Headers.TryGetValue(HeaderName, out var value) ? value : null);
    }

    /// <summary>
    ///     The actor that sent this envelope: the last identity of its call chain, or null when it carries none
    /// </summary>
    public static string? OriginOf(Envelope envelope)
    {
        var chain = Of(envelope);
        return chain.Count == 0 ? null : chain[^1];
    }

    internal static IReadOnlyList<string> Parse(string? value)
    {
        if (value.IsEmpty()) return [];
        return value!.Split(Separator, StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>The header's value for these identities, or null for none</summary>
    internal static string? Format(IEnumerable<string> identities)
    {
        var value = string.Join(Separator, identities.Where(x => x.IsNotEmpty()));
        return value.Length == 0 ? null : value;
    }

    /// <summary>Write the call chain onto the outgoing headers, or remove it when there is none</summary>
    internal static void Write(IDictionary<string, string?> headers, IEnumerable<string> identities)
    {
        var value = Format(identities);
        if (value == null)
        {
            headers.Remove(HeaderName);
        }
        else
        {
            headers[HeaderName] = value;
        }
    }
}
