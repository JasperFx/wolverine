using System.Diagnostics.CodeAnalysis;
using System.Security.Claims;

namespace Wolverine.SignalR;

/// <summary>
///     Who sent the message being handled, for a message that was received over SignalR. Take a nullable
///     <c>SignalRCaller?</c> as a parameter of a handler or middleware method, or call <c>GetSignalRCaller()</c> on the
///     current <see cref="Envelope" /> or <see cref="IMessageContext" />.
///     <para>
///         The caller belongs to the live connection and is never persisted or copied to another message. It is null when
///         the message did not arrive over SignalR, when the message was read back from the message store (a stored
///         scheduled retry, or a replayed dead letter), and for messages cascaded or relayed from the original.
///     </para>
/// </summary>
/// <param name="ConnectionId">The id of the SignalR connection that sent the message</param>
/// <param name="User">
///     The connection's <c>HubCallerContext.User</c>. SignalR gives an anonymous connection an unauthenticated principal
///     rather than null, so check <see cref="IsAuthenticated" /> or the claims, not only for null
/// </param>
/// <param name="UserIdentifier">
///     The connection's <c>HubCallerContext.UserIdentifier</c>, which is the <see cref="ClaimTypes.NameIdentifier" /> claim
///     unless the application registered its own <c>IUserIdProvider</c>
/// </param>
public sealed record SignalRCaller(string ConnectionId, ClaimsPrincipal? User, string? UserIdentifier)
{
    /// <summary>
    ///     Did the connection authenticate? False for an anonymous connection
    /// </summary>
    [MemberNotNullWhen(true, nameof(User))]
    public bool IsAuthenticated => User?.Identity?.IsAuthenticated ?? false;
}
