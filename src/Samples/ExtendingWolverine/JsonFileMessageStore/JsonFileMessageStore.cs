using JasperFx.Descriptors;
using Wolverine;
using Wolverine.Persistence;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Runtime.Serialization;
using Wolverine.Transports;

namespace JsonFileMessageStore;

#region sample_json_file_message_store

public partial class JsonFileMessageStore : IMessageStoreWithAgentSupport
{
    private readonly JsonFileDatabase _database;
    private readonly WolverineOptions _options;
    private readonly TimeProvider _clock;

    public JsonFileMessageStore(JsonFileDatabase database, WolverineOptions options, TimeProvider clock)
    {
        _database = database;
        _options = options;
        _clock = clock;
    }

    // Wolverine asks for each responsibility separately. One class can play all of the parts, and usually does
    public IMessageInbox Inbox => this;
    public IMessageOutbox Outbox => this;
    public IDeadLetters DeadLetters => this;
    public IScheduledMessages ScheduledMessages => this;
    public INodeAgentPersistence Nodes => this;
    public IListenerStore Listeners => this;
    public IMessageStoreAdmin Admin => this;

    // ---- Identity ----

    public string Name => _database.Name;

    // Also the address of this store's durability agent, which is why the scheme has to be "wolverinedb"
    public Uri Uri => new($"{PersistenceConstants.AgentScheme}://jsonfile/{_database.Name}");

    // This example can only be an application's one Main store. The other roles are for ancillary stores and tenants
    public MessageStoreRole Role { get; private set; } = MessageStoreRole.Main;
    public List<string> TenantIds { get; } = [];
    public void PromoteToMain(IWolverineRuntime runtime) => Role = MessageStoreRole.Main;
    public void DemoteToAncillary() => Role = MessageStoreRole.Ancillary;

    public DatabaseDescriptor Describe() => new(this) { Engine = "jsonfile", DatabaseName = _database.Name };

    // ---- Life cycle ----

    // Called once at start up, before any endpoint starts. The place to register a control endpoint, for one
    public void Initialize(IWolverineRuntime runtime)
    {
    }

    // The background work: see JsonFileDurabilityAgent
    public IAgent BuildAgent(IWolverineRuntime runtime) => new JsonFileDurabilityAgent(runtime, _database, this, _clock);

    // Wolverine only stops what this returns. The agent that runs is the one it starts through BuildAgent()
    public IAgent StartScheduledJobs(IWolverineRuntime runtime) => BuildAgent(runtime);

    public Task DrainAsync() => Task.CompletedTask;

    public bool HasDisposed { get; private set; }

    public ValueTask DisposeAsync()
    {
        HasDisposed = true;
        return ValueTask.CompletedTask;
    }

    // ---- From envelope to row ----

    // The same message id may legitimately arrive at two listeners of one application, when both subscribe to the same
    // topic. MessageIdentity.IdAndDestination tells those apart
    private string keyFor(Envelope envelope)
    {
        return _options.Durability.MessageIdentity == MessageIdentity.IdOnly
            ? envelope.Id.ToString()
            : $"{envelope.Id}/{envelope.Destination}";
    }

    private IncomingRow toIncomingRow(Envelope envelope)
    {
        var handled = envelope.Status == EnvelopeStatus.Handled;

        return new IncomingRow
        {
            Key = keyFor(envelope),
            EnvelopeId = envelope.Id,
            Status = envelope.Status,
            OwnerId = envelope.OwnerId,
            ExecutionTime = envelope.ScheduledTime?.ToUniversalTime(),
            Attempts = envelope.Attempts,
            MessageType = envelope.MessageType,
            GroupId = envelope.StoredGroupId,
            ReceivedAt = envelope.Destination,
            KeepUntil = handled ? envelope.KeepUntil ?? keepHandledUntil() : null,

            // Only the id matters once a message is handled
            Body = handled ? [] : EnvelopeSerializer.Serialize(envelope)
        };
    }

    private static OutgoingRow toOutgoingRow(Envelope envelope, int ownerId)
    {
        return new OutgoingRow
        {
            EnvelopeId = envelope.Id,
            OwnerId = ownerId,
            Destination = envelope.Destination,
            DeliverBy = envelope.DeliverBy,
            Body = EnvelopeSerializer.Serialize(envelope)
        };
    }

    private DateTimeOffset keepHandledUntil() => _clock.GetUtcNow().Add(_options.Durability.KeepAfterMessageHandling);
}

#endregion
