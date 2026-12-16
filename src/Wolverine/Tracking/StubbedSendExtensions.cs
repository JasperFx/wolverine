using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.Runtime;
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
    ///     <see cref="SimulateHungSends" /> finishes as accepted. GH-6708: the sending agent to
    ///     <paramref name="destination" /> is resumed too, when the simulated failures latched it (the circuit breaker)
    ///     or paused it (a <c>PauseSending</c> sending failure rule), so the next send goes out at once rather than
    ///     after the pause. What the agent held back for retry is sent again in the background;
    ///     <see cref="ResumeSendingAsync(IHost, Uri?)" /> waits for that
    /// </summary>
    public static IHost RestoreSends(this IHost host, Uri destination)
    {
        var runtime = host.GetRuntime();
        stubbedSendsOf(runtime).Restore(destination);
        resumeInBackground(runtime, destination);
        return host;
    }

    /// <summary>
    ///     Sends to every stubbed endpoint are accepted again. GH-6708: every sending agent to a stubbed endpoint that the
    ///     simulated failures latched or paused is resumed too, as <see cref="RestoreSends" /> does for one
    /// </summary>
    public static IHost RestoreAllSends(this IHost host)
    {
        var runtime = host.GetRuntime();
        stubbedSendsOf(runtime).RestoreAll();
        resumeInBackground(runtime, null);
        return host;
    }

    /// <summary>
    ///     GH-6708. Resume, now, every sending agent to a stubbed endpoint (only the one to <paramref name="destination" />
    ///     when it is given) that a simulated send failure latched, through the endpoint's circuit breaker, or paused,
    ///     through a <c>PauseSending</c> sending failure rule. Completes once each agent is unlatched and what it held
    ///     back for retry is handed back to it to send. Unlike <see cref="RestoreSends" />, the sends themselves are left
    ///     as they are: a destination still set to fail fails again. Does nothing on a host whose external transports
    ///     are not stubbed, since no simulated failure can have paused anything there
    /// </summary>
    public static Task ResumeSendingAsync(this IHost host, Uri? destination = null)
        => host.GetRuntime().ResumeSendingAsync(destination);

    /// <summary>
    ///     GH-6708. <see cref="ResumeSendingAsync(IHost, Uri?)" />, for code that has the runtime rather than the host
    /// </summary>
    public static async Task ResumeSendingAsync(this IWolverineRuntime runtime, Uri? destination = null)
    {
        foreach (var agent in pausedStubbedAgents(runtime, destination))
        {
            await agent.ResumeSendingAsync();
        }
    }

    // Every agent to a stubbed endpoint sends through a NullSender, which only a simulated failure can make fail, so a
    // latched or paused one was latched or paused by a simulated failure
    private static IReadOnlyList<SendingAgent> pausedStubbedAgents(IWolverineRuntime runtime, Uri? destination)
    {
        if (!runtime.Options.ExternalTransportsAreStubbed) return [];

        return runtime.Endpoints.ActiveSendingAgents()
            .OfType<SendingAgent>()
            .Where(x => NullSender.SendsNowhere(x) && x.IsPausedOrLatched)
            .Where(x => destination == null || SameDestination(x.Destination, destination))
            .ToList();
    }

    private static void resumeInBackground(IWolverineRuntime runtime, Uri? destination)
    {
        foreach (var agent in pausedStubbedAgents(runtime, destination))
        {
            // Unlatched before the first await inside, so the very next send is not held back
            var resuming = agent.ResumeSendingAsync();
            if (resuming.IsCompleted) continue;

            _ = resuming.ContinueWith(
                t => runtime.Logger.LogError(t.Exception, "Error trying to resume sending to {Destination}", agent.Destination),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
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

    private static StubbedSends stubbedSendsOf(IHost host) => stubbedSendsOf(host.GetRuntime());

    private static StubbedSends stubbedSendsOf(IWolverineRuntime runtime)
    {
        var options = runtime.Options;
        if (!options.ExternalTransportsAreStubbed)
        {
            throw new InvalidOperationException(
                "Simulated send failures and recorded send attempts only apply to stubbed external transports. Use opts.StubAllExternalTransports() " +
                "or services.DisableAllExternalWolverineTransports() in this host");
        }

        return options.StubbedSends;
    }
}
