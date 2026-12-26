using JasperFx;
using JasperFx.CommandLine;
using JasperFx.Core;
using JasperFx.Events;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;
using Wolverine.Persistence.Durability;

namespace Wolverine.Runtime.Agents;

public enum AgentsCommandAction
{
    list,
    pause,
    resume
}

public class AgentsInput : NetCoreInput
{
    [Description("Choose the action: list the agent restrictions, or pause or resume a projection version or an agent")]
    public AgentsCommandAction Action { get; set; } = AgentsCommandAction.list;

    [Description("For pause and resume: a projection or subscription name, to pause or resume one version of it everywhere, or the full URI of one agent")]
    public string Target { get; set; } = string.Empty;

    [FlagAlias("version", 'v')]
    [Description("For a projection: the version to pause or resume. Default is 1.")]
    public uint VersionFlag { get; set; } = 1;

    [FlagAlias("shard-key", 'k')]
    [Description("For a projection: the shard key. Default is All.")]
    public string ShardKeyFlag { get; set; } = "All";

    [FlagAlias("store", 's')]
    [Description("For a projection: the event store, by name or as name:type. Needed only when the application has more than one.")]
    public string StoreFlag { get; set; } = string.Empty;
}

/// <summary>
///     <c>agents</c>: list the cluster's agent restrictions, and pause or resume one version of a projection everywhere
///     (or one agent by its URI). It writes the restriction to the node storage the cluster shares; the leader acts on
///     it at its next assignment evaluation. The application itself is not started.
/// </summary>
[Description("List agent restrictions, or pause and resume a projection version everywhere")]
public class AgentsCommand : JasperFxAsyncCommand<AgentsInput>
{
    public AgentsCommand()
    {
        Usage("List the agent restrictions").Arguments(x => x.Action);
        Usage("Pause or resume a projection version everywhere, or one agent by its URI")
            .Arguments(x => x.Action, x => x.Target);
    }

    public override async Task<bool> Execute(AgentsInput input)
    {
        using var host = input.BuildHost();

        var options = host.Services.GetRequiredService<WolverineOptions>();
        var persistence = host.Services.GetRequiredService<IMessageStore>().Nodes;

        if (input.Action == AgentsCommandAction.list)
        {
            await listAsync(persistence);
            return true;
        }

        if (input.Target.IsEmpty())
        {
            AnsiConsole.MarkupLine("[red]Name the projection, or the agent URI, to pause or resume[/]");
            return false;
        }

        var uri = ResolveTarget(input, host.Services);
        if (uri == null) return false;

        var incoming = new AgentRestrictions([]);
        if (input.Action == AgentsCommandAction.pause)
        {
            incoming.PauseAgent(uri);
        }
        else
        {
            incoming.Current = [new AgentRestriction(Guid.NewGuid(), uri, AgentRestrictionType.None, 0)];
        }

        var write = await AgentRestrictionPatternCompatibility.MergeAndPersistAsync(persistence, incoming, r => r, [],
            options.Durability.Clock.GetUtcNow().Subtract(options.Durability.StaleNodeTimeout), CancellationToken.None);

        var verb = input.Action == AgentsCommandAction.pause ? "Paused" : "Resumed";
        AnsiConsole.MarkupLine($"[green]{verb} {Markup.Escape(uri.ToString())}[/]");

        var compatibility = write.Compatibility;
        if (compatibility.CompatibilityRowsAdded > 0)
        {
            AnsiConsole.MarkupLine(
                $"Node(s) {string.Join(", ", compatibility.NodesWithoutPatternSupport)} run a Wolverine that predates version-wide pauses, so {compatibility.CompatibilityRowsAdded} exact pause(s) were also written for the agents it covers now.");
        }

        if (compatibility.CompatibilityRowsRemoved > 0)
        {
            AnsiConsole.MarkupLine($"Removed the {compatibility.CompatibilityRowsRemoved} exact pause(s) it had written for older nodes.");
        }

        AnsiConsole.MarkupLine("The cluster's leader applies the change at its next assignment evaluation.");
        return true;
    }

    internal static Uri? ResolveTarget(AgentsInput input, IServiceProvider services)
    {
        if (input.Target.Contains("://") && Uri.TryCreate(input.Target, UriKind.Absolute, out var agentUri))
        {
            return agentUri;
        }

        var stores = services.GetServices<IEventStore>().ToArray();
        var candidates = input.StoreFlag.IsEmpty()
            ? stores
            : stores.Where(x => x.Identity.ToString().EqualsIgnoreCase(input.StoreFlag) ||
                                x.Identity.Name.EqualsIgnoreCase(input.StoreFlag)).ToArray();

        if (candidates.Length == 1)
        {
            return EventSubscriptionAgentFamily.VersionPatternUriFor(candidates[0].Identity, input.Target,
                input.ShardKeyFlag, input.VersionFlag);
        }

        var known = stores.Select(x => x.Identity.ToString()).Join(", ");
        AnsiConsole.MarkupLine(candidates.Length == 0
            ? $"[red]No event store matches '{Markup.Escape(input.StoreFlag)}'. Known stores: {Markup.Escape(known.IsEmpty() ? "none" : known)}[/]"
            : $"[red]This application has more than one event store; choose one with --store. Known stores: {Markup.Escape(known)}[/]");

        return null;
    }

    private static async Task listAsync(INodeAgentPersistence persistence)
    {
        var (nodes, restrictions) = await persistence.LoadNodeAgentStateAsync(CancellationToken.None);
        var known = nodes.SelectMany(x => x.Capabilities.Concat(x.ActiveAgents))
            .Where(x => !NodeAgentController.IsNodeMarker(x))
            .Distinct()
            .ToArray();

        var current = restrictions.Current.Where(x => x.Type != AgentRestrictionType.None).ToArray();
        if (current.Length == 0)
        {
            AnsiConsole.MarkupLine("No agent restrictions.");
        }
        else
        {
            var table = new Table();
            table.AddColumns("Restriction", "Agent or pattern", "Node", "Covers");

            foreach (var restriction in current.OrderBy(x => x.AgentUri.ToString()))
            {
                var isPattern = restrictions.IsPattern(restriction.AgentUri);
                var covers = isPattern
                    ? $"{known.Count(x => restrictions.Covers(restriction.AgentUri, x))} known agent(s)"
                    : "";

                table.AddRow(restriction.Type.ToString(), Markup.Escape(restriction.AgentUri.ToString()),
                    restriction.Type == AgentRestrictionType.Pinned ? restriction.NodeNumber.ToString() : "",
                    covers);
            }

            AnsiConsole.Write(table);
        }

        var older = nodes.Where(x => !NodeAgentController.SupportsPatternRestrictions(x))
            .Select(x => x.AssignedNodeNumber).OrderBy(x => x).ToArray();
        if (older.Length > 0)
        {
            AnsiConsole.MarkupLine(
                $"Node(s) {string.Join(", ", older)} predate version-wide pauses; a pause written now also writes exact pauses for them.");
        }
    }
}
