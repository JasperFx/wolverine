using JasperFx;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;

namespace TutorialSamples.LeaderElection;

#region sample_leader_election_singular_agent
// One background process that should only ever run on one node of the cluster
public class NightlyCleanupAgent : SingularAgent
{
    private Timer? _timer;

    // The agent's Uri will be "nightly-cleanup://" in the diagnostics
    // and in the node assignment storage
    public NightlyCleanupAgent() : base("nightly-cleanup")
    {
    }

    // Wolverine calls this on the one node it picks to run the agent
    protected override Task startAsync(CancellationToken cancellationToken)
    {
        _timer = new Timer(_ => cleanUp(), null, TimeSpan.FromMinutes(1), TimeSpan.FromHours(1));
        return Task.CompletedTask;
    }

    private void cleanUp()
    {
        // Do the work...
    }

    // And calls this when the node shuts down, or when the agent is moved to another node
    protected override async Task stopAsync(CancellationToken cancellationToken)
    {
        if (_timer != null) await _timer.DisposeAsync();
    }
}
#endregion

#region sample_leader_election_agent
// Watches one folder for files to import
public class FolderWatcherAgent(Uri uri) : IAgent
{
    public Uri Uri { get; } = uri;
    public AgentStatus Status { get; private set; } = AgentStatus.Stopped;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // Start watching the folder...
        Status = AgentStatus.Running;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        // Stop watching the folder...
        Status = AgentStatus.Stopped;
        return Task.CompletedTask;
    }
}
#endregion

#region sample_leader_election_agent_family
// One agent for each folder, spread across the nodes of the cluster
public class FolderWatcherFamily : IAgentFamily
{
    private readonly string[] _folders = ["invoices", "orders", "returns"];

    // The Uri of every agent in this family starts with this
    public string Scheme => "folder-watcher";

    // Every agent that should be running somewhere in the cluster
    public ValueTask<IReadOnlyList<Uri>> AllKnownAgentsAsync()
    {
        IReadOnlyList<Uri> uris = _folders.Select(folder => new Uri($"{Scheme}://{folder}")).ToList();
        return ValueTask.FromResult(uris);
    }

    // The agents that *this* node knows how to run. A newer version of the application
    // might know about more folders than an older version that's still running
    public ValueTask<IReadOnlyList<Uri>> SupportedAgentsAsync() => AllKnownAgentsAsync();

    // Called on the node that an agent is assigned to
    public ValueTask<IAgent> BuildAgentAsync(Uri uri, IWolverineRuntime wolverineRuntime)
        => ValueTask.FromResult<IAgent>(new FolderWatcherAgent(uri));

    // Called on the leader, to decide which node runs which agent
    public ValueTask EvaluateAssignmentsAsync(AssignmentGrid assignments)
    {
        assignments.DistributeEvenly(Scheme);
        return ValueTask.CompletedTask;
    }
}
#endregion

public static class LeaderElectionConfiguration
{
    public static void Configure(WolverineOptions opts)
    {
        #region sample_leader_election_register_agents
        // A single agent for the whole cluster
        opts.Services.AddSingularAgent<NightlyCleanupAgent>();

        // A family of agents
        opts.Services.AddSingleton<IAgentFamily, FolderWatcherFamily>();
        #endregion
    }
}
