using Fisher;
using JasperFx;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.ComplianceTests.Scheduling;
using Wolverine.Fisher;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;

namespace FisherTests.ScheduledJobs;

/// <summary>
/// GH-6360. The Fisher twin of <c>MartenTests.ScheduledJobs.MartenDurabilityCompliance</c>. Every message the
/// compliance facts send or schedule goes through <see cref="IFisherOutbox" /> and its session's commit. The sender and
/// the receiver are two applications, each with its own SQLite file, so this is not the multi-node case Fisher rules out
/// </summary>
public class FisherDurabilityCompliance
    : DurabilityComplianceContext<FisherTriggerMessageReceiver, FisherItemCreatedHandler>
{
    private readonly FisherTestDatabase theReceiverDatabase = Servers.CreateDatabase("durability_receiver");
    private readonly FisherTestDatabase theSenderDatabase = Servers.CreateDatabase("durability_sender");

    protected override void configureReceiver(WolverineOptions receiverOptions)
    {
        receiverOptions.Services.AddFisher(opts =>
            {
                opts.Connection(theReceiverDatabase.ConnectionString);
                opts.AutoCreateSchemaObjects = AutoCreate.All;
            })
            .ApplyAllDatabaseChangesOnStartup()
            .IntegrateWithWolverine();
    }

    protected override void configureSender(WolverineOptions senderOptions)
    {
        senderOptions.Services.AddFisher(opts =>
            {
                opts.Connection(theSenderDatabase.ConnectionString);
                opts.AutoCreateSchemaObjects = AutoCreate.All;
            })
            .ApplyAllDatabaseChangesOnStartup()
            .IntegrateWithWolverine();
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        theReceiverDatabase.Dispose();
        theSenderDatabase.Dispose();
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
        var outbox = scope.ServiceProvider.GetRequiredService<IFisherOutbox>();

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

public class FisherTriggerMessageReceiver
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

public class FisherItemCreatedHandler
{
    [Transactional]
    public static void Handle(ItemCreated created, IDocumentSession session)
    {
        session.Store(created);
    }
}
