using Microsoft.Extensions.Hosting;
using Wolverine.Transports.Sending;

namespace Wolverine.Tracking;

/// <summary>
///     GH-6564. Configures what a send to a stubbed external endpoint does under
///     <see cref="WolverineOptions.StubAllExternalTransports(System.Action{StubbedTransportOptions})" />. By default every
///     such send is accepted and goes nowhere. Making the sends to a destination fail, or hang, lets a test show what the
///     application does when the broker is down, the transactional outbox recovery above all, without a broker. The same
///     switches are available at runtime through <see cref="StubbedSendExtensions" />
/// </summary>
public class StubbedTransportOptions
{
    private readonly StubbedSends _sends;

    internal StubbedTransportOptions(StubbedSends sends)
    {
        _sends = sends;
    }

    /// <summary>
    ///     Every send to the stubbed endpoint <paramref name="destination" /> fails with <paramref name="exception" />, or
    ///     with a <see cref="SimulatedSendFailureException" />, until the sends are restored
    /// </summary>
    public StubbedTransportOptions FailSendsTo(Uri destination, Exception? exception = null)
    {
        _sends.Fail(destination, exception);
        return this;
    }

    /// <summary>
    ///     Every send to the stubbed endpoint <paramref name="destination" /> hangs, like a send to a broker that never
    ///     answers, until the sends are restored. Restoring them lets the hung sends finish as accepted
    /// </summary>
    public StubbedTransportOptions HangSendsTo(Uri destination)
    {
        _sends.Hang(destination);
        return this;
    }
}

/// <summary>
///     GH-6564. The exception a send to a stubbed endpoint fails with after
///     <see cref="StubbedTransportOptions.FailSendsTo" /> or <see cref="StubbedSendExtensions.SimulateSendFailures" />
/// </summary>
public class SimulatedSendFailureException : Exception
{
    public SimulatedSendFailureException(Uri destination) : base(
        $"Sends to the stubbed endpoint {destination} are set to fail (SimulateSendFailures() or FailSendsTo())")
    {
        Destination = destination;
    }

    public Uri Destination { get; }
}

/// <summary>
///     GH-6688. What happened to one attempt to send to a stubbed external endpoint
/// </summary>
public enum StubbedSendOutcome
{
    /// <summary>
    ///     The send was accepted, as a healthy broker would accept it
    /// </summary>
    Accepted,

    /// <summary>
    ///     The send failed, because sends to the endpoint were set to fail (<see cref="StubbedSendExtensions.SimulateSendFailures" />
    ///     or <see cref="StubbedTransportOptions.FailSendsTo" />)
    /// </summary>
    Failed,

    /// <summary>
    ///     The send hung, because sends to the endpoint were set to hang (<see cref="StubbedSendExtensions.SimulateHungSends" />
    ///     or <see cref="StubbedTransportOptions.HangSendsTo" />)
    /// </summary>
    Hung
}

/// <summary>
///     GH-6688. One attempt to send an envelope to a stubbed external endpoint, under
///     <see cref="WolverineOptions.StubAllExternalTransports()" /> or <c>DisableAllExternalWolverineTransports()</c>. A
///     retry is an attempt of its own, so a sending failure rule's retries can be counted
/// </summary>
/// <param name="Sequence">The attempt's place among every attempt this host made. A later attempt has a higher number</param>
/// <param name="Destination">The stubbed endpoint the envelope was sent to</param>
/// <param name="EnvelopeId">The id of the envelope sent. Every retry of an envelope carries the same id</param>
/// <param name="MessageTypeName">The envelope's message type name</param>
/// <param name="MessageType">The .NET type of the message, when the envelope still carried the message itself</param>
/// <param name="AttemptedAt">When the attempt was made, on the real clock</param>
/// <param name="Outcome">Whether the send was accepted, failed or hung</param>
/// <param name="Exception">The exception a failed send threw</param>
public sealed record StubbedSendAttempt(
    long Sequence,
    Uri Destination,
    Guid EnvelopeId,
    string? MessageTypeName,
    Type? MessageType,
    DateTimeOffset AttemptedAt,
    StubbedSendOutcome Outcome,
    Exception? Exception);

/// <summary>
///     GH-6564. Switch, at runtime, what the sends to a stubbed external endpoint do. Every one of these needs a host
///     whose external transports are stubbed, with <see cref="WolverineOptions.StubAllExternalTransports()" /> or
///     <c>DisableAllExternalWolverineTransports()</c>, because a real broker cannot be told to fail
/// </summary>
public static class StubbedSendExtensions
{
    /// <summary>
    ///     From now on every send to the stubbed endpoint <paramref name="destination" /> fails with
    ///     <paramref name="exception" />, or with a <see cref="SimulatedSendFailureException" />, until
    ///     <see cref="RestoreSends" /> is called
    /// </summary>
    public static IHost SimulateSendFailures(this IHost host, Uri destination, Exception? exception = null)
    {
        stubbedSendsOf(host).Fail(destination, exception);
        return host;
    }

    /// <summary>
    ///     From now on every send to the stubbed endpoint <paramref name="destination" /> hangs, like a send to a broker
    ///     that never answers, until <see cref="RestoreSends" /> is called. Restoring the sends lets the hung ones finish
    ///     as accepted
    /// </summary>
    public static IHost SimulateHungSends(this IHost host, Uri destination)
    {
        stubbedSendsOf(host).Hang(destination);
        return host;
    }

    /// <summary>
    ///     Sends to the stubbed endpoint <paramref name="destination" /> are accepted again, and any send hung by
    ///     <see cref="SimulateHungSends" /> finishes as accepted
    /// </summary>
    public static IHost RestoreSends(this IHost host, Uri destination)
    {
        stubbedSendsOf(host).Restore(destination);
        return host;
    }

    /// <summary>
    ///     Sends to every stubbed endpoint are accepted again
    /// </summary>
    public static IHost RestoreAllSends(this IHost host)
    {
        stubbedSendsOf(host).RestoreAll();
        return host;
    }

    /// <summary>
    ///     GH-6688. Every attempt this host made to send to a stubbed external endpoint, oldest first, or only those to
    ///     <paramref name="destination" /> when it is given. A send that fails and is retried by a sending failure rule
    ///     or by the sending agent shows up once per attempt. The most recent 10,000 attempts are kept
    /// </summary>
    public static IReadOnlyList<StubbedSendAttempt> SendAttempts(this IHost host, Uri? destination = null)
    {
        var attempts = stubbedSendsOf(host).Attempts();
        return destination == null ? attempts : attempts.Where(x => SameDestination(x.Destination, destination)).ToList();
    }

    /// <summary>
    ///     GH-6688. Forget the send attempts recorded so far, so <see cref="SendAttempts" /> only reports what comes next
    /// </summary>
    public static IHost ClearSendAttempts(this IHost host)
    {
        stubbedSendsOf(host).ClearAttempts();
        return host;
    }

    // A Uri written with or without a trailing slash names the same endpoint
    internal static bool SameDestination(Uri recorded, Uri destination)
        => string.Equals(recorded.ToString().TrimEnd('/'), destination.ToString().TrimEnd('/'),
            StringComparison.OrdinalIgnoreCase);

    private static StubbedSends stubbedSendsOf(IHost host)
    {
        var options = host.GetRuntime().Options;
        if (!options.ExternalTransportsAreStubbed)
        {
            throw new InvalidOperationException(
                "Simulated send failures and recorded send attempts only apply to stubbed external transports. Use opts.StubAllExternalTransports() " +
                "or services.DisableAllExternalWolverineTransports() in this host");
        }

        return options.StubbedSends;
    }
}
