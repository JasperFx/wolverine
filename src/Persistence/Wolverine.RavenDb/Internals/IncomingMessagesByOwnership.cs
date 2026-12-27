using Raven.Client.Documents.Indexes;

namespace Wolverine.RavenDb.Internals;

/// <summary>
/// The static index behind the inbox ownership queries: the stale inbox sweep, the read of the server's clock that
/// comes before it, and the recovery a durability pass makes under <see cref="DurabilityMode.ServerlessWithOutbox" />.
/// Those queries filter and sort on <see cref="IncomingMessage.LastOwnershipAt" />. Left to an auto index, the first
/// of them after an upgrade made RavenDB merge the collection's auto index into a new one and index the whole
/// collection again, under queries that wait for non-stale results. A static index is built once, when it is
/// deployed, and doesn't change under the queries. <see cref="RavenDbMessageStore" /> deploys it with the rest of its
/// storage (<c>MigrateAsync()</c>, so <c>AutoBuildMessageStorageOnStartup</c> or <c>resources setup</c>), and again
/// on first use if it is missing
/// </summary>
public class IncomingMessagesByOwnership : AbstractIndexCreationTask<IncomingMessage>
{
    public const string Name = "Wolverine/IncomingMessages/ByOwnership";

    public override string IndexName => Name;

    public IncomingMessagesByOwnership()
    {
        Map = messages => from m in messages
            select new
            {
                m.Status,
                m.OwnerId,
                m.LastOwnershipAt,
                m.EnvelopeId,
                m.ReceivedAt
            };
    }
}
