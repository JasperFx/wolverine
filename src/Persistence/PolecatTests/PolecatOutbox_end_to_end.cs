using IntegrationTests;
using JasperFx;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Polecat;
using Shouldly;
using Wolverine;
using Wolverine.Polecat;
using Wolverine.Runtime;

namespace PolecatTests;

/// <summary>
/// GH-6360. The Polecat twin of <c>MartenTests.MartenOutbox_end_to_end</c>, plus the outbox registration fact from
/// <c>MartenTests.Persistence.MartenBackedMessagePersistenceTests</c>
/// </summary>
public class PolecatOutbox_end_to_end : IAsyncLifetime
{
    private const string SchemaName = "polecat_outbox_6360";

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(OutboxedMessageHandler));
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Services.AddPolecat(m =>
                    {
                        m.ConnectionString = Servers.SqlServerConnectionString;
                        m.DatabaseSchemaName = SchemaName;
                    })
                    .IntegrateWithWolverine(x => x.MessageStorageSchemaName = SchemaName);

                opts.Policies.UseDurableLocalQueues();
                opts.Policies.ConfigureConventionalLocalRouting()
                    .CustomizeQueues((_, q) => q.UseDurableInbox());

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task polecat_outbox_is_registered_as_scoped_and_wraps_the_scoped_session()
    {
        var container = _host.Services.GetRequiredService<IServiceContainer>();

        container.DefaultFor<IPolecatOutbox>()!.Lifetime.ShouldBe(ServiceLifetime.Scoped);

        // Polecat sessions are only IAsyncDisposable
        await using var nested = _host.Services.CreateAsyncScope();

        var outbox = nested.ServiceProvider.GetRequiredService<IPolecatOutbox>();
        var session = nested.ServiceProvider.GetRequiredService<IDocumentSession>();

        outbox.Session.ShouldBeSameAs(session);

        outbox.As<MessageContext>().Transaction.ShouldBeOfType<PolecatEnvelopeTransaction>()
            .Session.ShouldBeSameAs(session);
    }

    [Fact]
    public async Task persist_and_send_message_one_tx()
    {
        var id = Guid.NewGuid();

        var waiter = OutboxedMessageHandler.WaitForNextMessage();

        await using (var nested = _host.Services.CreateAsyncScope())
        {
            var outbox = nested.ServiceProvider.GetRequiredService<IPolecatOutbox>();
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
