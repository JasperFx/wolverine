using ActorTests.Backends;
using ActorTests.Specs.TwoNodes;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Runtime.Agents;
using Wolverine.Tracking;
using Wolverine.Util;

namespace ActorTests;

// A node finds the type of a message from another node by its name among the registered message types. One it does not
// know is not handled, so the asking node waits for its answer until it gives up
public class actor_messages_between_nodes_are_known(TwoNodeSpecHost cluster) : IClassFixture<TwoNodeSpecHost>
{
    [Fact]
    public async Task another_node_answers_for_its_deepest_mailboxes()
    {
        var answers = await cluster.One.GetRuntime().ActorRuntime()!.AskEveryPeerAsync<DeepestActorMailboxes>(
            new QueryDeepestActorMailboxes(5), "report its deepest actor mailboxes", TestContext.Current.CancellationToken);

        answers.ShouldHaveSingleItem().Answer.ShouldNotBeNull();
    }

    [Fact]
    public async Task every_message_one_node_asks_another_with_is_registered()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery();
                new PostgresqlActors().PersistMessages(opts, "actors_known_messages");
                opts.UseActors(_ => { });
            }).StartAsync(TestContext.Current.CancellationToken);

        var handlers = host.GetRuntime().Options.HandlerGraph;
        var agentCommands = typeof(ActorOptions).Assembly.GetTypes()
            .Where(x => x is { IsAbstract: false, IsInterface: false } && x.CanBeCastTo<IAgentCommand>()).ToArray();
        agentCommands.ShouldContain(typeof(QueryActorProgress));

        agentCommands.Where(x => !handlers.TryFindMessageType(x.ToMessageTypeName(), out _)).Select(x => x.Name).ShouldBeEmpty();
    }
}
