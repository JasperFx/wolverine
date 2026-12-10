using IntegrationTests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Polecat;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.ComplianceTests.Scheduling;
using Wolverine.Persistence.Durability;
using Wolverine.Polecat;
using Wolverine.Runtime;

namespace PolecatTests.ScheduledJobs;

/// <summary>
/// GH-6360. The Polecat twin of <c>MartenTests.ScheduledJobs.MartenDurabilityCompliance</c>. Every message the
/// compliance facts send or schedule goes through <see cref="IPolecatOutbox" /> and its session's commit
/// </summary>
public class PolecatDurabilityCompliance
    : DurabilityComplianceContext<PolecatTriggerMessageReceiver, PolecatItemCreatedHandler>
{
    protected override void configureReceiver(WolverineOptions receiverOptions)
    {
        receiverOptions.Services.AddPolecat(opts =>
        {
            opts.ConnectionString = Servers.SqlServerConnectionString;
            opts.DatabaseSchemaName = "pc_outbox_receiver";
        }).IntegrateWithWolverine(x => x.MessageStorageSchemaName = "pc_outbox_receiver");
    }

    protected override void configureSender(WolverineOptions senderOptions)
    {
        senderOptions.Services.AddPolecat(opts =>
        {
            opts.ConnectionString = Servers.SqlServerConnectionString;
            opts.DatabaseSchemaName = "pc_outbox_sender";
        }).IntegrateWithWolverine(x => x.MessageStorageSchemaName = "pc_outbox_sender");
    }

    protected override async Task<ItemCreated> loadItemAsync(IHost receiver, Guid id)
    {
        await using var session = receiver.Services.GetRequiredService<IDocumentStore>().QuerySession();
        return (await session.LoadAsync<ItemCreated>(id))!;
    }

    protected override async Task withContext(IHost sender, MessageContext context,
        Func<MessageContext, ValueTask> action)
    {
        await using var scope = sender.Services.CreateAsyncScope();
        var outbox = scope.ServiceProvider.GetRequiredService<IPolecatOutbox>();

        // Send through the outbox, so nothing goes out until its session commits
        await action((MessageContext)outbox);

        await outbox.Session!.SaveChangesAsync();
    }

    protected override async Task<IReadOnlyList<Envelope>> loadAllOutgoingEnvelopes(IHost sender)
    {
        var admin = sender.Services.GetRequiredService<IMessageStore>().Admin;

        return await admin.AllOutgoingAsync();
    }
}

public class PolecatTriggerMessageReceiver
{
    [Transactional]
    public ValueTask Handle(TriggerMessage message, IDocumentSession session, IMessageContext context)
    {
        var response = new CascadedMessage
        {
            Name = message.Name
        };

        return context.RespondToSenderAsync(response);
    }
}

public class PolecatItemCreatedHandler
{
    [Transactional]
    public static void Handle(ItemCreated created, IDocumentSession session)
    {
        session.Store(created);
    }
}
