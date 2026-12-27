using Bobcat;
using Bobcat.Xunit;
using static CoreTests.Runtime.Agents.VersionPause.VersionPauseCluster;

namespace CoreTests.Runtime.Agents.VersionPause;

/// <summary>
///     An operator pauses one version of a projection, and it stops in every tenant database at once -- including a
///     tenant database added while it is paused -- with one restriction rather than one per database. Resuming it
///     brings every database back. In a cluster that still runs nodes from before 7.5 the pause also writes an exact
///     pause per agent, so an older leader honours it. The vocabulary is <see cref="VersionPauseCluster" />.
/// </summary>
[BobcatFeature("Pausing a projection version everywhere")]
public class pausing_a_projection_version_everywhere
{
    private readonly VersionPauseCluster the = new();

    [BobcatSpec]
    public async Task pausing_a_version_stops_it_in_every_tenant_database()
    {
        the.Nodes("1 (7.5), 2 (7.5)");
        the.VersionsRunInDatabases("1, 2", "tenant_a, tenant_b, tenant_c");
        await the.TheLeaderEvaluates();
        the.EveryAgentOfTheVersionRunsOnce(2);

        await the.AnOperatorPausesTheVersion(2, 2);
        await the.TheLeaderEvaluates();

        the.NoAgentOfTheVersionRuns(2);

        // Version 1 of the same projection is a different version, and keeps running
        the.EveryAgentOfTheVersionRunsOnce(1);

        // Every node understands the pattern, so nothing else was written
        the.StorageHoldsCompatibilityRows(0);
    }

    [BobcatSpec]
    public async Task a_tenant_database_added_while_the_version_is_paused_stays_paused()
    {
        the.Nodes("1 (7.5), 2 (7.5)");
        the.VersionsRunInDatabases("1, 2", "tenant_a, tenant_b");
        await the.TheLeaderEvaluates();

        await the.AnOperatorPausesTheVersion(2, 1);
        await the.TheLeaderEvaluates();

        the.ATenantDatabaseIsAdded("tenant_c");
        await the.TheLeaderEvaluates();

        the.AgentRunsNowhere(AgentIn("tenant_c", 2).ToString());
        the.NoAgentOfTheVersionRuns(2);

        // The new database's version 1 agent is not covered by the pause
        the.AgentRunsOnOneNode(AgentIn("tenant_c", 1).ToString());
    }

    [BobcatSpec]
    public async Task resuming_the_version_starts_it_in_every_tenant_database_again()
    {
        the.Nodes("1 (7.5), 2 (7.5)");
        the.VersionsRunInDatabases("2", "tenant_a, tenant_b");
        await the.AnOperatorPausesTheVersion(2, 1);
        await the.TheLeaderEvaluates();

        the.ATenantDatabaseIsAdded("tenant_c");
        await the.TheLeaderEvaluates();
        the.NoAgentOfTheVersionRuns(2);

        await the.AnOperatorResumesTheVersion(2, 2);
        await the.TheLeaderEvaluates();

        the.EveryAgentOfTheVersionRunsOnce(2);
        the.StorageHoldsNoPattern();
    }

    /// <summary>
    ///     Resuming the version takes away the version-wide pause, not a pause an operator put on one of its agents on
    ///     their own.
    /// </summary>
    [BobcatSpec]
    public async Task resuming_the_version_leaves_a_pause_of_one_agent_in_force()
    {
        the.Nodes("1 (7.5), 2 (7.4)");
        the.NodeLeads(1);
        the.VersionsRunInDatabases("2", "tenant_a, tenant_b");
        the.AnOperatorPausedOneAgent(AgentIn("tenant_a", 2).ToString());

        await the.AnOperatorPausesTheVersion(2, 1);
        await the.AnOperatorResumesTheVersion(2, 1);
        await the.TheLeaderEvaluates();

        the.AgentRunsNowhere(AgentIn("tenant_a", 2).ToString());
        the.AgentRunsOnOneNode(AgentIn("tenant_b", 2).ToString());
        the.StorageHoldsCompatibilityRows(0);
    }

    /// <summary>
    ///     A rolling upgrade: node 2 still runs 7.4, which reads the version-wide pause as an exact pause of an agent
    ///     that does not exist. Because node 2 is live, the pause also writes an exact pause for each agent of that
    ///     version, and node 2 honours those when it leads.
    /// </summary>
    [BobcatSpec]
    public async Task an_older_leader_honours_the_pause_through_the_exact_pauses_written_for_it()
    {
        the.Nodes("1 (7.5), 2 (7.4)");
        the.NodeLeads(2);
        the.VersionsRunInDatabases("1, 2", "tenant_a, tenant_b, tenant_c");
        await the.TheLeaderEvaluates();
        the.EveryAgentOfTheVersionRunsOnce(2);

        await the.AnOperatorPausesTheVersion(2, 1);
        the.StorageHoldsCompatibilityRows(3);

        await the.TheLeaderEvaluates();
        the.NoAgentOfTheVersionRuns(2);
        the.EveryAgentOfTheVersionRunsOnce(1);

        // Resuming clears what it wrote, and the older leader starts the version again
        await the.AnOperatorResumesTheVersion(2, 1);
        the.StorageHoldsCompatibilityRows(0);

        await the.TheLeaderEvaluates();
        the.EveryAgentOfTheVersionRunsOnce(2);
    }

    /// <summary>
    ///     The documented limit of the exact pauses: they cover the agents that existed when the pause was applied. A
    ///     tenant database added while a 7.4 node leads runs, because only the pattern covers it, until a 7.5 node
    ///     leads again.
    /// </summary>
    [BobcatSpec]
    public async Task a_tenant_database_added_under_an_older_leader_is_paused_once_a_newer_node_leads()
    {
        the.Nodes("1 (7.5), 2 (7.4)");
        the.NodeLeads(2);
        the.VersionsRunInDatabases("2", "tenant_a, tenant_b");
        await the.AnOperatorPausesTheVersion(2, 1);
        await the.TheLeaderEvaluates();

        the.ATenantDatabaseIsAdded("tenant_c");
        await the.TheLeaderEvaluates();
        the.AgentRunsOnOneNode(AgentIn("tenant_c", 2).ToString());
        the.AgentRunsNowhere(AgentIn("tenant_a", 2).ToString());

        the.NodeLeaves(2);
        await the.TheLeaderEvaluates();

        the.NoAgentOfTheVersionRuns(2);
    }
}
