using IntegrationTests;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Shouldly;
using Weasel.Core;
using Weasel.Postgresql;
using Wolverine;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Runtime.Agents;

namespace PostgresqlTests.Agents;

/// <summary>
///     marten#6420. Every node reads all nodes on every heartbeat. What they can run is one URI for each projection of
///     each tenant, and it hardly ever changes, so it is only read when it did.
/// </summary>
[Collection("marten")]
public class unchanged_capabilities_are_not_read_again_6420 : IAsyncLifetime
{
    private readonly PostgresqlMessageStore theStore = new(
        new DatabaseSettings
        {
            ConnectionString = Servers.PostgresConnectionString, SchemaName = "known_capabilities",
            Role = MessageStoreRole.Main
        }, new DurabilitySettings(), NpgsqlDataSource.Create(Servers.PostgresConnectionString),
        NullLogger<PostgresqlMessageStore>.Instance);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static readonly Uri[] OldRelease = [new("event-subscriptions://marten/main/db/claims/all/v52")];

    private static readonly Uri[] NewRelease =
        [new("event-subscriptions://marten/main/db/claims/all/v52"), new("event-subscriptions://marten/main/db/claims/all/v53")];

    private static readonly Uri[] Collided = [new("event-subscriptions://marten/main/db/collided/all/v1")];

    public async ValueTask InitializeAsync()
    {
        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync();
            await conn.DropSchemaAsync("known_capabilities");
        }

        await theStore.Admin.MigrateAsync();
    }

    public ValueTask DisposeAsync() => theStore.DisposeAsync();

    private async Task<WolverineNode> startNodeAsync(params Uri[] capabilities)
    {
        var node = new WolverineNode { NodeId = Guid.NewGuid(), ControlUri = new Uri("tcp://node") };
        node.Capabilities.AddRange(capabilities);
        node.AssignedNodeNumber = await theStore.Nodes.PersistAsync(node, Token);
        return node;
    }

    private async Task<IReadOnlyList<Uri>> capabilitiesOf(WolverineNode node)
        => (await theStore.Nodes.LoadNodeAgentStateAsync(Token)).Nodes.Single(x => x.NodeId == node.NodeId).Capabilities;

    [Fact]
    public async Task they_are_the_same_objects_the_second_time()
    {
        var node = await startNodeAsync(OldRelease);

        var first = await capabilitiesOf(node);
        var second = await capabilitiesOf(node);

        second.ShouldBe(OldRelease);
        second[0].ShouldBeSameAs(first[0]);
    }

    [Fact]
    public async Task nodes_of_one_release_share_them()
    {
        var one = await startNodeAsync(NewRelease);
        var other = await startNodeAsync(NewRelease);

        (await capabilitiesOf(other))[1].ShouldBeSameAs((await capabilitiesOf(one))[1]);
    }

    [Fact]
    public async Task a_change_is_seen_on_the_next_read()
    {
        var node = await startNodeAsync(OldRelease);
        await capabilitiesOf(node);

        node.Capabilities.Clear();
        node.Capabilities.AddRange(NewRelease);
        await theStore.Nodes.ReregisterNodeAsync(node, Token);
        (await capabilitiesOf(node)).ShouldBe(NewRelease);

        node.Capabilities.Clear();
        await theStore.Nodes.ReregisterNodeAsync(node, Token);
        (await capabilitiesOf(node)).ShouldBeEmpty();
    }

    [Fact]
    public async Task what_one_caller_does_with_its_list_is_not_seen_by_the_next()
    {
        var node = await startNodeAsync(OldRelease);
        var state = await theStore.Nodes.LoadNodeAgentStateAsync(Token);
        state.Nodes.Single(x => x.NodeId == node.NodeId).Capabilities.Clear();

        (await capabilitiesOf(node)).ShouldBe(OldRelease);
    }

    [Fact]
    public async Task load_all_nodes_shares_them_too()
    {
        var node = await startNodeAsync(NewRelease);

        var first = (await theStore.Nodes.LoadAllNodesAsync(Token)).Single().Capabilities;
        var second = (await theStore.Nodes.LoadAllNodesAsync(Token)).Single().Capabilities;

        second.ShouldBe(NewRelease);
        second[1].ShouldBeSameAs(first[1]);
        (await capabilitiesOf(node))[1].ShouldBeSameAs(first[1]);
    }

    [Fact]
    public async Task a_known_hash_with_another_length_is_read_again()
    {
        var node = await startNodeAsync(NewRelease);
        await capabilitiesOf(node);

        // As if a list of another length had the same 64-bit hash
        var persistence = (PostgresqlNodePersistence)theStore.Nodes;
        var real = persistence.KnownCapabilities.Keys.Single();
        real.Length.ShouldNotBe(Collided.Length);
        persistence.KnownCapabilities = new Dictionary<PostgresqlNodePersistence.CapabilitiesKey, Uri[]>
        {
            [new PostgresqlNodePersistence.CapabilitiesKey(real.Hash, Collided.Length)] = Collided
        };

        (await capabilitiesOf(node)).ShouldBe(NewRelease);
    }

    [Fact]
    public async Task a_null_column_reads_as_no_capabilities()
    {
        var node = await startNodeAsync(OldRelease);
        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync(Token);
            await conn.CreateCommand(
                    $"update known_capabilities.{DatabaseConstants.NodeTableName} set capabilities = null where id = :id")
                .With("id", node.NodeId)
                .ExecuteNonQueryAsync(Token);
        }

        (await capabilitiesOf(node)).ShouldBeEmpty();

        // and again, now that it is known
        (await capabilitiesOf(node)).ShouldBeEmpty();

        (await theStore.Nodes.LoadAllNodesAsync(Token)).Single().Capabilities.ShouldBeEmpty();
        (await theStore.Nodes.LoadNodeAsync(node.NodeId, Token))!.Capabilities.ShouldBeEmpty();
    }
}
