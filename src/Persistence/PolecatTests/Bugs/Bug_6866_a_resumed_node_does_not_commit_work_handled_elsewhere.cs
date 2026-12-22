using IntegrationTests;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Polecat;
using Shouldly;
using Weasel.Core;
using Wolverine;
using Wolverine.Polecat;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace PolecatTests.Bugs;

/// <summary>
/// GH-6866, the Polecat twin of Marten's GH-5423 test. A node paused past StaleNodeTimeout is ejected, another node
/// recovers its Incoming inbox rows and handles them, and when the paused node resumes it finishes the envelopes it
/// still holds in memory. Its Polecat commit used to go through, so the work was committed twice. The commit is now
/// refused when another execution has already marked the row Handled, and the envelope is discarded as a duplicate.
/// </summary>
public class Bug_6866_a_resumed_node_does_not_commit_work_handled_elsewhere : IAsyncLifetime
{
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(PolecatHandledElsewhereHandler))
                    .IncludeType(typeof(PolecatHandledHereHandler));
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Policies.AutoApplyTransactions();

                // So the envelope is in the inbox before the handler runs, as it is for a durable listener
                opts.Policies.UseDurableLocalQueues();

                opts.Services.AddPolecat(m =>
                {
                    m.ConnectionString = Servers.SqlServerConnectionString;
                    m.DatabaseSchemaName = "fence_6866";
                }).IntegrateWithWolverine();

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(TestContext.Current.CancellationToken);

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task work_another_node_already_handled_is_not_committed_again()
    {
        var id = Guid.NewGuid();
        var tracked = await _host.TrackActivity()
            .DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new PolecatHandledElsewhere(id));

        tracked.Discarded.SingleMessage<PolecatHandledElsewhere>().Id.ShouldBe(id);

        await using var session = _host.Services.GetRequiredService<IDocumentStore>().QuerySession();
        (await session.LoadAsync<PolecatFenceRecord>(id, TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    [Fact]
    public async Task ordinary_work_still_commits()
    {
        var id = Guid.NewGuid();
        await _host.TrackActivity().SendMessageAndWaitAsync(new PolecatHandledHere(id));

        await using var session = _host.Services.GetRequiredService<IDocumentStore>().QuerySession();
        (await session.LoadAsync<PolecatFenceRecord>(id, TestContext.Current.CancellationToken)).ShouldNotBeNull();
    }
}

public record PolecatHandledElsewhere(Guid Id);

public record PolecatHandledHere(Guid Id);

public class PolecatFenceRecord
{
    public Guid Id { get; set; }
}

public static class PolecatHandledElsewhereHandler
{
    public static async Task Handle(PolecatHandledElsewhere message, IDocumentSession session, Envelope envelope,
        IWolverineRuntime runtime)
    {
        // What the node that recovered the row did while this one was frozen: handled the message and committed
        var database = (IMessageDatabase)runtime.Storage;
        await using var conn = await database.DataSource.OpenConnectionAsync();
        await using var cmd = conn.CreateCommand(
                $"update {database.TableNameFor(DatabaseConstants.IncomingTable)} set status = 'Handled', owner_id = 0, keep_until = @keep where id = @id")
            .With("keep", DateTimeOffset.UtcNow.AddDays(1))
            .With("id", envelope.Id);
        (await cmd.ExecuteNonQueryAsync()).ShouldBe(1);

        session.Store(new PolecatFenceRecord { Id = message.Id });
    }
}

public static class PolecatHandledHereHandler
{
    public static void Handle(PolecatHandledHere message, IDocumentSession session)
    {
        session.Store(new PolecatFenceRecord { Id = message.Id });
    }
}
