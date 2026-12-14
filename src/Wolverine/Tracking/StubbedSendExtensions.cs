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

    private static StubbedSends stubbedSendsOf(IHost host)
    {
        var options = host.GetRuntime().Options;
        if (!options.ExternalTransportsAreStubbed)
        {
            throw new InvalidOperationException(
                "Simulated send failures only apply to stubbed external transports. Use opts.StubAllExternalTransports() " +
                "or services.DisableAllExternalWolverineTransports() in this host");
        }

        return options.StubbedSends;
    }
}
