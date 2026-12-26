using Microsoft.Extensions.DependencyInjection;
using JasperFx.Core;
using Spectre.Console;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;

namespace FolderTransport;

#region sample_folder_transport

public class FolderTransport : BrokerTransport<FolderEndpoint>, IAsyncDisposable
{
    public const string ProtocolName = "folder";

    private readonly LightweightCache<string, FolderEndpoint> _queues;
    private FolderEndpoint? _replies;

    // Options.Transports.GetOrCreate<FolderTransport>() needs a constructor without arguments
    public FolderTransport() : base(ProtocolName, "Folders", ["folder"])
    {
        _queues = new LightweightCache<string, FolderEndpoint>(name => new FolderEndpoint(name, this));
    }

    /// <summary>The connection string of this transport</summary>
    public string RootDirectory { get; set; } = Path.Combine(Path.GetTempPath(), "wolverine-folders");

    public FolderEndpoint QueueFor(string queueName)
    {
        // Applies PrefixIdentifiers(), then SanitizeIdentifier()
        var actualName = MaybeCorrectName(queueName);
        var endpoint = _queues[actualName];
        endpoint.EndpointName = queueName;
        return endpoint;
    }

    // The queue name is the host of the endpoint's Uri, and Uri lower cases that
    public override string SanitizeIdentifier(string identifier) => identifier.ToLowerInvariant();

    // ---- The two members every transport needs ----

    protected override IEnumerable<FolderEndpoint> endpoints() => _queues;

    // folder://orders => the "orders" queue, which may not have been mentioned before
    protected override FolderEndpoint findEndpointByUri(Uri uri) => _queues[uri.Host];

    // ---- What BrokerTransport adds ----

    public override Uri ResourceUri => new(Path.GetFullPath(RootDirectory));

    // Called at start up, and again by every resource command. Wolverine retries it when it throws
    public override ValueTask ConnectAsync(IWolverineRuntime runtime)
    {
        if (AutoProvision)
        {
            Directory.CreateDirectory(RootDirectory);
        }
        else if (!Directory.Exists(RootDirectory))
        {
            throw new DirectoryNotFoundException(
                $"The folder transport's root directory '{RootDirectory}' does not exist. Create it, or use AutoProvision()");
        }

        return ValueTask.CompletedTask;
    }

    // The columns "dotnet run -- resources list" shows, from FolderEndpoint.GetAttributesAsync()
    public override IEnumerable<PropertyColumn> DiagnosticColumns()
    {
        yield return new PropertyColumn("Queue Name", "name");
        yield return new PropertyColumn("Messages", "count", Justify.Right);
        yield return new PropertyColumn("Dead Letters", "errors", Justify.Right);
    }

    // Every node gets a queue of its own that brings the answers to its InvokeAsync<T>() calls back to it
    protected override void tryBuildSystemEndpoints(IWolverineRuntime runtime)
    {
        if (_replies != null || !SystemReplyEndpoint.ShouldBuild(runtime)) return;

        var node = SystemReplyEndpoint.NodeIdentity(runtime);
        var name = SanitizeIdentifier($"wolverine.response.{runtime.Options.ServiceName}.{node}");

        _replies = new FolderEndpoint(name, this, EndpointRole.System)
        {
            IsListener = true,
            IsUsedForReplies = true
        };

        _queues[name] = _replies;
    }

    public override WolverineTransportHealthCheck BuildHealthCheck(IWolverineRuntime runtime)
    {
        return new FolderHealthCheck(this, runtime.Services.GetRequiredService<TimeProvider>());
    }

    // Transports are disposed with the application. Nobody else will ever use this node's reply queue
    public ValueTask DisposeAsync()
    {
        _replies?.Queue.Delete();
        return ValueTask.CompletedTask;
    }
}

#endregion

#region sample_folder_health_check

public class FolderHealthCheck : WolverineTransportHealthCheck
{
    private readonly FolderTransport _transport;
    private readonly TimeProvider _clock;

    public FolderHealthCheck(FolderTransport transport, TimeProvider clock)
    {
        _transport = transport;
        _clock = clock;
    }

    public override string TransportName => _transport.Name;
    public override string Protocol => _transport.Protocol;

    public override Task<TransportHealthResult> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        var reachable = Directory.Exists(_transport.RootDirectory);

        return Task.FromResult(new TransportHealthResult(TransportName, Protocol,
            reachable ? TransportHealthStatus.Healthy : TransportHealthStatus.Unhealthy,
            reachable ? null : $"Cannot reach '{_transport.RootDirectory}'",
            _clock.GetUtcNow()));
    }

    public override Task<long?> GetBrokerQueueDepthAsync(Uri endpointUri, CancellationToken cancellationToken = default)
    {
        var endpoint = _transport.Endpoints().OfType<FolderEndpoint>().FirstOrDefault(x => x.Uri == endpointUri);
        return Task.FromResult<long?>(endpoint?.Queue.CountReady());
    }
}

#endregion
