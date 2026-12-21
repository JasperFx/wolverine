using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.EnvelopeManagement;

namespace PersistenceTests.Samples;

public class EnvelopeListingSamples
{
    public static async Task what_waits_in_the_outbox_and_inbox(IHost host, CancellationToken token)
    {
        #region sample_what_waits_in_the_outbox_and_inbox
        var store = host.Services.GetRequiredService<IMessageStore>();

        // The outbox counted by destination and by the node that holds the rows.
        // Owner 0 means that no node holds them, and any node may recover them
        foreach (var group in await store.Admin.SummarizeOutgoingAsync(token))
        {
            Console.WriteLine(
                $"{group.Destination} (owner {group.OwnerId}): {group.Count} rows, the oldest from {group.OldestTimestamp}");
        }

        // One page of the rows waiting for one destination, without their message bodies
        var page = await store.Admin.QueryOutgoingAsync(new OutgoingEnvelopeQuery
        {
            Destination = "rabbitmq://queue/orders",
            PageNumber = 1,
            PageSize = 50
        }, token);

        foreach (var row in page.Envelopes)
        {
            Console.WriteLine($"{row.Id} {row.MessageType}: {row.Attempts} attempts, stored at {row.Timestamp}");
        }

        // The inbox rows still waiting, counted by listener address, owner and status
        var inbox = await store.Admin.SummarizeIncomingAsync(token);

        // The scheduled messages that no node holds
        var unowned = await store.Admin.QueryIncomingAsync(new IncomingEnvelopeQuery
        {
            Status = EnvelopeStatus.Scheduled,
            OwnerId = 0
        }, token);

        #endregion
    }
}
