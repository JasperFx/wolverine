# Leader Election and Agents

![Who's in charge?](/leader-election.webp)

Wolverine has a couple important features that enable Wolverine to distribute stateful, background work by assigning
running agents to certain running nodes within an application cluster. To do so, Wolverine has a built in [leader election](https://en.wikipedia.org/wiki/Leader_election)
feature so that it can make one single node run a "leadership agent" that continuously ensures that all known and supported
agents are running within the system on a single node.

Here's an illustration of that work distribution:

![Work Distribution across Nodes](/leader-election-diagram.png)

Within Wolverine itself, there are a couple types of "agents" that Wolverine distributes:

1. The ["durability agents"](/guide/durability/) that poll against message stores for any stranded inbox or outbox messages that might need to 
   be recovered and pushed along. Wolverine runs exactly one agent for each message store in the system, and distributes these
   across the cluster
2. "Exclusive Listeners" within Wolverine when you direct Wolverine to only listen to a queue, topic, or message subscription 
   on a single node. This happens when you use the [strictly ordered listening](/guide/messaging/listeners#strictly-ordered-listeners) option. 
3. In conjunction with [Marten](https://martendb.io), the [Wolverine managed projection and subscription distribution](/guide/durability/marten/distribution) uses Wolverine's agent assignment
   capability to make sure each projection or subscription is running on exactly one node. [Polecat](/guide/durability/polecat/distribution) has the same feature
4. [Actors](/guide/durability/actors). Wolverine divides all actors into "slots", and runs each slot on one node at a time

## Built for Production Chaos

This subsystem looks simple on a whiteboard, and it's anything but simple in production. Nodes don't join and leave a cluster
politely. Over the last several months, mostly through JasperFx client engagements with very large systems (one with 512 tenant databases
and over 18,000 projection agents, deployed blue/green every few days), we put a great deal of work into making leader election
and agent assignment reliable and fast when the environment is misbehaving. The whole story is in
[Wolverine's Agent Assignment at Scale](https://jasperfx.net/news/wolverine-agent-assignment-at-scale).

We used ideas from *Residuality Theory* to do it. Rather than trying to predict the exact failures a cluster would see, we threw
random stress at the subsystem (nodes joining, leaving, and dying in any order, at any moment), looked at what was left
standing afterward, and kept hardening it until what was left was always a working cluster.

These are the kinds of trouble Wolverine guards against today:

| What happens in production | What used to go wrong | What Wolverine does now |
| --- | --- | --- |
| **Kubernetes starts all your pods at once** | The first pod up saw no other nodes and took every agent, then gave them back one stop and start at a time | The first leader waits a moment for the other nodes to register before assigning a large set of agents |
| **A node dies without a clean shutdown**, like a pod that's killed or runs out of memory | The leader waited a long time for the dead node to confirm that it had stopped its agents | The leader notices the node is gone and reassigns its agents right away |
| **The leader itself dies**, maybe in the middle of a deployment | The new leader couldn't see the starts its predecessor had just sent, and started the same agents a second time | A new leader holds back for one evaluation so those starts can show up, and a duplicate agent is detected and stopped |
| **A node pauses** for a garbage collection, a slow disk, or a frozen container | One stale reading was enough for a healthy node to be ejected, get its agents back, and be ejected again | A node is only ejected after several stale readings in a row, and only the leader may remove a stale leader |
| **Rebalancing after nodes come and go** | A small change in the node set turned into thousands of stops and starts, sometimes in a loop that never settled | Agents stay where they are unless there's a reason to move them, and all of a database's agents are kept together |
| **Blue/green deployment**, with two versions of your application running side by side | Agents could all pile up on the first new node while the others got nothing | Each node advertises the agents it can run, and agents only go to nodes that know them, spread across those nodes |
| **Scaling down to one overloaded node** | The survivor accepted everything, ran out of memory, and the leader kept trying | With [capacity-aware assignment](/guide/durability/leadership-and-troubleshooting#capacity-aware-agent-assignment), a node over its limit isn't given more work |

All of that is tested with a simulated cluster that runs the leader's real code through seeded, random schedules of node joins,
departures, leader replacements and leader deaths, checking after every step that no agent ever runs on two nodes. The leader election itself has a compliance test suite that
runs against every message store Wolverine supports.

::: tip
[CritterWatch](https://jasperfx.net/our-products/critterwatch/) shows you the nodes of your cluster, which one is the leader, and
which node every agent is running on. It's the easiest way to see what this subsystem is doing in a running system.
:::

## Enabling Leader Election

Leader election is on by default in Wolverine **if** you have any type of message persistence configured for your 
application and some mechanism for cross node communication. First though, let's talk about message persistence. It could be by PostgreSQL:

<!-- snippet: sample_setup_postgresql_storage -->
<a id='snippet-sample_setup_postgresql_storage'></a>
```cs
var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("postgres");

builder.Host.UseWolverine(opts =>
{
    // Setting up Postgresql-backed message storage
    // This requires a reference to Wolverine.Postgresql
    opts.PersistMessagesWithPostgresql(connectionString!);

    // Other Wolverine configuration
});

// This is rebuilding the persistent storage database schema on startup
// and also clearing any persisted envelope state
builder.Host.UseResourceSetupOnStartup();

var app = builder.Build();

// Other ASP.Net Core configuration...

// Using JasperFx opens up command line utilities for managing
// the message storage
return await app.RunJasperFxCommands(args);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Persistence/PersistenceTests/Samples/DocumentationSamples.cs#L174-L199' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_setup_postgresql_storage' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Every other [message persistence option](/guide/durability/) works too: SQL Server, the Marten, Polecat and Fisher integrations, RavenDB, and the rest.

Next, we need to have some kind of mechanism for cross node communication within Wolverine in the form
of control queues for each node. When Wolverine bootstraps, it uses the message persistence to save
information about the new node including a `Uri` for a control endpoint where other Wolverine nodes should
send messages to "control" agent assignments. 

If you're using any of the message persistence options above, there's a fallback mechanism using the associated
databases to act as a simplistic message queue between nodes. For better results though, some of the transports in Wolverine
can instead use a non-durable queue for each node, which is faster. The [Rabbit MQ transport](/guide/messaging/transports/rabbitmq/), the [Azure Service Bus transport](/guide/messaging/transports/azureservicebus/), and the [Amazon SQS transport](/guide/messaging/transports/sqs/) support this feature. 

See [Troubleshooting and Leadership Election](/guide/durability/leadership-and-troubleshooting) for how to turn those control queues on, and for the health check settings.

## Seeing What's Running Where

[CritterWatch](https://jasperfx.net/our-products/critterwatch/) is the supported way to watch your nodes and agents. Without it, the `wolverine_nodes` and `wolverine_node_assignments`
tables of a relational message store show the running nodes and where Wolverine thinks each agent is, and the leader is the node
assigned the `wolverine://leader` agent. See [Troubleshooting and Leadership Election](/guide/durability/leadership-and-troubleshooting).

## Choosing What Runs Where

By default, every node can run every kind of agent, and the leader distributes them evenly. If that's not what you want:

* [Node Roles](/guide/durability/node-roles) <Badge type="tip" text="7.0" /> lets you say that some nodes only serve HTTP requests, while others handle messages, or run the projections
* [Capacity-Aware Agent Assignment](/guide/durability/leadership-and-troubleshooting#capacity-aware-agent-assignment) <Badge type="tip" text="6.40" /> takes the
  load of each node into account

## Disabling Leader Election

If you want to disable leader election and all the cross node traffic, or maybe if you just want to optimize automated 
testing scenarios by making a newly launched process automatically start up all possible agents immediately, you can use
the `DurabilityMode.Solo` setting as shown below:

<!-- snippet: sample_configuring_the_solo_mode -->
<a id='snippet-sample_configuring_the_solo_mode'></a>
```cs
var builder = Host.CreateApplicationBuilder();

builder.UseWolverine(opts =>
{
    opts.Services.AddMarten("some connection string")

        // This adds quite a bit of middleware for
        // Marten
        .IntegrateWithWolverine();

    // You want this maybe!
    opts.Policies.AutoApplyTransactions();

    if (builder.Environment.IsDevelopment())
    {
        // But wait! Optimize Wolverine for usage as
        // if there would never be more than one node running
        opts.Durability.Mode = DurabilityMode.Solo;
    }
});

using var host = builder.Build();
await host.StartAsync();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/DocumentationSamples/DurabilityModes.cs#L54-L80' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configuring_the_solo_mode' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

For testing, you also have this helper:

<!-- snippet: sample_using_run_wolverine_in_solo_mode_with_extension -->
<a id='snippet-sample_using_run_wolverine_in_solo_mode_with_extension'></a>
```cs
// This is bootstrapping the actual application using
// its implied Program.Main() set up
// For non-Alba users, this is using IWebHostBuilder 
Host = await AlbaHost.For<WolverineWebApi.Program>(x =>
{
    x.ConfigureServices(services =>
    {
        // Override the Wolverine configuration in the application
        // to run the application in "solo" mode for faster
        // testing cold starts
        services.RunWolverineInSoloMode();

        // And just for completion, disable all Wolverine external
        // messaging transports
        services.DisableAllExternalWolverineTransports();
    });
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/IntegrationContext.cs#L25-L44' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_run_wolverine_in_solo_mode_with_extension' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Likewise, any other `DurabilityMode` setting than `Balanced` (the default) will
disable leader election.

## A Single Agent for the Whole Cluster <Badge type="tip" text="5.14" /> {#singular-agent}

What if all you really want is one background process, and it should only ever be running on one node at a time? That's
the most common need, and Wolverine has the `SingularAgent` base class for exactly that:

<!-- snippet: sample_leader_election_singular_agent -->
<a id='snippet-sample_leader_election_singular_agent'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/LeaderElection/Agents.cs#L9-L39' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_leader_election_singular_agent' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Register it, and Wolverine starts it on one node, and starts it on another node if that one goes away:

<!-- snippet: sample_leader_election_register_agents -->
<a id='snippet-sample_leader_election_register_agents'></a>
```cs
// A single agent for the whole cluster
opts.Services.AddSingularAgent<NightlyCleanupAgent>();

// A family of agents
opts.Services.AddSingleton<IAgentFamily, FolderWatcherFamily>();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/LeaderElection/Agents.cs#L101-L107' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_leader_election_register_agents' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: info
`SingularAgent` assigns itself to the "first" node that is not the leader, but will
choose the leader if there is only one node. It won't reassign itself to other
nodes as long as it is running anywhere. If you need more sophisticated assignment logic, write an agent family as shown next.
:::

## Writing Your Own Agent Family

When you have *many* stateful things to spread across a cluster, write a family of agents. Each agent is an implementation of this interface:

<!-- snippet: sample_iagent -->
<a id='snippet-sample_iagent'></a>
```cs
/// <summary>
///     Models a constantly running background process within a Wolverine
///     node cluster
/// </summary>
public interface IAgent : IHostedService, IHealthCheck
{
    /// <summary>
    ///     Unique identification for this agent within the Wolverine system
    /// </summary>
    Uri Uri { get; }

    /// <summary>
    ///     Current status of this agent
    /// </summary>
    AgentStatus Status { get; }

    /// <summary>
    ///     Human-readable description of what this agent does on a given
    ///     node. Surfaced in monitoring tools (e.g. CritterWatch) so
    ///     operators don't have to recognise an agent purely by its URI
    ///     scheme. The default implementation returns a generic
    ///     "{scheme} agent: {Uri}" string; override in concrete agent
    ///     types to provide more specific text. Kept as a default
    ///     interface member so existing <see cref="IAgent"/>
    ///     implementations stay source-compatible.
    /// </summary>
    string Description => $"{Uri.Scheme} agent: {Uri}";

    /// <summary>
    ///     Default health check implementation based on agent status.
    ///     Override in implementations for more specific health reporting.
    /// </summary>
    Task<HealthCheckResult> IHealthCheck.CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken)
    {
        return Task.FromResult(Status == AgentStatus.Running
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy($"Agent {Uri} is {Status}"));
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Wolverine/Runtime/Agents/IAgent.cs#L8-L51' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_iagent' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Note that you could use [BackgroundService](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/host/hosted-services) as a base class.
Here's an agent that watches one folder for files:

<!-- snippet: sample_leader_election_agent -->
<a id='snippet-sample_leader_election_agent'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/LeaderElection/Agents.cs#L41-L62' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_leader_election_agent' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The `Uri` just needs to be unique. Wolverine uses it as the identifier to track where and whether each agent is running.

The second piece is the family, which tells Wolverine which agents exist, builds them, and decides how they are distributed:

<!-- snippet: sample_iagentfamily -->
<a id='snippet-sample_iagentfamily'></a>
```cs
/// <summary>
///     Pluggable model for managing the assignment and execution of stateful, "sticky"
///     background agents on the various nodes of a running Wolverine cluster
/// </summary>
public interface IAgentFamily
{
    /// <summary>
    ///     Uri scheme for this family of agents
    /// </summary>
    string Scheme { get; }

    /// <summary>
    ///     List of all the possible agents by their identity for this family of agents
    /// </summary>
    /// <returns></returns>
    ValueTask<IReadOnlyList<Uri>> AllKnownAgentsAsync();

    /// <summary>
    ///     Create or resolve the agent for this family
    /// </summary>
    /// <param name="uri"></param>
    /// <param name="wolverineRuntime"></param>
    /// <returns></returns>
    ValueTask<IAgent> BuildAgentAsync(Uri uri, IWolverineRuntime wolverineRuntime);

    /// <summary>
    ///     All supported agent uris by this node instance
    /// </summary>
    /// <returns></returns>
    ValueTask<IReadOnlyList<Uri>> SupportedAgentsAsync();

    /// <summary>
    ///     Assign agents to the currently running nodes when new nodes are detected or existing
    ///     nodes are deactivated
    /// </summary>
    /// <param name="assignments"></param>
    /// <returns></returns>
    ValueTask EvaluateAssignmentsAsync(AssignmentGrid assignments);

    /// <summary>
    ///     GH-5601. The workload a node has to run (<see cref="DurabilitySettings.Workloads" />) to be given this
    ///     family's agents. The default is <see cref="NodeWorkloads.Messaging" />, so a custom family is treated as
    ///     messaging work unless it says otherwise
    /// </summary>
    NodeWorkloads RequiredWorkload => NodeWorkloads.Messaging;
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Wolverine/Runtime/Agents/IAgentFamily.cs#L23-L71' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_iagentfamily' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

And here's the whole family for the folder watchers:

<!-- snippet: sample_leader_election_agent_family -->
<a id='snippet-sample_leader_election_agent_family'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/LeaderElection/Agents.cs#L64-L95' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_leader_election_agent_family' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Register the family as an `IAgentFamily` in your DI container, as in the registration sample above. Wolverine finds every one of them when it starts.

The `Scheme` has to be unique across your families. `EvaluateAssignmentsAsync()` is your hook for the distribution strategy, and
`DistributeEvenly()` is the simple one. Wolverine's own distribution of Marten projections uses `DistributeEvenlyWithBlueGreenSemantics()` instead,
which only gives an agent to the nodes that list it in `SupportedAgentsAsync()`. That's what makes a blue/green deployment work
when version 3 of a projection doesn't exist on the "blue" nodes.

The `AssignmentGrid` tells you the current state of your application in terms of which node is the leader, what
all the currently running nodes are, and which agents are running on which nodes. Beyond the even distribution,
the `AssignmentGrid` has fine grained API methods to start, stop, or reassign individual agents to specific running nodes.

To wrap this up, I'm trying to guess at the questions you might have and see if I can cover all the bases:

* **Is some kind of persistence necessary?** Yes, absolutely. Wolverine has to have some way to "know" what nodes are running and which agents are really running on each node.
* **How does Wolverine do health checks for each node?** If you look in the wolverine_nodes table when using PostgreSQL or Sql Server, you'll see a heartbeat column with a timestamp. Each Wolverine application is running a polling operation that updates its heartbeat timestamp and also checks that there is a known leader node. In normal shutdown, Wolverine tries to gracefully mark the current node as offline and send a message to the current leader node if there is one telling the leader that the node is shutting down. In real world usage though, Kubernetes or who knows what is frequently killing processes without a clean shutdown. In that case, the leader node will be able to detect stale nodes that are offline, eject them from the node persistence, and redistribute agents.
* **Can Wolverine switch over the leadership role?** Yes, and that should be relatively quick. Plus Wolverine would keep trying to start a leader election if none is found. The new leader is normally in place within one or two health checks. [CritterWatch](https://jasperfx.net/our-products/critterwatch/) shows you the nodes, which one is the leader, and where every agent is running.
* **How does the leadership election work?** Crudely and effectively. As part of its regular health check, every node that's allowed to be the leader tries to get one global lock from the message store. That's an advisory lock in PostgreSQL, and whatever is the closest thing in the other databases. The node that gets the lock is the leader for as long as it can hold on to it. A leader that finds out it lost the lock steps down, and one of the other nodes gets the lock at its next health check.

## Next Steps

* [Wolverine's Agent Assignment at Scale](https://jasperfx.net/news/wolverine-agent-assignment-at-scale), the story of hardening this subsystem
* [Troubleshooting and Leadership Election](/guide/durability/leadership-and-troubleshooting)
* [Recurring Messages](/guide/messaging/recurring), if your background process is really just a message on a schedule
* [Actors](/guide/durability/actors), if you need one of something per order, device, or customer instead of one per application
* [Dealing with Concurrency](/tutorials/concurrency)
