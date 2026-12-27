using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Postgresql;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Transports.Sending;
using Xunit;

namespace PersistenceTests.Agents;

/// <summary>
/// GH-6927. A Balanced node's row names its control endpoint, and the leader may send that endpoint a StartAgent as
/// soon as it sees the row. With a broker control queue (Rabbit MQ, Azure Service Bus, Amazon SQS) the queue used to be
/// created only when the transports started, after the row was written, and a message for a queue that does not exist
/// yet is dropped or refused. Pins the order for any broker transport: connected and its control endpoint created
/// before the node row exists, and connected only once for it, since a broker's ConnectAsync may do more than connect.
/// The Rabbit MQ end to end version is <c>Bug_6927_start_agent_sent_before_the_control_queue_exists</c>.
/// </summary>
public class Bug_6927_broker_control_endpoint_exists_before_the_node_registers : PostgresqlContext, IAsyncDisposable
{
    private const string SchemaName = "bug_6927";
    private IHost? _host;

    public async ValueTask DisposeAsync()
    {
        if (_host != null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }
    }

    [Fact]
    public async Task the_control_endpoint_is_created_on_the_broker_before_the_node_row_names_it()
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await conn.DropSchemaAsync(SchemaName, TestContext.Current.CancellationToken);
        await conn.CloseAsync();

        var probe = new ControlQueueProbeTransport();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Balanced;
                opts.Discovery.DisableConventionalDiscovery();

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, SchemaName);

                opts.Transports.Add(probe);
                opts.Transports.NodeControlEndpoint = probe.Control;
            }).StartAsync(TestContext.Current.CancellationToken);

        var runtime = _host.GetRuntime();
        var nodes = await runtime.Storage.Nodes.LoadAllNodesAsync(TestContext.Current.CancellationToken);
        nodes.Single(x => x.NodeId == runtime.Options.UniqueNodeId).ControlUri.ShouldBe(probe.Control.Uri);

        probe.Control.FirstCreatedWithTheNodeRowPresent.ShouldBe(false,
            "The node row advertised the control endpoint before the broker had it, so a StartAgent sent to it in between was lost");

        probe.Connections.ShouldBe(1, "Connected once for the control endpoint and again for the rest of the transport");
    }
}

/// <summary>
/// A broker transport whose only endpoint is the node control queue. Records whether this node's row was already in the
/// node table when the control queue was first created, and how many times the transport connected
/// </summary>
internal class ControlQueueProbeTransport : BrokerTransport<ControlQueueProbeEndpoint>
{
    public ControlQueueProbeTransport() : base("control-probe", "Control Queue Probe", [])
    {
        Control = new ControlQueueProbeEndpoint(this);
    }

    public ControlQueueProbeEndpoint Control { get; }

    public int Connections { get; private set; }

    public IWolverineRuntime? Runtime { get; private set; }

    public override Uri ResourceUri { get; } = new("control-probe://");

    public override ValueTask ConnectAsync(IWolverineRuntime runtime)
    {
        Connections++;
        Runtime = runtime;
        return ValueTask.CompletedTask;
    }

    public override IEnumerable<PropertyColumn> DiagnosticColumns() => [];

    protected override IEnumerable<ControlQueueProbeEndpoint> endpoints() => [Control];

    protected override ControlQueueProbeEndpoint findEndpointByUri(Uri uri) => Control;
}

internal class ControlQueueProbeEndpoint : Endpoint, IBrokerEndpoint, IListener, ISender
{
    private readonly ControlQueueProbeTransport _parent;

    public ControlQueueProbeEndpoint(ControlQueueProbeTransport parent) : base(new Uri("control-probe://control"),
        EndpointRole.System)
    {
        _parent = parent;
    }

    public bool? FirstCreatedWithTheNodeRowPresent { get; private set; }

    public override async ValueTask InitializeAsync(ILogger logger)
    {
        if (FirstCreatedWithTheNodeRowPresent.HasValue) return;

        var runtime = _parent.Runtime ?? throw new InvalidOperationException("Created before the transport connected");
        var nodes = await runtime.Storage.Nodes.LoadAllNodesAsync(CancellationToken.None);
        FirstCreatedWithTheNodeRowPresent = nodes.Any(x => x.NodeId == runtime.Options.UniqueNodeId);
    }

    public ValueTask<bool> CheckAsync() => ValueTask.FromResult(true);

    public ValueTask TeardownAsync(ILogger logger) => ValueTask.CompletedTask;

    public ValueTask SetupAsync(ILogger logger) => ValueTask.CompletedTask;

    public override ValueTask<IListener> BuildListenerAsync(IWolverineRuntime runtime, IReceiver receiver)
    {
        return ValueTask.FromResult<IListener>(this);
    }

    protected override ISender CreateSender(IWolverineRuntime runtime) => this;

    // Nothing is sent to or received from this node's control endpoint in a cluster of one
    public IHandlerPipeline? Pipeline => null;
    public ValueTask CompleteAsync(Envelope envelope) => ValueTask.CompletedTask;
    public ValueTask DeferAsync(Envelope envelope) => ValueTask.CompletedTask;
    public Uri Address => Uri;
    public ValueTask StopAsync() => ValueTask.CompletedTask;
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    public bool SupportsNativeScheduledSend => false;
    public Uri Destination => Uri;
    public Task<bool> PingAsync() => Task.FromResult(true);
    public ValueTask SendAsync(Envelope envelope) => ValueTask.CompletedTask;
}
