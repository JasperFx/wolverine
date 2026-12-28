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

        // GH-6501. The listen-only slots with this slot's index follow it onto this node, after it, so the companion
        // queue they bridge into is running again before anything arrives through them
        foreach (var listenOnly in _endpoint.ListenOnlySlots)
        {
            await _runtime.Endpoints.StartListenerAsync(listenOnly, cancellationToken);
        }

        // GH-3604: the family hands out ONE cached agent instance per endpoint for the life of the runtime,
        // so a restart lands on the very object a previous StopAsync() marked Stopped. Without resetting the
        // status here, a node that has ever given this listener up runs it but reports it as not running --
        // it never appears in AllRunningAgentUris() again, and CheckHealthAsync() below reports Unhealthy
        // forever.
        Status = AgentStatus.Running;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // GH-6501. The listen-only slots stop taking in messages first. Only then does this slot stop, and its stop is
        // what drains the companion queue they all bridge into, so nothing reaches that queue after the drain
        foreach (var listenOnly in _endpoint.ListenOnlySlots)
        {
            await _runtime.Endpoints.StopListenerAsync(listenOnly, cancellationToken);
        }

        await _runtime.Endpoints.StopListenerAsync(_endpoint, cancellationToken);
        Status = AgentStatus.Stopped;
    }

    public Uri Uri { get; set; }

    public AgentStatus Status { get; set; } = AgentStatus.Running;

    /// <summary>
    /// Human-readable description for monitoring tools — see
    /// <see cref="IAgent.Description"/>.
    /// </summary>
    public string Description => _endpoint.ListenOnlySlots.Count == 0
        ? $"Exclusive listener for {_endpoint.Uri} — only one node at a time holds the listening role for this endpoint, so the cluster avoids competing consumers."
        : $"Exclusive listener for {_endpoint.Uri} and the listen-only global partition slots {_endpoint.ListenOnlySlots.Select(x => x.Uri.ToString()).Join(", ")} — only one node at a time holds the listening role for this slot index on every transport, so the cluster avoids competing consumers.";

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        if (Status != AgentStatus.Running)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy($"Agent {Uri} is {Status}"));
        }

        // GH-6501. The listen-only slots this agent runs count too; the first one that is not healthy speaks for all
        foreach (var listenOnly in _endpoint.ListenOnlySlots)
        {
            var health = listenerHealth(listenOnly);
            if (health.Status != HealthStatus.Healthy) return Task.FromResult(health);
        }

        return Task.FromResult(listenerHealth(_endpoint));
    }

    private HealthCheckResult listenerHealth(Endpoint endpoint)
    {
        var listeningAgent = _runtime.Endpoints.FindListeningAgent(endpoint.Uri);
        if (listeningAgent == null)
        {
            return HealthCheckResult.Healthy();
        }

        // GH-6331: a fenced database queue listener without its lock is not polling, whatever its status says
        if (listeningAgent.FenceHealth(endpoint.EndpointName) is { } fenceHealth)
        {
            return fenceHealth;
        }

        return listeningAgent.Status switch
        {
            ListeningStatus.TooBusy => HealthCheckResult.Degraded($"Listener {endpoint.EndpointName} is too busy"),
            ListeningStatus.Paused => HealthCheckResult.Degraded($"Listener {endpoint.EndpointName} is administratively paused and will not self-resume"),
            ListeningStatus.GloballyLatched => HealthCheckResult.Unhealthy($"Listener {endpoint.EndpointName} is globally latched"),
            _ => HealthCheckResult.Healthy()
        };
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

        var endpoints = _runtime.Endpoints.ExclusiveListeners().ToArray();
        _agents = endpoints.Select(e => new ExclusiveListenerAgent(e, runtime))
            .ToDictionary(e => e.Uri);

        // GH-7059: the slots of a topology kept to labelled nodes, grouped by the labels they need
        _labelled = endpoints
            .Where(x => x.RequiredNodeLabels.Length > 0)
            .GroupBy(x => x.RequiredNodeLabels.Join(","))
            .Select(g => (g.First().RequiredNodeLabels, g.Select(ExclusiveListenerAgent.AgentUriFor).ToHashSet()))
            .ToArray();
    }

    private readonly (string[] Labels, HashSet<Uri> Agents)[] _labelled;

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
        if (_labelled.Length == 0)
        {
            assignments.DistributeEvenly(SchemeName);
            return new ValueTask();
        }

        // GH-7059: the listeners that may run anywhere, then each set of slots kept to labelled nodes, over those nodes only
        assignments.DistributeEvenly(SchemeName, uri => !_labelled.Any(x => x.Agents.Contains(uri)));
        foreach (var (labels, agents) in _labelled)
        {
            assignments.DistributeEvenlyOnNodesWith(SchemeName, agents.Contains, labels);
        }

        return new ValueTask();
    }
}