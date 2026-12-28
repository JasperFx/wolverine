using ActorTests.Backends;
using Bobcat;
using Bobcat.Xunit;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Oracle.ManagedDataAccess.Client;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Oracle;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace ActorTests.Specs;

// GH-7056 (7.5). The Oracle part of "The database queue fence of a Balanced actor cluster": with UseShardedOracleQueues
// an actor slot can be on an Oracle queue, and in Balanced mode it is fenced by default. The Oracle fence holds a
// DBMS_LOCK lock, which needs EXECUTE on SYS.DBMS_LOCK, so a node whose database user lacks the grant is refused at
// startup instead of starting with slots that never read their queues. The container's own user has the grant
// (docker/oracle/init-wolverine-permissions.sql); the refusal runs as a user of this feature's own without it
[Trait(ActorBackends.Trait, ActorBackends.Oracle)] // CIActors starts no Oracle; CIActorsOracle runs this class
[BobcatFeature("The database queue fence of a Balanced actor cluster on Oracle queues")]
public class the_fence_of_a_balanced_cluster_on_oracle_queues : IAsyncDisposable
{
    private static readonly OracleQueueActors Backend = new();
    private static readonly string Schema = Backend.SchemaFor("actor_specs_fence_ora");

    // In Oracle a schema is a user: this one is the application's user and its message store schema, without the grant
    private const string UserWithoutTheGrant = "WOLV_ACTORS_NO_DBMS_LOCK";

    // A throwaway user of this feature's own, so its password is made up on the spot
    private readonly string _password = "W" + Guid.NewGuid().ToString("N")[..20];

    private IHost? _host;
    private Exception? _refusal;

    public async ValueTask DisposeAsync()
    {
        if (_host == null) return;
        _host.GetRuntime().Agents.DisableHealthChecks();
        await _host.StopAsync();
        _host.Dispose();
    }

    [BobcatSpec(Rule = "In Balanced mode the owner of an actor slot on an Oracle queue holds the slot's DBMS_LOCK lock, unless the application turns the fence off")]
    public async Task a_balanced_node_fences_its_oracle_queue_slots_by_default()
    {
        await WhenANodeStarts("left unset");

        await ThenEverySlotIsOwnedWithItsFence(ListenerFenceStatus.Held);
    }

    [BobcatSpec(Rule = "A Balanced node whose Oracle user may not execute DBMS_LOCK is refused at startup while its actor slots are fenced")]
    public async Task a_balanced_node_without_the_grant_is_refused_at_startup()
    {
        await WhenANodeWithoutTheGrantStarts("left unset");

        ThenTheNodeWasRefusedNaming("GRANT EXECUTE ON SYS.DBMS_LOCK TO " + UserWithoutTheGrant,
            "FenceExclusiveDatabaseQueueListeners = false", "FENCEORA1");
    }

    [BobcatSpec(Rule = "A Balanced node whose Oracle user may not execute DBMS_LOCK is refused at startup while its actor slots are fenced")]
    public async Task a_balanced_node_without_the_grant_starts_with_the_fence_turned_off()
    {
        await WhenANodeWithoutTheGrantStarts("turned off");

        ThenTheNodeStarted();
        await ThenEverySlotIsOwnedWithItsFence(ListenerFenceStatus.NotFenced);
    }

    [When("a Balanced node starts with actor slots on Oracle queues, and the fence {fence}")]
    public async Task WhenANodeStarts(string fence)
    {
        // A node an earlier run left in the node table would hold up the leader
        await Backend.DropSchemasAsync(Schema);

        _host = await startAsync(fence, opts => Backend.PersistMessages(opts, Schema));
    }

    [When("a Balanced node whose database user lacks EXECUTE on SYS.DBMS_LOCK starts with actor slots on Oracle queues, and the fence {fence}")]
    public async Task WhenANodeWithoutTheGrantStarts(string fence)
    {
        await createTheUserWithoutTheGrantAsync();

        var connectionString = new OracleConnectionStringBuilder(Servers.OracleConnectionString)
        {
            UserID = UserWithoutTheGrant,
            Password = _password
        }.ConnectionString;

        try
        {
            // The queue tables in the user's own schema too: this user may not create another
            _host = await startAsync(fence, opts => opts.PersistMessagesWithOracle(connectionString, UserWithoutTheGrant)
                .EnableMessageTransport(t => t.TransportSchemaName(UserWithoutTheGrant).AutoProvision().AutoPurgeOnStartup()));
        }
        catch (Exception e)
        {
            _refusal = e;
        }
    }

