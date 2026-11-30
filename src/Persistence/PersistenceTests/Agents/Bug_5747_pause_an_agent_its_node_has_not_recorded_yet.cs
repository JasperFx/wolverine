using IntegrationTests;
using JasperFx;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Postgresql;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Xunit;

namespace PersistenceTests.Agents;

/// <summary>
/// GH-5747. A node counts an agent as running before it has written the agent's assignment row, and for the
/// whole of an in-flight start it has neither. <c>ApplyRestrictionsAsync</c> decided where to send a pause's
/// stop from that row (or from the leader's in-memory pending ledger, which a pause issued anywhere but the
/// leader cannot see), so a pause landing in that window sent no stop at all and returned with the agent still
/// running. Only the leader's next evaluation caught it.
///
/// <para>Both windows are staged on one node with the health-check loop silenced, so the only evaluation that
/// runs is the one the pause drives itself, and the agent is started on the node directly rather than through
/// the leader, so no pending-ledger entry covers it.</para>
/// </summary>
public class Bug_5747_pause_an_agent_its_node_has_not_recorded_yet : IAsyncLifetime
{
    private const string SchemaName = "bug5747";

    private readonly ITestOutputHelper _output;
    private IHost _host = null!;
    private WolverineRuntime _runtime = null!;

    public Bug_5747_pause_an_agent_its_node_has_not_recorded_yet(ITestOutputHelper output)
    {
        _output = output;
    }

    public async ValueTask InitializeAsync()
    {
        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync();
            await conn.DropSchemaAsync(SchemaName);
        }

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Services.AddSingleton<IAgentFamily, GatedAgentFamily>();
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, SchemaName);
                opts.Services.AddSingleton<ILoggerProvider>(new OutputLoggerProvider(_output));
                opts.Services.AddResourceSetupOnStartup();

                opts.Durability.Mode = DurabilityMode.Balanced;

                // Nothing but the pause's own evaluation may run, or the leader's next pass would stop the agent
                // and hide the defect
                opts.Durability.HealthCheckPollingTime = 1.Hours();
                opts.Durability.CheckAssignmentPeriod = 1.Hours();
            }).StartAsync();

        _runtime = (WolverineRuntime)_host.Services.GetRequiredService<IWolverineRuntime>();
        await _runtime.Agents.KickstartHealthDetectionAsync();
    }

    public async ValueTask DisposeAsync()
    {
        GatedAgentFamily.Agent.Release();
        await _host.StopAsync();
        _host.Dispose();
    }

    private Task pauseAsync()
    {
        var restrictions = new AgentRestrictions([]);
        restrictions.PauseAgent(GatedAgentFamily.AgentUri);
        return _runtime.Agents.ApplyRestrictionsAsync(restrictions, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task pausing_an_agent_that_is_running_but_not_yet_recorded_stops_it()
    {
        GatedAgentFamily.Agent.Reset(gated: false);
        await _runtime.NodeController!.StartAgentAsync(GatedAgentFamily.AgentUri);

        // The state between StartAgentAsync registering the agent and writing its assignment row
        await _runtime.Storage.Nodes.RemoveAssignmentAsync(_runtime.Options.UniqueNodeId, GatedAgentFamily.AgentUri,
            TestContext.Current.CancellationToken);
        _runtime.Agents.AllRunningAgentUris().ShouldContain(GatedAgentFamily.AgentUri);

        await pauseAsync();

        _runtime.Agents.AllRunningAgentUris().ShouldNotContain(GatedAgentFamily.AgentUri,
            "the pause returned with the agent still running on a node that had not recorded it yet");
        GatedAgentFamily.Agent.Status.ShouldBe(AgentStatus.Stopped);
    }

    [Fact]
    public async Task pausing_an_agent_whose_start_is_still_in_flight_stops_it_once_the_start_completes()
    {
        GatedAgentFamily.Agent.Reset(gated: true);
        var starting = _runtime.NodeController!.StartAgentAsync(GatedAgentFamily.AgentUri);
        await GatedAgentFamily.Agent.Entered.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        await pauseAsync();

        // The start finishes after the pause has already been applied
        GatedAgentFamily.Agent.Release();
        await starting.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        _runtime.Agents.AllRunningAgentUris().ShouldNotContain(GatedAgentFamily.AgentUri,
            "a start that was in flight when the pause landed came up and stayed up");
        GatedAgentFamily.Agent.Status.ShouldBe(AgentStatus.Stopped);

        var (nodes, _) = await _runtime.Storage.Nodes.LoadNodeAgentStateAsync(TestContext.Current.CancellationToken);
        nodes.SelectMany(x => x.ActiveAgents).ShouldNotContain(GatedAgentFamily.AgentUri,
            "the reverted start left its assignment row behind");
    }

    /// <summary>
    /// Knows of no agents, so the leader never places this one itself: the test starts it on the node directly,
    /// the way a start the pausing node has no ledger entry for looks to the pause.
    /// </summary>
    public class GatedAgentFamily : IAgentFamily
    {
        public static readonly Uri AgentUri = new("gated://one");
        public static readonly GatedAgent Agent = new(AgentUri);

        public string Scheme => "gated";

        public ValueTask<IReadOnlyList<Uri>> AllKnownAgentsAsync() => ValueTask.FromResult<IReadOnlyList<Uri>>([]);

        public ValueTask<IAgent> BuildAgentAsync(Uri uri, IWolverineRuntime wolverineRuntime) =>
            ValueTask.FromResult<IAgent>(Agent);

        public ValueTask<IReadOnlyList<Uri>> SupportedAgentsAsync() => ValueTask.FromResult<IReadOnlyList<Uri>>([]);

        public ValueTask EvaluateAssignmentsAsync(AssignmentGrid assignments) => ValueTask.CompletedTask;
    }

    public class GatedAgent : IAgent
    {
        private TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public GatedAgent(Uri uri) => Uri = uri;

        public Uri Uri { get; }
        public AgentStatus Status { get; private set; } = AgentStatus.Stopped;

        public Task Entered => _entered.Task;

        public void Reset(bool gated)
        {
            Status = AgentStatus.Stopped;
            _entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!gated) _gate.TrySetResult();
        }

        public void Release() => _gate.TrySetResult();

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            _entered.TrySetResult();
            await _gate.Task.WaitAsync(cancellationToken);
            Status = AgentStatus.Running;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            Status = AgentStatus.Stopped;
            return Task.CompletedTask;
        }
    }
}
