using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using Wolverine.Attributes;
using Wolverine.RabbitMQ.Internal;
using Wolverine.RabbitMQ.Tests;

// GH-7076: every host this test assembly builds is pointed at the lane's broker. See PointRabbitMqAtTheLane.
[assembly: WolverineModule<RabbitLaneExtension>]

namespace Wolverine.RabbitMQ.Tests;

/// <summary>
/// GH-7076. Where this process's RabbitMQ broker is. LocalGate runs this project on several lanes with a broker
/// container of its own per lane (build/GateLaneServers.cs) and tells each lane's workers its broker's address
/// through <see cref="LaneVariable"/> and <see cref="LaneManagementVariable"/>. With neither set, as in CI, from an
/// IDE and in a one-lane run, it is the compose broker on 5672 / 15672, exactly as before.
/// </summary>
/// <remarks>
/// The transport itself knows nothing of lanes: only this test assembly reads these variables. A test that talks
/// to the broker without a Wolverine host (a raw <see cref="ConnectionFactory"/>, the management API) must take
/// its port from <see cref="LanePort"/> / <see cref="LaneManagementPort"/>. A Wolverine host needs nothing:
/// <see cref="RabbitLaneExtension"/> points its transports at the lane. <c>lane_brokers_are_used_everywhere</c>
/// fails the build when a literal compose port comes back.
/// </remarks>
public static partial class RabbitTesting
{
    /// <summary>The AMQP address of the lane's broker, <c>localhost:{port}</c>.</summary>
    public const string LaneVariable = "WOLVERINE_RABBITMQ_LANE";

    /// <summary>The management API address of the lane's broker, <c>localhost:{port}</c>.</summary>
    public const string LaneManagementVariable = "WOLVERINE_RABBITMQ_LANE_MANAGEMENT";

    /// <summary>The compose broker's ports (docker-compose.yml), used when the process is on no lane.</summary>
    public const int ComposePort = 5672;
    public const int ComposeManagementPort = 15672;

    public static int LanePort { get; } = portFrom(LaneVariable, ComposePort);

    public static int LaneManagementPort { get; } = portFrom(LaneManagementVariable, ComposeManagementPort);

    /// <summary>True when the gate gave this process a broker of its own, rather than the compose broker.</summary>
    public static bool IsOnALane => LanePort != ComposePort;

    private static int portFrom(string variable, int fallback)
    {
        var value = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(value)) return fallback;

        // "localhost:55012", as the gate hands it over; a bare port is taken too
        var text = value.Trim();
        var colon = text.LastIndexOf(':');
        if (colon >= 0) text = text[(colon + 1)..];

        return int.TryParse(text, out var port) && port > 0
            ? port
            : throw new InvalidOperationException($"{variable} is '{value}', which names no port.");
    }

    /// <summary>
    /// Moves every connection of <paramref name="transport"/> that would reach the compose broker
    /// (localhost on the default port) to the lane's broker: its own factory, its cluster nodes and its tenants'.
    /// A factory left unset, as a bare <c>UseRabbitMq()</c> leaves it, gets what the transport would have fallen
    /// back to, on the lane's port.
    /// </summary>
    internal static void PointAtTheLane(RabbitMqTransport transport)
    {
        if (transport.ConnectionFactory is null)
        {
            transport.ConfigureFactory(f =>
            {
                f.HostName = "localhost";
                f.Port = LanePort;
            });
        }
        else
        {
            pointAtTheLane(transport.ConnectionFactory);
        }

        for (var i = 0; i < transport.AmqpTcpEndpoints.Count; i++)
        {
            var endpoint = transport.AmqpTcpEndpoints[i];
            if (isTheComposeBroker(endpoint.HostName, endpoint.Port)) endpoint.Port = LanePort;
        }

        foreach (var tenant in transport.Tenants)
        {
            // A virtual host tenant copies the parent's factory when it compiles, so only a tenant on a broker of
            // its own has one to move here
            if (tenant.Transport.ConnectionFactory is { } factory) pointAtTheLane(factory);
        }
    }

    private static void pointAtTheLane(ConnectionFactory factory)
    {
        if (isTheComposeBroker(factory.HostName, factory.Port)) factory.Port = LanePort;
    }

    private static bool isTheComposeBroker(string host, int port)
        => host is "localhost" or "127.0.0.1" && port is AmqpTcpEndpoint.UseDefaultPort or ComposePort;
}

/// <summary>
/// GH-7076. Discovered by every host this test assembly builds (<c>[assembly: WolverineModule]</c>). On a lane it
/// registers <see cref="PointRabbitMqAtTheLane"/>, which runs after the host's own configuration; on no lane it does
/// nothing at all, so CI and a one-lane run build exactly the hosts they always did.
/// </summary>
public class RabbitLaneExtension : IWolverineExtension
{
    public void Configure(WolverineOptions options)
    {
        if (!RabbitTesting.IsOnALane) return;

        // Applied here, the transports a test configures do not exist yet. An extension in the container is applied
        // once the host's own UseWolverine() configuration has run, and before any transport connects.
        options.Services.AddSingleton<IWolverineExtension, PointRabbitMqAtTheLane>();
    }
}

/// <summary>GH-7076. Points every RabbitMQ broker of the host at the lane's broker (see RabbitTesting.PointAtTheLane).</summary>
internal class PointRabbitMqAtTheLane : IWolverineExtension
{
    public void Configure(WolverineOptions options)
    {
        foreach (var transport in options.Transports.OfType<RabbitMqTransport>())
        {
            RabbitTesting.PointAtTheLane(transport);
        }
    }
}
