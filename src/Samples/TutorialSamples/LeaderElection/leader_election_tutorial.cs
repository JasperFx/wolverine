using JasperFx;
using JasperFx.Core;
using Wolverine;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine.Runtime.Agents;
using Wolverine.Tracking;

namespace TutorialSamples.LeaderElection;

public class leader_election_tutorial
{
    [Fact]
    public async Task the_agents_are_started_on_the_only_node()
    {
        // TutorialHost runs every host in Solo mode, so this node starts every agent itself
        await using var host = await TutorialHost.StartWithMartenAsync("tutorial_leader_election",
            ["TutorialSamples.LeaderElection"], wolverine: LeaderElectionConfiguration.Configure);

        var expected = new[]
        {
            "nightly-cleanup://", "folder-watcher://invoices", "folder-watcher://orders", "folder-watcher://returns"
        };

        var stopAt = DateTimeOffset.UtcNow.AddSeconds(30);
        string[] running = [];
        while (DateTimeOffset.UtcNow < stopAt)
        {
            running = host.RunningAgents().Select(x => x.ToString().TrimEnd('/')).ToArray();
            if (expected.All(x => running.Contains(x.TrimEnd('/')))) break;
            await Task.Delay(250.Milliseconds(), TestContext.Current.CancellationToken);
        }

        foreach (var uri in expected) running.ShouldContain(uri.TrimEnd('/'));

        // And the singular agent really was started
        host.Services.GetServices<IAgentFamily>().OfType<NightlyCleanupAgent>().Single()
            .Status.ShouldBe(AgentStatus.Running);
    }
}
