using Microsoft.Extensions.DependencyInjection;
using Wolverine.AmazonSqs.Internal;
using Wolverine.AmazonSqs.Tests;
using Wolverine.Attributes;

// GH-7065: every host this test assembly builds is pointed at the lane's LocalStack. See PointSqsAtTheLane.
[assembly: WolverineModule<LocalStackLaneExtension>]

namespace Wolverine.AmazonSqs.Tests;

/// <summary>
/// GH-7065. Where this process's LocalStack is. LocalGate runs this project on several lanes with a LocalStack
/// container of its own per lane (build/GateLaneServers.cs) and tells each lane's workers its service URL through
/// <see cref="LaneVariable"/>. With it unset, as in CI, from an IDE and in a one-lane run, it is the compose
/// LocalStack on 4566, exactly as before.
/// </summary>
/// <remarks>
/// The transport itself knows nothing of lanes: only this test assembly reads the variable. A test that talks to
/// LocalStack without a Wolverine host (a raw <c>AmazonSQSClient</c>, a tenant's own service URL) takes it from
/// <see cref="Url"/>. A Wolverine host needs nothing: <see cref="LocalStackLaneExtension"/> points its transports at
/// the lane. <c>localstack_lanes_are_used_everywhere</c> fails when a literal compose URL comes back.
/// </remarks>
public static class LocalStackLane
{
    /// <summary>The service URL of the lane's LocalStack, <c>http://localhost:{port}</c>.</summary>
    public const string LaneVariable = "WOLVERINE_LOCALSTACK_LANE";

    /// <summary>The compose LocalStack's gateway port (docker-compose.yml), used when the process is on no lane.</summary>
    public const int ComposePort = 4566;

    public static int Port { get; } = portFrom(Environment.GetEnvironmentVariable(LaneVariable));

    /// <summary>The service URL a test hands an SQS client, as <c>UseAmazonSqsTransportLocally()</c> builds it.</summary>
    public static string Url => $"http://localhost:{Port}";

    /// <summary>True when the gate gave this process a LocalStack of its own, rather than the compose one.</summary>
    public static bool IsOnALane => Port != ComposePort;

    private static int portFrom(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return ComposePort;

        // "http://localhost:55012", as the gate hands it over; a bare port is taken too
        var text = value.Trim().TrimEnd('/');
        var colon = text.LastIndexOf(':');
        if (colon >= 0) text = text[(colon + 1)..];

        return int.TryParse(text, out var port) && port > 0
            ? port
            : throw new InvalidOperationException($"{LaneVariable} is '{value}', which names no port.");
    }

    /// <summary>
    /// Moves a transport that would reach the compose LocalStack (localhost on 4566, as
    /// <c>UseAmazonSqsTransportLocally()</c> sets it) to the lane's LocalStack. Anything else is left alone.
    /// </summary>
    internal static void PointAtTheLane(AmazonSqsTransport transport)
    {
        if (!Uri.TryCreate(transport.Config.ServiceURL, UriKind.Absolute, out var uri)) return;
        if (uri.Host is not ("localhost" or "127.0.0.1") || uri.Port != ComposePort) return;

        transport.Config.ServiceURL = new UriBuilder(uri) { Port = Port }.Uri.ToString().TrimEnd('/');
    }
}

/// <summary>
/// GH-7065. Discovered by every host this test assembly builds (<c>[assembly: WolverineModule]</c>). On a lane it
/// registers <see cref="PointSqsAtTheLane"/>, which runs after the host's own configuration; on no lane it does
/// nothing at all, so CI and a one-lane run build exactly the hosts they always did.
/// </summary>
public class LocalStackLaneExtension : IWolverineExtension
{
    public void Configure(WolverineOptions options)
    {
        if (!LocalStackLane.IsOnALane) return;

        // Applied here, the transports a test configures do not exist yet. An extension in the container is applied
        // once the host's own UseWolverine() configuration has run, and before any transport connects.
        options.Services.AddSingleton<IWolverineExtension, PointSqsAtTheLane>();
    }
}

/// <summary>GH-7065. Points every Amazon SQS broker of the host at the lane's LocalStack.</summary>
internal class PointSqsAtTheLane : IWolverineExtension
{
    public void Configure(WolverineOptions options)
    {
        foreach (var transport in options.Transports.OfType<AmazonSqsTransport>())
        {
            LocalStackLane.PointAtTheLane(transport);
        }
    }
}
