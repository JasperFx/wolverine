using Fisher;
using JasperFx;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Fisher;
using Wolverine.Runtime;

namespace FisherTests;

/// <summary>
/// GH-6360. The Fisher twin of <c>MartenTests.MartenOutbox_end_to_end</c>, plus the outbox registration fact from
/// <c>MartenTests.Persistence.MartenBackedMessagePersistenceTests</c>
/// </summary>
public class FisherOutbox_end_to_end : IAsyncLifetime
{
    private FisherTestDatabase theDatabase = null!;
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        theDatabase = Servers.CreateDatabase(nameof(FisherOutbox_end_to_end));

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(OutboxedMessageHandler));
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Services.AddFisher(m =>
                    {
                        m.Connection(theDatabase.ConnectionString);
                        m.AutoCreateSchemaObjects = AutoCreate.All;
                    })
                    .ApplyAllDatabaseChangesOnStartup()
                    .IntegrateWithWolverine();

                opts.Policies.UseDurableLocalQueues();
                opts.Policies.ConfigureConventionalLocalRouting()
                    .CustomizeQueues((_, q) => q.UseDurableInbox());
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        theDatabase.Dispose();
    }

    [Fact]
    public async Task fisher_outbox_is_registered_as_scoped_and_wraps_the_scoped_session()
    {
        var container = _host.Services.GetRequiredService<IServiceContainer>();

        container.DefaultFor<IFisherOutbox>()!.Lifetime.ShouldBe(ServiceLifetime.Scoped);

        await using var nested = _host.Services.CreateAsyncScope();

        var outbox = nested.ServiceProvider.GetRequiredService<IFisherOutbox>();
        var session = nested.ServiceProvider.GetRequiredService<IDocumentSession>();

        outbox.Session.ShouldBeSameAs(session);

        outbox.As<MessageContext>().Transaction.ShouldBeOfType<FisherEnvelopeTransaction>()
            .Session.ShouldBeSameAs(session);
    }

    [Fact]
    public async Task persist_and_send_message_one_tx()
    {
        var id = Guid.NewGuid();

        var waiter = OutboxedMessageHandler.WaitForNextMessage();

        await using (var nested = _host.Services.CreateAsyncScope())
        {
            var outbox = nested.ServiceProvider.GetRequiredService<IFisherOutbox>();
            var session = nested.ServiceProvider.GetRequiredService<IDocumentSession>();
            outbox.Enroll(session);

            session.Store(new Item { Id = id });

            await outbox.PublishAsync(new OutboxedMessage { Id = id });

            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var message = await waiter;
        message.Id.ShouldBe(id);

        await using var query = _host.Services.GetRequiredService<IDocumentStore>().QuerySession();
        (await query.LoadAsync<Item>(id, TestContext.Current.CancellationToken)).ShouldNotBeNull();
    }
}

public class Item
{
    public Guid Id { get; set; }
}

public record OutboxedMessage
{
    public Guid Id { get; set; }
}

public class OutboxedMessageHandler
{
    private static TaskCompletionSource<OutboxedMessage> _source = null!;

    public static Task<OutboxedMessage> WaitForNextMessage()
    {
        _source = new TaskCompletionSource<OutboxedMessage>(TaskCreationOptions.RunContinuationsAsynchronously);

        return _source.Task.WaitAsync(15.Seconds());
    }

    public void Handle(OutboxedMessage message)
    {
        _source?.TrySetResult(message);
    }
}
