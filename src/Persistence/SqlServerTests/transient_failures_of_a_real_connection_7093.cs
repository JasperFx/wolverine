using ActorTests;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Data.SqlClient;
using Shouldly;
using Wolverine.SqlServer;
using Xunit;

namespace SqlServerTests;

/// <summary>
///     GH-7093. What SqlClient really throws when the server cannot be reached or goes away, through
///     <see cref="TransientSqlServerFailure" />. The error numbers of these differ from one platform to the next, so the
///     failures are made here rather than built by hand
/// </summary>
public class transient_failures_of_a_real_connection_7093(ITestOutputHelper output) : IAsyncLifetime
{
    private DatabaseProxy _proxy = null!;

    public ValueTask InitializeAsync()
    {
        var address = new SqlConnectionStringBuilder(Servers.SqlServerConnectionString).DataSource.Split(',');
        _proxy = new DatabaseProxy(address[0], address.Length > 1 ? int.Parse(address[1]) : 1433);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => _proxy.DisposeAsync();

    // No pool, which would keep a failure and answer with it again, and no reconnecting behind the test's back
    private SqlConnection connection() => new(new SqlConnectionStringBuilder(Servers.SqlServerConnectionString)
    {
        DataSource = $"127.0.0.1,{_proxy.Port}", ConnectTimeout = 5, Pooling = false, ConnectRetryCount = 0
    }.ConnectionString);

    private async Task<Exception> failureOfAsync(Func<Task> action)
    {
        var failure = await Should.ThrowAsync<Exception>(action);
        for (var e = failure; e != null; e = e.InnerException)
        {
            output.WriteLine(e is SqlException sql
                ? $"SqlException(Number: {sql.Number}, Class: {sql.Class}, IsTransient: {sql.IsTransient}) {sql.Message}"
                : $"{e.GetType().Name} {e.Message}");
        }

        return failure;
    }

    [Fact]
    public async Task a_refused_connection_matches()
    {
        _proxy.Refuse();

        await using var conn = connection();
        var failure = await failureOfAsync(() => conn.OpenAsync(TestContext.Current.CancellationToken));

        TransientSqlServerFailure.Is(failure).ShouldBeTrue();
    }

    [Fact]
    public async Task a_connection_cut_while_a_command_runs_matches()
    {
        await using var conn = connection();
        await conn.OpenAsync(TestContext.Current.CancellationToken);

        await using var command = conn.CreateCommand();
        command.CommandText = "waitfor delay '00:00:20'";

        var failure = await failureOfAsync(async () =>
        {
            var running = command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            await Task.Delay(500.Milliseconds(), TestContext.Current.CancellationToken);
            running.IsCompleted.ShouldBeFalse();
            _proxy.Refuse();
            await running;
        });

        TransientSqlServerFailure.Is(failure).ShouldBeTrue();
    }

    [Fact]
    public async Task a_connection_cut_between_two_commands_of_a_transaction_matches()
    {
        await using var conn = connection();
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(TestContext.Current.CancellationToken);

        _proxy.Refuse();
        await using var command = conn.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "select 1";
        var failure = await failureOfAsync(() => command.ExecuteScalarAsync(TestContext.Current.CancellationToken));

        TransientSqlServerFailure.Is(failure).ShouldBeTrue();
    }

    // SqlClient gives a cancelled command the same number, 0, that a broken connection can have
    [Fact]
    public async Task a_cancelled_command_does_not_match()
    {
        await using var conn = connection();
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await using var command = conn.CreateCommand();
        command.CommandText = "waitfor delay '00:00:20'";

        var failure = await failureOfAsync(async () =>
        {
            var running = command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            await Task.Delay(500.Milliseconds(), TestContext.Current.CancellationToken);
            command.Cancel();
            await running;
        });

        failure.ShouldBeOfType<SqlException>().Number.ShouldBe(0);
        TransientSqlServerFailure.Is(failure).ShouldBeFalse();
    }
}