    private static async Task<IHost> startAsync(string fence, Action<WolverineOptions> persistence)
    {
        var host = Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "ActorSpecsFenceOracle";
                opts.Durability.Mode = DurabilityMode.Balanced;

                // A one-node cluster settles in seconds
                opts.Durability.HealthCheckPollingTime = 1.Seconds();
                opts.Durability.NodeReassignmentPollingTime = 1.Seconds();
                opts.Durability.CheckAssignmentPeriod = 1.Seconds();

                if (fence == "turned off") opts.Durability.FenceExclusiveDatabaseQueueListeners = false;

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gauge));
                persistence(opts);
                opts.AddSagaType(typeof(Gauge));
                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => t.UseShardedOracleQueues("fenceora", 2));
                    actors.ReminderPollingTime = 1.Hours();
                });
                opts.Services.AddResourceSetupOnStartup();
            }).Build();

        try
        {
            await host.StartAsync();
            return host;
        }
        catch (Exception)
        {
            // A node whose start failed still runs its durability agent and connection pool until it is stopped
            try
            {
                await host.StopAsync();
            }
            catch (Exception)
            {
                // Already broken
            }

            host.Dispose();
            throw;
        }
    }

    // Kept from run to run rather than dropped: a user with a session still open cannot be dropped. Its password is set
    // afresh each time, and the grants are idempotent. The test's own user may create users and pass on these system
    // privileges, but holds EXECUTE on DBMS_LOCK without the grant option, so it cannot give that one away
    private async Task createTheUserWithoutTheGrantAsync()
    {
        await executeAsync(@"
DECLARE
  v_count NUMBER;
BEGIN
  SELECT COUNT(*) INTO v_count FROM all_users WHERE username = '" + UserWithoutTheGrant + @"';
  IF v_count = 0 THEN
    EXECUTE IMMEDIATE 'CREATE USER " + UserWithoutTheGrant + @" IDENTIFIED BY """ + _password + @"""';
  ELSE
    EXECUTE IMMEDIATE 'ALTER USER " + UserWithoutTheGrant + @" IDENTIFIED BY """ + _password + @"""';
  END IF;
END;");

        await executeAsync(
            $"GRANT CREATE SESSION, CREATE TABLE, CREATE SEQUENCE, CREATE PROCEDURE, CREATE VIEW, UNLIMITED TABLESPACE TO {UserWithoutTheGrant}");
    }

    private static async Task executeAsync(string sql)
    {
        await using var conn = new OracleConnection(Servers.OracleConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    [Then("this node owns both slots, and the database fence of each slot's listener is {status}")]
    public async Task ThenEverySlotIsOwnedWithItsFence(ListenerFenceStatus status)
    {
        var runtime = _host!.GetRuntime();
        var slots = runtime.ActorRuntime()!.AllSlots().ToArray();

        // In Balanced mode the leader gives the node its slots a few seconds after it starts
        await SpecAssert.EventuallyAsync("slots owned", () => slots.Count(x => x.IsOwned), 2, timeout: 60.Seconds());

        foreach (var slot in slots)
        {
            await SpecAssert.EventuallyAsync($"fence of {slot.External.Uri}",
                () => runtime.Endpoints.FindListeningAgent(slot.External.Uri)?.FenceStatus.ToString() ?? "(no listener)",
                status.ToString(), timeout: 30.Seconds());
        }
    }

    [Then("the node was refused at startup, with a message naming {grant}, {optOut} and the slot queue {queue}")]
    public void ThenTheNodeWasRefusedNaming(string grant, string optOut, string queue)
    {
        SpecAssert.Fact(_refusal != null, "the node was refused at startup");
        var message = _refusal!.ToString();
        SpecAssert.Fact(message.Contains(grant), $"the refusal names {grant}");
        SpecAssert.Fact(message.Contains(optOut), $"the refusal names {optOut}");
        SpecAssert.Fact(message.Contains(queue), $"the refusal names {queue}");
    }

    [Then("the node started")]
    public void ThenTheNodeStarted() =>
        SpecAssert.Fact(_refusal == null && _host != null, $"the node started{(_refusal == null ? "" : ": " + _refusal.Message)}");
}
