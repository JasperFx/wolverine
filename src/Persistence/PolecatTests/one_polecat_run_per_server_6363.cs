using Microsoft.Data.SqlClient;
using Shouldly;

namespace PolecatTests;

/// <summary>
///     GH-6363: a second PolecatTests run on the same SQL Server waits for the first, because the two would work the
///     same schemas. See <see cref="OneRunPerServer" />.
/// </summary>
public class one_polecat_run_per_server_6363
{
    // Taking the fixture makes sure the run holds the lock before this test asks about it
    public one_polecat_run_per_server_6363(OneRunPerServer guard)
    {
    }

    [Fact]
    public async Task another_session_cannot_take_the_run_lock_while_this_run_holds_it()
    {
        // Another run starts the same way: a session of its own on master, asking for the same lock
        await using var otherRun = new SqlConnection(OneRunPerServer.MasterConnectionString());
        await otherRun.OpenAsync(TestContext.Current.CancellationToken);

        await using var command = otherRun.CreateCommand();
        command.CommandText = "SELECT APPLOCK_TEST('public', @resource, 'Exclusive', 'Session')";
        command.Parameters.AddWithValue("@resource", OneRunPerServer.Resource);

        // 0: not grantable, because this run holds it
        var grantable = (int)(await command.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
        grantable.ShouldBe(0);
    }
}
