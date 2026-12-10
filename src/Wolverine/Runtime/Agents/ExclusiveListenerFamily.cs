using JasperFx;
using JasperFx.Core;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Wolverine.Configuration;
using Wolverine.Transports;

namespace Wolverine.Runtime.Agents;

internal class ExclusiveListenerAgent : IAgent
{
    private readonly Endpoint _endpoint;
    private readonly IWolverineRuntime _runtime;

    public ExclusiveListenerAgent(Endpoint endpoint, IWolverineRuntime runtime)
    {
        _endpoint = endpoint;
        _runtime = runtime;

        // Include the endpoint's transport scheme so two endpoints that share the same logical
        // EndpointName across different transports (e.g. a "critterwatch" queue on both Rabbit and
        // SQS) don't collapse to the same agent Uri and collide in the family's ToDictionary. GH-3027.
        Uri = AgentUriFor(_endpoint);
    }

    /// <summary>
    ///     The agent Uri of the exclusive listener of <paramref name="endpoint" />. GH-6337: the actor registry finds the node
    ///     that owns an actor's slot by looking for it in the persisted agent assignments
    /// </summary>
    internal static Uri AgentUriFor(Endpoint endpoint) =>
        new($"{ExclusiveListenerFamily.SchemeName}://{endpoint.Uri.Scheme}/{endpoint.EndpointName}");

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _runtime.Endpoints.StartListenerAsync(_endpoint, cancellationToken);

        // GH-3604: the family hands out ONE cached agent instance per endpoint for the life of the runtime,
        // so a restart lands on the very object a previous StopAsync() marked Stopped. Without resetting the
        // status here, a node that has ever given this listener up runs it but reports it as not running --
        // it never appears in AllRunningAgentUris() again, and CheckHealthAsync() below reports Unhealthy
        // forever.
        Status = AgentStatus.Running;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _runtime.Endpoints.StopListenerAsync(_endpoint, cancellationToken);
        Status = AgentStatus.Stopped;
    }

    public Uri Uri { get; set; }

    public AgentStatus Status { get; set; } = AgentStatus.Running;

    /// <summary>
    /// Human-readable description for monitoring tools — see
    /// <see cref="IAgent.Description"/>.
    /// </summary>
    public string Description => $"Exclusive listener for {_endpoint.Uri} — only one node at a time holds the listening role for this endpoint, so the cluster avoids competing consumers.";

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        if (Status != AgentStatus.Running)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy($"Agent {Uri} is {Status}"));
        }

        var listeningAgent = _runtime.Endpoints.FindListeningAgent(_endpoint.Uri);
        if (listeningAgent == null)
        {
            return Task.FromResult(HealthCheckResult.Healthy());
        }

        // GH-6331: a fenced database queue listener without its lock is not polling, whatever its status says
        if (listeningAgent.FenceHealth(_endpoint.EndpointName) is { } fenceHealth)
        {
            return Task.FromResult(fenceHealth);
        }

        return Task.FromResult(listeningAgent.Status switch
        {
            ListeningStatus.TooBusy => HealthCheckResult.Degraded($"Listener {_endpoint.EndpointName} is too busy"),
            ListeningStatus.Paused => HealthCheckResult.Degraded($"Listener {_endpoint.EndpointName} is administratively paused and will not self-resume"),
            ListeningStatus.GloballyLatched => HealthCheckResult.Unhealthy($"Listener {_endpoint.EndpointName} is globally latched"),
            _ => HealthCheckResult.Healthy()
        });
    }
}

internal class ExclusiveListenerFamily : IStaticAgentFamily, IExternalListenerAgentFamily
{
    private readonly IWolverineRuntime _runtime;
    internal const string SchemeName = "wolverine-listener";

    #pragma warning disable CS0414
    private readonly WolverineOptions _options = null!;
    #pragma warning restore CS0414
    private readonly Dictionary<Uri,ExclusiveListenerAgent> _agents;

    public ExclusiveListenerFamily(IWolverineRuntime runtime)
    {
        _runtime = runtime;

        _agents = _runtime.Endpoints.ExclusiveListeners().Select(e => new ExclusiveListenerAgent(e, runtime))
            .ToDictionary(e => e.Uri);
    }

    public string Scheme { get; set; } = SchemeName;
    public ValueTask<IReadOnlyList<Uri>> AllKnownAgentsAsync()
    {
        var uris = _agents.Keys.ToList();
        return ValueTask.FromResult<IReadOnlyList<Uri>>(uris);
    }

    public ValueTask<IAgent> BuildAgentAsync(Uri uri, IWolverineRuntime wolverineRuntime)
    {
        if (_agents.TryGetValue(uri, out var agent))
        {
            return ValueTask.FromResult<IAgent>(agent);
        }

        throw new InvalidAgentException(
            $"'{uri}' is not a known exclusive listener Uri. The valid values for this system are {_agents.Keys.Select(x => x.ToString()).Join(", ")}");
    }

    public ValueTask<IReadOnlyList<Uri>> SupportedAgentsAsync()
    {
        return AllKnownAgentsAsync();
    }

    public ValueTask EvaluateAssignmentsAsync(AssignmentGrid assignments)
    {
        assignments.DistributeEvenly(SchemeName);

        return new ValueTask();
    }
}