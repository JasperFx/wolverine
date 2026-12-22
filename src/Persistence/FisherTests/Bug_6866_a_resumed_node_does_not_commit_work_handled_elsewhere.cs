using Fisher;
using JasperFx;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Weasel.Core;
using Wolverine;
using Wolverine.Fisher;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace FisherTests;

/// <summary>
/// GH-6866, the Fisher twin of Marten's GH-5423 test. A node paused past StaleNodeTimeout is ejected, another node
/// recovers its Incoming inbox rows and handles them, and when the paused node resumes it finishes the envelopes it
/// still holds in memory. Its Fisher commit used to go through, so the work was committed twice. The commit is now
/// refused when another execution has already marked the row Handled, and the envelope is discarded as a duplicate.
/// </summary>
public class Bug_6866_a_resumed_node_does_not_commit_work_handled_elsewhere : IAsyncLifetime
{
    private FisherTestDatabase theDatabase = null!;
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        theDatabase = Servers.CreateDatabase("fence_6866");

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(FisherHandledElsewhereHandler))
                    .IncludeType(typeof(FisherHandledHereHandler));
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Policies.AutoApplyTransactions();

                // So the envelope is in the inbox before the handler runs, as it is for a durable listener
                opts.Policies.UseDurableLocalQueues();

                opts.Services.AddFisher(m =>
                {
                    m.Connection(theDatabase.ConnectionString);
                    m.AutoCreateSchemaObjects = AutoCreate.All;
                }).ApplyAllDatabaseChangesOnStartup().IntegrateWithWolverine();
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        theDatabase.Dispose();
    }

    [Fact]
    public async Task work_another_node_already_handled_is_not_committed_again()
    {
        var id = Guid.NewGuid();
        var tracked = await _host.TrackActivity()
            .DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new FisherHandledElsewhere(id));

        tracked.Discarded.SingleMessage<FisherHandledElsewhere>().Id.ShouldBe(id);

        await using var session = _host.Services.GetRequiredService<IDocumentStore>().QuerySession();
        (await session.LoadAsync<FisherFenceRecord>(id, TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    [Fact]
    public async Task ordinary_work_still_commits()
    {
        var id = Guid.NewGuid();
        await _host.TrackActivity().SendMessageAndWaitAsync(new FisherHandledHere(id));

        await using var session = _host.Services.GetRequiredService<IDocumentStore>().QuerySession();
        (await session.LoadAsync<FisherFenceRecord>(id, TestContext.Current.CancellationToken)).ShouldNotBeNull();
    }
}

public record FisherHandledElsewhere(Guid Id);

public record FisherHandledHere(Guid Id);

public class FisherFenceRecord
{
    public Guid Id { get; set; }
}

public static class FisherHandledElsewhereHandler
{
    public static async Task Handle(FisherHandledElsewhere message, IDocumentSession session, Envelope envelope,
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

        session.Store(new FisherFenceRecord { Id = message.Id });
    }
}

public static class FisherHandledHereHandler
{
    public static void Handle(FisherHandledHere message, IDocumentSession session)
    {
        session.Store(new FisherFenceRecord { Id = message.Id });
    }
}
