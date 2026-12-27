using Shouldly;
using Wolverine.Runtime.Agents;
using Xunit;

namespace CoreTests.Runtime.Agents;

/// <summary>
/// marten#6420. A release that keeps the prior version of a projection (<c>KeepPriorVersion</c>) runs both: the prior
/// version is what readers are served from, the new one only builds. The release is rolled out node by node on the
/// ordinary cluster, without warm-up nodes, so for most of the rollout only some nodes know the new version. Every
/// node that knows it says so with a marker next to its capabilities.
/// </summary>
public class building_a_version_next_to_the_served_one_6420
{
    private const string Scheme = "event-subscriptions";

    // Uneven on purpose: databases carry very different numbers of tenants
    private static readonly (string Db, int Tenants)[] Databases = Enumerable.Range(1, 24)
        .Select(i => ($"db{i:D3}", 1 + i * 7 % 11))
        .ToArray();

    private static readonly Uri BuildsClaims53 = new("wolverine://projection-building/marten/main/claims/all/v53");

    private static Uri[] agents(string shard) => Databases
        .SelectMany(d => Enumerable.Range(1, d.Tenants)
            .Select(t => new Uri($"{Scheme}://marten/main/{d.Db}/{shard}/{d.Db}-t{t}")))
        .ToArray();

    private static readonly Uri[] Served = agents("claims/all/v52");
    private static readonly Uri[] Building = agents("claims/all/v53");
    private static readonly Uri[] Shared = agents("invoices/all").Concat(agents("timeline/all")).ToArray();

    private static readonly Uri[] OldRelease = [..Served, ..Shared];
    private static readonly Uri[] NewRelease = [..Served, ..Shared, ..Building, BuildsClaims53];

    private static readonly int FairShare = (int)Math.Ceiling(Building.Length / 3.0);
    private static readonly int LargestDatabase = Databases.Max(x => x.Tenants);

    /// <summary>A cluster as the leader sees it: which nodes live, what they declare and what they run.</summary>
    private class Cluster(bool affinity)
    {
        private readonly SortedDictionary<int, Uri[]> _nodes = new();
        private readonly Dictionary<Uri, int> _running = new();

        public IReadOnlyDictionary<Uri, int> Running => _running;
        public Dictionary<Uri, int> Moves { get; } = new();
        public Action<AssignmentGrid>? BeforeDistribution { get; set; }

        public Cluster Start(int node, Uri[] declares)
        {
            _nodes[node] = declares;
            return this;
        }

        public Cluster Stop(int node)
        {
            _nodes.Remove(node);
            return this;
        }

        public AssignmentGrid Evaluate()
        {
            var grid = new AssignmentGrid();
            foreach (var (number, declares) in _nodes)
            {
                var node = grid.WithNode(number, Guid.NewGuid()).HasCapabilities(declares);
                node.IsLeader = number == _nodes.Keys.First();
                node.Running(_running.Where(x => x.Value == number).Select(x => x.Key).ToArray());
            }

            grid.WithAgents(_nodes.Values.SelectMany(x => x).Where(x => x.Scheme == Scheme).Distinct().ToArray());
            BeforeDistribution?.Invoke(grid);

            if (affinity)
            {
                grid.DistributeByGroupAffinity(Scheme, EventSubscriptionAgentFamily.DatabaseKeyOf);
            }
            else
            {
                grid.DistributeEvenlyWithBlueGreenSemantics(Scheme);
            }

            var before = _running.ToArray();
            _running.Clear();
            foreach (var agent in grid.AllAgents.Where(x => x.AssignedNode != null))
            {
                _running[agent.Uri] = agent.AssignedNode!.AssignedId;
            }

            foreach (var (uri, node) in before)
            {
                if (!_running.TryGetValue(uri, out var now) || now != node)
                {
                    Moves[uri] = Moves.GetValueOrDefault(uri) + 1;
                }
            }

            return grid;
        }

        public AssignmentGrid Settle()
        {
            for (var i = 0; i < 10; i++)
            {
                var before = _running.ToDictionary();
                var grid = Evaluate();
                if (before.Count == _running.Count && before.All(x => _running.GetValueOrDefault(x.Key) == x.Value))
                {
                    return grid;
                }
            }

            throw new ShouldAssertException("The cluster still moves agents after 10 evaluations");
        }

        public int CountOn(int node, Uri[] agents) => agents.Count(x => _running.GetValueOrDefault(x) == node);
    }

    private static Cluster theOldRelease(bool affinity)
    {
        var cluster = new Cluster(affinity).Start(1, OldRelease).Start(2, OldRelease).Start(3, OldRelease);
        cluster.Settle();
        return cluster;
    }

