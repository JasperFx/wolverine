using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Oracle.ManagedDataAccess.Client;
using Shouldly;
using Wolverine;
using Wolverine.Oracle;

namespace OracleTests.Transport;

/// <summary>
/// GH-7056 (7.5). The database queue fence on Oracle holds a <c>DBMS_LOCK</c> lock, which needs
/// <c>EXECUTE</c> on <c>SYS.DBMS_LOCK</c>. A node whose Oracle queue listeners are fenced, but whose database user lacks
/// that grant, fails at startup with a message naming the grant and the opt-out. Before, it started, and the fenced
/// listener never polled, logging the missing grant on every attempt.
///
/// The container's <c>wolverine</c> user has the grant (docker/oracle/init-wolverine-permissions.sql), so these tests
/// run as a user of their own without it. <c>wolverine</c> may create users and pass on the system privileges a
/// message store needs, but holds <c>EXECUTE</c> on <c>DBMS_LOCK</c> without the grant option, so it cannot give that
/// one away.
/// </summary>
[Collection("oracle")]
public class fence_grant_fails_fast_7056 : IAsyncLifetime
{
    // In Oracle a schema is a user: this one is the application's user and its message store schema
    private const string User = "WOLV_NO_DBMS_LOCK";
    private const string QueueName = "fenced7056";

    // A throwaway user of this test's own, so its password is made up on the spot
    private readonly string _password = "W" + Guid.NewGuid().ToString("N")[..20];

    private IHost? _host;

    public async ValueTask InitializeAsync()
    {
        // Kept from run to run rather than dropped: a user with a session still open cannot be dropped, and the test
        // user has no ALTER SYSTEM to end one. Its password is set afresh each time, and the grants are idempotent
        await executeAsync(@"
DECLARE
  v_count NUMBER;
BEGIN
  SELECT COUNT(*) INTO v_count FROM all_users WHERE username = '" + User + @"';
  IF v_count = 0 THEN
    EXECUTE IMMEDIATE 'CREATE USER " + User + @" IDENTIFIED BY """ + _password + @"""';
  ELSE
    EXECUTE IMMEDIATE 'ALTER USER " + User + @" IDENTIFIED BY """ + _password + @"""';
  END IF;
END;");

        await executeAsync(
            $"GRANT CREATE SESSION, CREATE TABLE, CREATE SEQUENCE, CREATE PROCEDURE, CREATE VIEW, UNLIMITED TABLESPACE TO {User}");
    }

    public async ValueTask DisposeAsync()
    {
        if (_host != null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }
    }

    private static async Task executeAsync(string sql)
    {
        await using var conn = new OracleConnection(Servers.OracleConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private string connectionStringWithoutTheGrant()
    {
        return new OracleConnectionStringBuilder(Servers.OracleConnectionString)
        {
            UserID = User,
            Password = _password
        }.ConnectionString;
    }

    private Task<IHost> startAsync(bool? fence)
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                if (fence.HasValue) opts.Durability.FenceExclusiveDatabaseQueueListeners = fence.Value;

                opts.Discovery.DisableConventionalDiscovery();
                // The queue tables in the user's own schema too: this user may not create another
                opts.PersistMessagesWithOracle(connectionStringWithoutTheGrant(), User)
                    .EnableMessageTransport(t => t.TransportSchemaName(User));

                // An exclusive listener, which the fence covers
                opts.ListenToOracleQueue(QueueName).PollingInterval(100.Milliseconds()).ListenWithStrictOrdering();
            }).StartAsync();
    }

    [Fact]
    public async Task a_fenced_oracle_listener_without_execute_on_dbms_lock_fails_at_startup()
    {
        var ex = await Should.ThrowAsync<Exception>(async () => _host = await startAsync(fence: true));

        var message = ex.ToString();
        message.ShouldContain("GRANT EXECUTE ON SYS.DBMS_LOCK TO " + User);
        message.ShouldContain("FenceExclusiveDatabaseQueueListeners = false");
        message.ShouldContain(QueueName.ToUpperInvariant());
    }

    [Fact]
    public async Task with_the_fence_turned_off_the_same_node_starts_without_the_grant()
    {
        _host = await startAsync(fence: false);

        _host.Services.ShouldNotBeNull();
    }

    [Fact]
    public async Task a_node_with_no_fenced_oracle_listener_does_not_need_the_grant()
    {
        // Left unset, only actor slots are fenced by default, and this node has none
        _host = await startAsync(fence: null);

        _host.Services.ShouldNotBeNull();
    }
}