    // One new node comes up before each old one goes
    private static void rollOut(Cluster cluster, Action<string> afterStep)
    {
        for (var i = 1; i <= 3; i++)
        {
            cluster.Start(3 + i, NewRelease).Settle();
            afterStep($"node {3 + i} came up");

            cluster.Stop(i).Settle();
            afterStep($"node {i} stopped");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void the_first_new_node_builds_its_share_and_not_the_whole_version(bool affinity)
    {
        var cluster = theOldRelease(affinity);
        var grid = cluster.Start(4, NewRelease).Settle();

        // A database is not split, so the share can be passed by at most one database
        cluster.CountOn(4, Building).ShouldBeInRange(1, FairShare + LargestDatabase);

        Building.Count(x => grid.AgentFor(x).AssignedNode == null).ShouldBeGreaterThan(0);
        Building.Select(grid.AgentFor).Where(x => x.AssignedNode == null)
            .ShouldAllBe(x => x.UnplacedReason.ToString() == "AwaitingRollout");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void no_node_ever_builds_more_than_its_share_and_everything_builds_in_the_end(bool affinity)
    {
        var cluster = theOldRelease(affinity);

        rollOut(cluster, step =>
        {
            foreach (var node in new[] { 4, 5, 6 })
            {
                cluster.CountOn(node, Building).ShouldBeLessThanOrEqualTo(FairShare + LargestDatabase, step);
            }
        });

        Building.ShouldAllBe(x => cluster.Running.ContainsKey(x));
        Served.ShouldAllBe(x => cluster.Running.ContainsKey(x));
    }

    [Fact]
    public void the_served_version_always_runs_and_moves_once()
    {
        var cluster = theOldRelease(false);

        rollOut(cluster, step => OldRelease.ShouldAllBe(x => cluster.Running.ContainsKey(x), step));

        OldRelease.ShouldAllBe(x => cluster.Moves.GetValueOrDefault(x) == 1, movesOf(cluster));
    }

    // Databases of unequal size can't be divided exactly, so when the last old node is gone and both versions of a
    // database come together a few databases move once more
    [Fact]
    public void the_served_version_of_a_database_always_runs_and_hardly_ever_moves_twice()
    {
        var cluster = theOldRelease(true);

        rollOut(cluster, step => OldRelease.ShouldAllBe(x => cluster.Running.ContainsKey(x), step));

        OldRelease.ShouldAllBe(x => cluster.Moves.GetValueOrDefault(x) <= 2, movesOf(cluster));
        OldRelease.Count(x => cluster.Moves.GetValueOrDefault(x) == 2)
            .ShouldBeLessThan(OldRelease.Length / 5, movesOf(cluster));
    }

    // The other way around: the release is taken back while it still builds, so the nodes that know the new version go
    [Fact]
    public void the_served_version_moves_once_when_the_release_is_rolled_back()
    {
        var cluster = new Cluster(false).Start(1, NewRelease).Start(2, NewRelease).Start(3, NewRelease);
        cluster.Settle();

        for (var i = 1; i <= 3; i++)
        {
            cluster.Start(3 + i, OldRelease).Settle();
            cluster.Stop(i).Settle();

            OldRelease.ShouldAllBe(x => cluster.Running.ContainsKey(x));
            for (var node = i + 1; node <= 3; node++)
            {
                cluster.CountOn(node, Building).ShouldBeLessThanOrEqualTo(FairShare);
            }
        }

        OldRelease.ShouldAllBe(x => cluster.Moves.GetValueOrDefault(x) == 1, movesOf(cluster));
    }

    // A node number is all that tells which release is on its way in, and a node of the old release that restarts halfway
    // gets the highest one. That is the same as the first node of a release that is put back. When every new node comes
    // up before an old one goes, the highest number is that of the new release again by the time something has to move
    [Fact]
    public void an_old_node_that_restarts_halfway_costs_one_move_for_what_it_served()
    {
        var cluster = theOldRelease(false);
        cluster.Start(4, NewRelease).Settle();
        cluster.Stop(1).Settle();

        cluster.Stop(2).Settle();
        cluster.Start(5, OldRelease).Settle();

        cluster.Start(6, NewRelease).Settle();
        cluster.Stop(3).Settle();
        cluster.Start(7, NewRelease).Settle();
        cluster.Stop(5).Settle();

        OldRelease.ShouldAllBe(x => cluster.Running.ContainsKey(x) && cluster.Moves.GetValueOrDefault(x) <= 2, movesOf(cluster));
        Building.ShouldAllBe(x => cluster.Running.ContainsKey(x));
        foreach (var node in new[] { 4, 6, 7 }) cluster.CountOn(node, Building).ShouldBeLessThanOrEqualTo(FairShare);
    }

    // When an old node goes first, what it served can go to the old node that restarted, and moves again when that one is
    // replaced. That is all it costs: what is served keeps running, and no node builds more than its share
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void what_is_served_keeps_running_when_an_old_node_restarted_and_the_next_one_goes(bool affinity)
    {
        var cluster = theOldRelease(affinity);
        cluster.Stop(1).Settle();
        cluster.Start(4, NewRelease).Settle();

        cluster.Stop(2).Settle();
        cluster.Start(5, OldRelease).Settle();
        var before = cluster.CountOn(5, OldRelease);

        cluster.Stop(3).Settle();
        cluster.CountOn(5, OldRelease).ShouldBeGreaterThan(before);
        OldRelease.ShouldAllBe(x => cluster.Running.ContainsKey(x));
        cluster.CountOn(4, Building).ShouldBeLessThanOrEqualTo((int)Math.Ceiling(Building.Length / 2.0) + LargestDatabase);
        cluster.CountOn(5, Building).ShouldBe(0);

        cluster.Start(6, NewRelease).Settle();
        cluster.Stop(5).Settle();
        cluster.Start(7, NewRelease).Settle();
        OldRelease.ShouldAllBe(x => cluster.Running.ContainsKey(x));
        Building.ShouldAllBe(x => cluster.Running.ContainsKey(x));
    }

    private static string movesOf(Cluster cluster) => string.Join(", ", OldRelease
        .GroupBy(x => cluster.Moves.GetValueOrDefault(x)).OrderBy(x => x.Key)
        .Select(x => $"{x.Count()} served agents moved {x.Key}x"));

    [Fact]
    public void both_versions_of_a_database_end_up_on_one_node()
    {
        var cluster = theOldRelease(true);
        rollOut(cluster, _ => { });

        foreach (var database in cluster.Running.GroupBy(x => EventSubscriptionAgentFamily.DatabaseKeyOf(x.Key)))
        {
            database.Select(x => x.Value).Distinct().Count().ShouldBe(1, database.Key);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void a_new_node_that_disappears_does_not_move_the_served_version_twice(bool affinity)
    {
        var cluster = theOldRelease(affinity);
        cluster.Start(4, NewRelease).Start(5, NewRelease).Settle();
        cluster.Moves.Clear();

        cluster.Stop(5).Settle();

        OldRelease.ShouldAllBe(x => cluster.Running.ContainsKey(x) && cluster.Moves.GetValueOrDefault(x) <= 1);
        cluster.CountOn(4, Building).ShouldBeLessThanOrEqualTo(
            (int)Math.Ceiling(Building.Length / 4.0) + LargestDatabase + cluster.CountOn(4, []));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void an_overloaded_node_gives_up_a_build_before_what_is_served(bool affinity)
    {
        var cluster = new Cluster(affinity).Start(1, NewRelease).Start(2, NewRelease).Start(3, NewRelease);
        cluster.Start(4, OldRelease).Settle();
        cluster.Moves.Clear();

        cluster.BeforeDistribution = grid =>
        {
            var overloaded = grid.NodeFor(1)!;
            overloaded.IsOverloaded = true;
            overloaded.IsAcceptingAgents = false;
        };
        cluster.CountOn(1, Building).ShouldBeGreaterThan(0);
        cluster.Evaluate();

        OldRelease.ShouldAllBe(x => cluster.Moves.GetValueOrDefault(x) == 0);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void a_build_waits_for_a_node_with_headroom_but_the_served_version_does_not(bool affinity)
    {
        var cluster = new Cluster(affinity).Start(1, OldRelease).Start(4, NewRelease).Start(5, NewRelease);
        cluster.BeforeDistribution = grid =>
        {
            foreach (var node in grid.Nodes) node.IsAcceptingAgents = false;
        };

        var grid = cluster.Evaluate();

        OldRelease.ShouldAllBe(x => cluster.Running.ContainsKey(x));
        Building.ShouldAllBe(x => grid.AgentFor(x).UnplacedReason == UnplacedReason.AwaitingCapacity);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void without_the_marker_every_agent_is_placed_as_before(bool affinity)
    {
        var cluster = theOldRelease(affinity);
        cluster.Start(4, NewRelease.Where(x => x != BuildsClaims53).ToArray()).Settle();

        cluster.CountOn(4, Building).ShouldBe(Building.Length);
    }
}
