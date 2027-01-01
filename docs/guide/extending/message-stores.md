# Building a Message Store

The message store is where Wolverine keeps its [durable inbox and outbox](/guide/durability/), scheduled messages, dead letters, and what it knows about the
nodes of the cluster. This page builds a complete one.

::: tip Is it a relational database?
Then don't start here. Derive from `MessageDatabase<T>` in the `WolverineFx.RDBMS` package, which has all of the logic and most of the SQL. You mainly provide the
SQL dialect and the tables. The [Sqlite](https://github.com/JasperFx/wolverine/tree/main/src/Persistence/Wolverine.Sqlite) store is a good one to copy from.
The rest of this page still explains what those tables are for.
:::

The database in this example is a single JSON file. That makes each operation a few lines of LINQ, so that what is left is exactly what Wolverine expects from
a store. The code is in [src/Samples/ExtendingWolverine](https://github.com/JasperFx/wolverine/tree/main/src/Samples/ExtendingWolverine), uses only
Wolverine's public API, and passes the compliance tests of the real stores.

::: warning
Every operation reads and writes the whole file. This store is for reading, not for using. If you want durability without a database server, use
[Sqlite](/guide/durability/sqlite).
:::

## What You Have to Write

```mermaid
classDiagram
    direction TB
    class IMessageStoreWithAgentSupport {
        BuildAgent()
    }
    class IMessageStore {
        Uri, Name, Role
        Initialize()
    }
    IMessageStore <|-- IMessageStoreWithAgentSupport
    IMessageStore --> IMessageInbox : Inbox
    IMessageStore --> IMessageOutbox : Outbox
    IMessageStore --> IDeadLetters : DeadLetters
    IMessageStore --> IScheduledMessages : ScheduledMessages
    IMessageStore --> INodeAgentPersistence : Nodes
    IMessageStore --> IListenerStore : Listeners
    IMessageStore --> IMessageStoreAdmin : Admin
    IMessageStoreWithAgentSupport ..> IAgent : the durability agent
```

| Part | Used for |
|------|----------|
| [`IMessageInbox`](#the-inbox) | Received messages, from before they are acknowledged until after they are handled |
| [`IMessageOutbox`](#the-outbox) | Published messages, until the broker has them |
| [`IDeadLetters`](#dead-letters) | Finding, replaying and discarding failed messages |
| [`IScheduledMessages`](#scheduled-messages) | Finding, cancelling and moving scheduled messages |
| [`INodeAgentPersistence`](#nodes-and-leader-election) | Nodes, heartbeats, agent assignments and leader election |
| `IListenerStore` | Listeners that were added at run time |
| [`IMessageStoreAdmin`](#administration) | Creating the schema, cleaning up, counting |
| [Durability agent](#the-durability-agent) | The background work: scheduled messages, crash recovery, expiration |

The order matters if you want to see something working early. With the inbox, outbox, administration and durability agent you can run in `DurabilityMode.Solo`.

## What the Database Must Be Able to Do

Before writing any code, make sure of these two:

1. **Refuse a duplicate key.** Two nodes that insert the same message at the same time have to be told apart.
2. **Change a row only if it still is what you think it is.** `update ... where owner_id = 0`, a compare-and-swap, or optimistic concurrency. Everything about
   ownership rests on this.

Changing several rows in one transaction is nearly as important. Without it, moving a message to the dead letters can lose or duplicate that message.

In the example a lock file provides all three. In a real store this class is the client library of your database:

<!-- snippet: sample_json_file_database -->
<a id='snippet-sample_json_file_database'></a>
```cs
/// <summary>
/// The "database": one JSON file, and a lock file beside it that serializes every transaction of every process.
/// Slow, and perfect for an example, because everything the message store does becomes plain LINQ over lists.
///
/// Nothing in this class knows about Wolverine. In a real message store it is the database's own client library
/// </summary>
public class JsonFileDatabase
{
    private readonly string _path;

    public JsonFileDatabase(string path)
    {
        _path = Path.GetFullPath(path);
    }

    public string Name => Path.GetFileNameWithoutExtension(_path);

    /// <summary>
    /// Run a change against the data. Everything is saved, or nothing is when it throws
    /// </summary>
    public async Task<T> TransactAsync<T>(Func<StoredData, T> change, CancellationToken token = default)
    {
        await using var exclusive = await lockAsync(token);

        var data = await loadAsync(token);
        var result = change(data);

        // Written beside the real file first, so that a crash half way leaves the last good version in place
        var temporary = _path + ".tmp";
        await File.WriteAllBytesAsync(temporary, JsonSerializer.SerializeToUtf8Bytes(data), token);
        File.Move(temporary, _path, overwrite: true);

        return result;
    }

    public Task TransactAsync(Action<StoredData> change, CancellationToken token = default)
    {
        return TransactAsync(data =>
        {
            change(data);
            return true;
        }, token);
    }

    public async Task<T> ReadAsync<T>(Func<StoredData, T> query, CancellationToken token = default)
    {
        await using var exclusive = await lockAsync(token);
        return query(await loadAsync(token));
    }

    private async Task<StoredData> loadAsync(CancellationToken token)
    {
        if (!File.Exists(_path)) return new StoredData();

        await using var stream = File.OpenRead(_path);
        return await JsonSerializer.DeserializeAsync<StoredData>(stream, cancellationToken: token) ?? new StoredData();
    }

    private async Task<FileStream> lockAsync(CancellationToken token)
    {
        while (true)
        {
            try
            {
                return new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException e) when (e is not (DirectoryNotFoundException or PathTooLongException))
            {
                // Another node, or another thread of this one, is in its transaction
                await Task.Delay(Random.Shared.Next(1, 10), token);
            }
        }
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/ExtendingWolverine/JsonFileMessageStore/JsonFileDatabase.cs#L5-L82' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_json_file_database' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## The Data

<!-- snippet: sample_json_file_stored_data -->
<a id='snippet-sample_json_file_stored_data'></a>
```cs
/// <summary>
/// Everything a message store has to remember. In a relational database each of these is a table
/// </summary>
public class StoredData
{
    // The messages
    public List<IncomingRow> Incoming { get; set; } = [];
    public List<OutgoingRow> Outgoing { get; set; } = [];
    public List<DeadLetterRow> DeadLetters { get; set; } = [];

    // The cluster
    public int LastNodeNumber { get; set; }
    public List<WolverineNode> Nodes { get; set; } = [];
    public Dictionary<string, Guid> Assignments { get; set; } = [];
    public List<AgentRestriction> Restrictions { get; set; } = [];
    public List<NodeRecord> Records { get; set; } = [];
    public LeaderLease? Leader { get; set; }

    // Listeners registered at run time
    public List<Uri> Listeners { get; set; } = [];
}

public record LeaderLease(Guid NodeId, DateTimeOffset Expires);

/// <summary>
/// The durable inbox. A row is Incoming (to be handled as soon as possible), Scheduled (to be handled at ExecutionTime)
/// or Handled (kept for a while, to recognize a message that is delivered twice)
/// </summary>
public class IncomingRow
{
    public string Key { get; set; } = "";
    public Guid EnvelopeId { get; set; }
    public EnvelopeStatus Status { get; set; }

    // The number of the node that is working on the message, or 0 (TransportConstants.AnyNode) when nobody is
    public int OwnerId { get; set; }

    public DateTimeOffset? ExecutionTime { get; set; }
    public int Attempts { get; set; }
    public string? MessageType { get; set; }
    public string? GroupId { get; set; }

    // The address of the listener that received the message
    public Uri? ReceivedAt { get; set; }

    // Only for Handled rows: when to delete it
    public DateTimeOffset? KeepUntil { get; set; }

    // The whole envelope, headers and all, in Wolverine's own binary format
    public byte[] Body { get; set; } = [];

    public Envelope ToEnvelope()
    {
        var envelope = Body.Length > 0
            ? EnvelopeSerializer.Deserialize(Body)
            : new Envelope { Id = EnvelopeId, MessageType = MessageType, Destination = ReceivedAt, Data = [] };

        // The columns win over the body. They have been updated since
        envelope.Status = Status;
        envelope.OwnerId = OwnerId;
        envelope.Attempts = Attempts;
        envelope.ScheduledTime = ExecutionTime;
        if (KeepUntil.HasValue) envelope.KeepUntil = KeepUntil;

        return envelope;
    }
}

/// <summary>
/// The durable outbox. A row is deleted when its message has been sent
/// </summary>
public class OutgoingRow
{
    public Guid EnvelopeId { get; set; }
    public int OwnerId { get; set; }
    public Uri? Destination { get; set; }
    public DateTimeOffset? DeliverBy { get; set; }
    public byte[] Body { get; set; } = [];

    public Envelope ToEnvelope()
    {
        var envelope = EnvelopeSerializer.Deserialize(Body);
        envelope.OwnerId = OwnerId;
        return envelope;
    }
}

public class DeadLetterRow
{
    public string Key { get; set; } = "";
    public Guid EnvelopeId { get; set; }
    public byte[] Body { get; set; } = [];

    public string ExceptionType { get; set; } = "";
    public string ExceptionMessage { get; set; } = "";
    public string? FailureGroup { get; set; }
    public string? FailureTitle { get; set; }
    public DateTimeOffset FailedAt { get; set; }

    // Set by an operator. The durability agent moves replayable letters back to the inbox
    public bool Replayable { get; set; }
    public DateTimeOffset? ArchivedAt { get; set; }
    public DateTimeOffset ExpirationTime { get; set; }

    public DeadLetterEnvelope ToDeadLetter()
    {
        var envelope = EnvelopeSerializer.Deserialize(Body);

        return new DeadLetterEnvelope(EnvelopeId, envelope.ScheduledTime, envelope, envelope.MessageType ?? "",
            envelope.Destination?.ToString() ?? "", envelope.Source ?? "", ExceptionType, ExceptionMessage,
            envelope.SentAt, Replayable)
        {
            FailureGroup = FailureGroup,
            FailureTitle = FailureTitle,
            FailedAt = FailedAt,
            FirstFailedAt = FailedAt,
            ArchivedAt = ArchivedAt,
            SagaId = envelope.SagaId,
            Tag = DeadLetterQueueConstants.DeadLetterTagOf(envelope)
        };
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/ExtendingWolverine/JsonFileMessageStore/StoredData.cs#L9-L134' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_json_file_stored_data' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The envelope is stored as one binary value, written by `EnvelopeSerializer`. The other fields repeat what the store has to search or change by itself. When reading a row, those
fields win over what is in the body.

`OwnerId` is the most important of them. [Durability and Ownership](/guide/extending/#durability-and-ownership) explains it with diagrams, and the rest of this page assumes that you know it.

## The Store

Everything comes together in `IMessageStore`. This sample lets one partial class implement all of the interfaces:

<!-- snippet: sample_json_file_message_store -->
<a id='snippet-sample_json_file_message_store'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/ExtendingWolverine/JsonFileMessageStore/JsonFileMessageStore.cs#L13-L123' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_json_file_message_store' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## The Inbox

<!-- snippet: sample_json_file_inbox -->
<a id='snippet-sample_json_file_inbox'></a>
```cs
public partial class JsonFileMessageStore : IMessageInbox
{
    // A durable listener calls this BEFORE it acknowledges the message to the broker
    public Task StoreIncomingAsync(Envelope envelope) => StoreIncomingAsync([envelope]);

    public Task StoreIncomingAsync(IReadOnlyList<Envelope> envelopes)
    {
        return _database.TransactAsync(data => insertIncoming(data, envelopes));
    }

    private void insertIncoming(StoredData data, IReadOnlyList<Envelope> envelopes)
    {
        // This is where "the broker delivered it twice" is found out. The exception makes Wolverine acknowledge the
        // duplicate and drop it. In a database, let the primary key find it, not a query
        var known = data.Incoming.Select(x => x.Key).ToHashSet();
        var duplicates = envelopes.Where(x => !known.Add(keyFor(x))).ToArray();

        // All or nothing: the caller retries the envelopes that are not duplicates one at a time
        if (duplicates.Length > 0) throw new DuplicateIncomingEnvelopeException(duplicates);

        data.Incoming.AddRange(envelopes.Select(toIncomingRow));
    }

    public Task MarkIncomingEnvelopeAsHandledAsync(Envelope envelope) => MarkIncomingEnvelopeAsHandledAsync([envelope]);

    public Task MarkIncomingEnvelopeAsHandledAsync(IReadOnlyList<Envelope> envelopes)
    {
        return updateIncomingAsync(envelopes, (row, _) =>
        {
            row.Status = EnvelopeStatus.Handled;
            row.OwnerId = TransportConstants.AnyNode;
            row.KeepUntil = keepHandledUntil();
            row.Body = [];
        });
    }

    // A handler failed, and its error policy says to try again later
    public Task ScheduleExecutionAsync(Envelope envelope)
    {
        return updateIncomingAsync([envelope], schedule);
    }

    private static void schedule(IncomingRow row, Envelope envelope)
    {
        row.Status = EnvelopeStatus.Scheduled;
        row.OwnerId = TransportConstants.AnyNode;
        row.ExecutionTime = envelope.ScheduledTime?.ToUniversalTime();
        row.Attempts = envelope.Attempts;
        row.Body = EnvelopeSerializer.Serialize(envelope);
    }

    // The same, for an envelope that may not be in the inbox yet because its listener is not a durable one
    public Task RescheduleExistingEnvelopeForRetryAsync(Envelope envelope)
    {
        envelope.Status = EnvelopeStatus.Scheduled;
        envelope.OwnerId = TransportConstants.AnyNode;

        return _database.TransactAsync(data =>
        {
            var existing = data.Incoming.FirstOrDefault(x => x.Key == keyFor(envelope));
            if (existing == null)
            {
                data.Incoming.Add(toIncomingRow(envelope));
            }
            else if (existing.Status != EnvelopeStatus.Handled)
            {
                schedule(existing, envelope);
            }
        });
    }

    public Task IncrementIncomingEnvelopeAttemptsAsync(Envelope envelope)
    {
        return updateIncomingAsync([envelope], (row, e) => row.Attempts = e.Attempts);
    }

    // Handled is final. Whatever arrives late must not bring a message back to life
    private Task updateIncomingAsync(IReadOnlyList<Envelope> envelopes, Action<IncomingRow, Envelope> change)
    {
        return _database.TransactAsync(data =>
        {
            foreach (var envelope in envelopes)
            {
                var row = data.Incoming.FirstOrDefault(x => x.Key == keyFor(envelope));
                if (row != null && row.Status != EnvelopeStatus.Handled) change(row, envelope);
            }
        });
    }

    public Task DeleteIncomingEnvelopeAsync(Envelope envelope)
    {
        return _database.TransactAsync(data => { data.Incoming.RemoveAll(x => x.Key == keyFor(envelope)); });
    }

    public Task<bool> ExistsAsync(Envelope envelope, CancellationToken cancellation)
    {
        return _database.ReadAsync(data => data.Incoming.Any(x => x.Key == keyFor(envelope)), cancellation);
    }

    public Task<bool> IsHandledAsync(Envelope envelope, CancellationToken cancellation)
    {
        return _database.ReadAsync(data => data.Incoming
            .Any(x => x.Key == keyFor(envelope) && x.Status == EnvelopeStatus.Handled), cancellation);
    }

    // ---- Ownership ----

    // A listener on this node stopped without finishing its work: let any node have it
    public Task ReleaseIncomingAsync(int ownerId, Uri receivedAt)
    {
        return _database.TransactAsync(data =>
        {
            foreach (var row in data.Incoming.Where(x => x.OwnerId == ownerId && x.ReceivedAt == receivedAt))
            {
                row.OwnerId = TransportConstants.AnyNode;
            }
        });
    }

    // Recovery looks for what nobody owns...
    public Task<IReadOnlyList<Envelope>> LoadPageOfGloballyOwnedIncomingAsync(Uri listenerAddress, int limit)
    {
        return _database.ReadAsync<IReadOnlyList<Envelope>>(data => data.Incoming
            .Where(x => isRecoverable(x) && x.ReceivedAt == listenerAddress)
            .Take(limit)
            .Select(x => x.ToEnvelope())
            .ToArray());
    }

    // A node that takes a global partition slot waits while another live node still owns rows at the slot's addresses.
    // There is a default implementation that finds no owner, so the node never waits for the old owner's hand-back
    public Task<IReadOnlyList<int>> FindOwnersOfIncomingAsync(Uri receivedAt, CancellationToken token)
    {
        return _database.ReadAsync<IReadOnlyList<int>>(data => data.Incoming
            .Where(x => x.Status == EnvelopeStatus.Incoming && x.OwnerId != TransportConstants.AnyNode &&
                        x.ReceivedAt == receivedAt)
            .Select(x => x.OwnerId)
            .Distinct()
            .ToArray(), token);
    }

    private static bool isRecoverable(IncomingRow row)
    {
        return row.Status == EnvelopeStatus.Incoming && row.OwnerId == TransportConstants.AnyNode;
    }

    // ...and then claims it. Another node may have been faster, so this returns only what this node really got.
    // There is a default implementation of this method, but it is not atomic. Always write your own
    public Task<IReadOnlyList<Envelope>> TryClaimIncomingAsync(int ownerId, IReadOnlyList<Envelope> incoming)
    {
        return _database.TransactAsync<IReadOnlyList<Envelope>>(data =>
        {
            var keys = incoming.Select(keyFor).ToHashSet();
            var claimed = data.Incoming.Where(x => keys.Contains(x.Key) && isRecoverable(x)).ToArray();

            foreach (var row in claimed) row.OwnerId = ownerId;

            return claimed.Select(x => x.ToEnvelope()).ToArray();
        });
    }

    public Task ReassignIncomingAsync(int ownerId, IReadOnlyList<Envelope> incoming)
    {
        return _database.TransactAsync(data =>
        {
            var keys = incoming.Select(keyFor).ToHashSet();
            foreach (var row in data.Incoming.Where(x => keys.Contains(x.Key) && x.Status == EnvelopeStatus.Incoming))
            {
                row.OwnerId = ownerId;
            }
        });
    }

    // Hands back what this node claimed and could not use, but only what it still owns: another node may have claimed a
    // message since. There is a default implementation of this method too, and it does not check the owner
    public Task ReleaseClaimedIncomingAsync(int ownerId, IReadOnlyList<Envelope> incoming)
    {
        return _database.TransactAsync(data =>
        {
            var keys = incoming.Select(keyFor).ToHashSet();
            foreach (var row in data.Incoming.Where(x => keys.Contains(x.Key) && x.OwnerId == ownerId))
            {
                row.OwnerId = TransportConstants.AnyNode;
            }
        });
    }

    // Gives the messages to another owner, but only those the first owner still owns. Wolverine uses it for the messages
    // still running when a node stops. There is a default implementation of this method too, and it does not check the owner
    public Task ReassignClaimedIncomingAsync(int fromOwnerId, int toOwnerId, IReadOnlyList<Envelope> incoming)
    {
        return _database.TransactAsync(data =>
        {
            var keys = incoming.Select(keyFor).ToHashSet();
            foreach (var row in data.Incoming.Where(x => keys.Contains(x.Key) && x.OwnerId == fromOwnerId))
            {
                row.OwnerId = toOwnerId;
            }
        });
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/ExtendingWolverine/JsonFileMessageStore/JsonFileMessageStore.Inbox.cs#L8-L212' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_json_file_inbox' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

What Wolverine relies on:

* **`StoreIncomingAsync()` throws a `DuplicateIncomingEnvelopeException` for a message it already has**, including one that is already handled. Any other exception
  means that the database is in trouble, and Wolverine stops listening for a while.
* A batch is all or nothing, and the exception lists the envelopes that really were duplicates.
* The identity of a message depends on `DurabilitySettings.MessageIdentity`.
* `Handled` is final. Handled rows are kept for `KeepAfterMessageHandling`.
* `TryClaimIncomingAsync()` returns only the messages it really claimed. If two nodes both think they own a message, it is handled twice.
* `ReleaseClaimedIncomingAsync()` <Badge type="tip" text="7.5" /> releases only the messages the given node still owns. Its default implementation keeps an existing store compiling, but releases them whoever owns them.
* `ReassignClaimedIncomingAsync()` <Badge type="tip" text="7.5" /> gives messages to another owner, but only those the first owner still owns. A node that stops while handlers are still running uses it to keep their rows out of its own release. Its default implementation moves them whoever owns them, like `ReassignIncomingAsync()`.
* `FindOwnersOfIncomingAsync()` <Badge type="tip" text="7.5" /> names each node that owns an `Incoming` row at an address. A node that takes a
  [global partition slot](/guide/messaging/partitioning#when-a-slot-moves) uses it to wait for the old owner's hand-back. Its default implementation
  finds no owner, so the node doesn't wait.

## The Outbox

<!-- snippet: sample_json_file_outbox -->
<a id='snippet-sample_json_file_outbox'></a>
```cs
public partial class JsonFileMessageStore : IMessageOutbox
{
    // Called BEFORE the message goes to the broker. The owner is this node, which is about to send it
    public Task StoreOutgoingAsync(Envelope envelope, int ownerId) => StoreOutgoingAsync([envelope], ownerId);

    public Task StoreOutgoingAsync(IReadOnlyList<Envelope> envelopes, int ownerId)
    {
        return StoreEnvelopesAsync([], envelopes, ownerId);
    }

    // Everything a handler published, in one transaction. The default implementation needs one per direction
    public async Task StoreEnvelopesAsync(IReadOnlyList<Envelope> incoming, IReadOnlyList<Envelope> outgoing,
        int outgoingOwnerId)
    {
        await _database.TransactAsync(data =>
        {
            insertIncoming(data, incoming);

            deleteOutgoing(data, outgoing);
            data.Outgoing.AddRange(outgoing.Select(x => toOutgoingRow(x, outgoingOwnerId)));
        });

        // Only once it is really committed
        foreach (var envelope in incoming) envelope.WasPersistedInInbox = true;
        foreach (var envelope in outgoing) envelope.WasPersistedInOutbox = true;
    }

    // The broker has it
    public Task DeleteOutgoingAsync(Envelope envelope) => DeleteOutgoingAsync([envelope]);

    public Task DeleteOutgoingAsync(Envelope[] envelopes)
    {
        return _database.TransactAsync(data => deleteOutgoing(data, envelopes));
    }

    private static void deleteOutgoing(StoredData data, IReadOnlyList<Envelope> envelopes)
    {
        var ids = envelopes.Select(x => x.Id).ToHashSet();
        data.Outgoing.RemoveAll(x => ids.Contains(x.EnvelopeId));
    }

    // Recovery again: messages nobody is sending
    public Task<IReadOnlyList<Envelope>> LoadOutgoingAsync(Uri destination)
    {
        return _database.ReadAsync<IReadOnlyList<Envelope>>(data => data.Outgoing
            .Where(x => x.OwnerId == TransportConstants.AnyNode && x.Destination == destination)
            .Take(_options.Durability.RecoveryBatchSize)
            .Select(x => x.ToEnvelope())
            .ToArray());
    }

    // Forget the expired ones, and claim the rest for a node or release them to any node
    public Task DiscardAndReassignOutgoingAsync(Envelope[] discards, Envelope[] reassigned, int nodeId)
    {
        return _database.TransactAsync(data =>
        {
            deleteOutgoing(data, discards);

            var ids = reassigned.Select(x => x.Id).ToHashSet();
            foreach (var row in data.Outgoing.Where(x => ids.Contains(x.EnvelopeId)))
            {
                // Releasing always works, but a claim must not take a message from another node that already has it
                if (nodeId == TransportConstants.AnyNode || row.OwnerId == TransportConstants.AnyNode)
                {
                    row.OwnerId = nodeId;
                }
            }
        });
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/ExtendingWolverine/JsonFileMessageStore/JsonFileMessageStore.Outbox.cs#L9-L82' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_json_file_outbox' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

There is one optional interface here that you should not skip. Between reading unowned messages and claiming them, another node may have claimed
them first. With `IOutboxScheduledMessages`, Wolverine checks what it got before it sends:

<!-- snippet: sample_json_file_outbox_scheduled_messages -->
<a id='snippet-sample_json_file_outbox_scheduled_messages'></a>
```cs
// Optional, but it makes the recovery safe with several nodes: with it, Wolverine reads back which rows it really got,
// and does not send what another node claimed a moment earlier. It also makes it possible to cancel a scheduled message
// that is still waiting for its broker. All of it is conditional on the owner of the row
public partial class JsonFileMessageStore : IOutboxScheduledMessages
{
    public Task<IReadOnlyList<Envelope>> LoadClaimedOutgoingAsync(Envelope[] claimed, int ownerId)
    {
        var ids = claimed.Select(x => x.Id).ToHashSet();

        return _database.ReadAsync<IReadOnlyList<Envelope>>(data => data.Outgoing
            .Where(x => ids.Contains(x.EnvelopeId) && x.OwnerId == ownerId)
            .Select(x => x.ToEnvelope())
            .ToArray());
    }

    // Wolverine matches the rest of the query against the envelopes
    public Task<IReadOnlyList<Envelope>> LoadOutgoingForScheduledChangesAsync(ScheduledMessageQuery query,
        CancellationToken token)
    {
        return _database.ReadAsync<IReadOnlyList<Envelope>>(data => data.Outgoing
            .Where(x => query.MessageIds.Length == 0 || query.MessageIds.Contains(x.EnvelopeId))
            .Select(x => x.ToEnvelope())
            .ToArray(), token);
    }

    public Task<bool> TryDeleteOutgoingAsync(Guid envelopeId, int ownerId, CancellationToken token)
    {
        return _database.TransactAsync(
            data => data.Outgoing.RemoveAll(x => x.EnvelopeId == envelopeId && x.OwnerId == ownerId) > 0, token);
    }

    public Task<bool> TryReplaceOutgoingAsync(Envelope envelope, int ownerId, CancellationToken token)
    {
        return _database.TransactAsync(data =>
        {
            var row = data.Outgoing.FirstOrDefault(x => x.EnvelopeId == envelope.Id && x.OwnerId == ownerId);
            if (row == null) return false;

            row.Body = EnvelopeSerializer.Serialize(envelope);
            return true;
        }, token);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/ExtendingWolverine/JsonFileMessageStore/JsonFileMessageStore.Outbox.cs#L84-L130' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_json_file_outbox_scheduled_messages' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Dead Letters

This is the largest part, though none of it is difficult. The first method belongs to the inbox. The others are there for
[managing dead letters](/guide/durability/dead-letter-storage) by hand or with a tool.

<!-- snippet: sample_json_file_dead_letters -->
<a id='snippet-sample_json_file_dead_letters'></a>
```cs
public partial class JsonFileMessageStore : IDeadLetters
{
    // Part of IMessageInbox. Out of the inbox and into the dead letters, in ONE transaction
    public Task MoveToDeadLetterStorageAsync(Envelope envelope, Exception? exception)
    {
        // What makes two failures "the same", as far as reporting goes. Before the envelope is serialized, because this
        // leaves the answer in its headers
        var fingerprint =
            DeadLetterFingerprinting.Apply(_options.Durability.DeadLetterFingerprinter, envelope, exception);

        var row = new DeadLetterRow
        {
            Key = keyFor(envelope),
            EnvelopeId = envelope.Id,
            Body = EnvelopeSerializer.Serialize(envelope),
            ExceptionType = exception.DeadLetterExceptionType() ?? "",
            ExceptionMessage = exception.DeadLetterExceptionMessage() ?? "",
            FailureGroup = fingerprint.Group,
            FailureTitle = fingerprint.Title,
            FailedAt = _clock.GetUtcNow(),
            ExpirationTime = envelope.DeliverBy ??
                             _clock.GetUtcNow().Add(_options.Durability.DeadLetterQueueExpiration)
        };

        return _database.TransactAsync(data =>
        {
            data.Incoming.RemoveAll(x => x.Key == row.Key);
            data.DeadLetters.RemoveAll(x => x.Key == row.Key);
            data.DeadLetters.Add(row);
        });
    }

    // Tells monitoring tools which of the optional parts of IDeadLetters they can count on
    public DeadLetterCapabilities Capabilities => DeadLetterCapabilities.FailureGroups |
                                                  DeadLetterCapabilities.OperationCounts |
                                                  DeadLetterCapabilities.ArchiveAndRestore |
                                                  DeadLetterCapabilities.ExceptionMessageMatching |
                                                  DeadLetterCapabilities.SagaIds |
                                                  DeadLetterCapabilities.Tags;

    // ---- Finding them ----

    // The query object knows how to match most of its own criteria. A real store translates as many of these as it can
    // to its own query language
    private static IEnumerable<(DeadLetterRow Row, DeadLetterEnvelope Letter)> find(StoredData data,
        DeadLetterEnvelopeQuery query, DeadLetterArchiveFilter archived)
    {
        var letters = data.DeadLetters
            .Select(row => (Row: row, Letter: row.ToDeadLetter()))
            .Where(x => query.MatchesHeaders(x.Letter.Envelope) && matchesArchived(x.Row, archived));

        // Ids are used alone. The other criteria only apply without them
        if (query.MessageIds is { Length: > 0 }) return letters.Where(x => query.MessageIds.Contains(x.Row.EnvelopeId));

        return letters
            .Where(x => query.MessageType.IsEmpty() || x.Letter.MessageType == query.MessageType)
            .Where(x => query.ExceptionType.IsEmpty() || x.Letter.ExceptionType == query.ExceptionType)
            .Where(x => query.ReceivedAt.IsEmpty() || x.Letter.ReceivedAt == new Uri(query.ReceivedAt).ToString())
            .Where(x => !query.Replayable.HasValue || x.Letter.Replayable == query.Replayable)
            .Where(x => isWithin(query.Range,
                query.RangeOn == DeadLetterTimeField.FailedAt ? x.Row.FailedAt : x.Letter.SentAt))
            .Where(x => query.MatchesExceptionMessage(x.Letter.ExceptionMessage))
            .Where(x => query.MatchesFailureGroup(x.Letter.FailureGroup, x.Letter.ExceptionType))
            .Where(x => query.MatchesSagaId(x.Letter.SagaId))
            .Where(x => query.MatchesTag(x.Letter.Tag))
            .OrderBy(x => x.Letter.SentAt);
    }

    private static bool matchesArchived(DeadLetterRow row, DeadLetterArchiveFilter archived) => archived switch
    {
        DeadLetterArchiveFilter.Exclude => row.ArchivedAt == null,
        DeadLetterArchiveFilter.Only => row.ArchivedAt != null,
        _ => true
    };

    private static bool isWithin(TimeRange range, DateTimeOffset time)
    {
        return (range.From == null || time >= range.From) && (range.To == null || time <= range.To);
    }

    public Task<DeadLetterEnvelopeResults> QueryAsync(DeadLetterEnvelopeQuery query, CancellationToken token)
    {
        if (query.PageNumber <= 0) query.PageNumber = 1;

        return _database.ReadAsync(data =>
        {
            var matches = find(data, query, query.EffectiveArchiveFilter()).Select(x => x.Letter).ToArray();
            var paged = query.PageSize > 0 && query.MessageIds is not { Length: > 0 };

            return new DeadLetterEnvelopeResults
            {
                PageNumber = query.PageNumber,
                TotalCount = matches.Length,
                DatabaseUri = Uri,
                Envelopes = paged
                    ? matches.Skip((query.PageNumber - 1) * query.PageSize).Take(query.PageSize).ToList()
                    : matches.ToList()
            };
        }, token);
    }

    public Task<DeadLetterEnvelope?> DeadLetterEnvelopeByIdAsync(Guid id, string? tenantId = null)
    {
        return _database.ReadAsync(data => data.DeadLetters.FirstOrDefault(x => x.EnvelopeId == id)?.ToDeadLetter());
    }

    public Task<IReadOnlyList<DeadLetterQueueCount>> SummarizeAllAsync(string serviceName, TimeRange range,
        CancellationToken token)
    {
        var query = new DeadLetterEnvelopeQuery(range);

        return _database.ReadAsync<IReadOnlyList<DeadLetterQueueCount>>(
            data => find(data, query, DeadLetterArchiveFilter.Exclude)
                .GroupBy(x => (x.Letter.ReceivedAt, x.Letter.MessageType, x.Letter.ExceptionType))
                .Select(g => new DeadLetterQueueCount(serviceName,
                    g.Key.ReceivedAt.IsEmpty() ? Uri : new Uri(g.Key.ReceivedAt), g.Key.MessageType,
                    g.Key.ExceptionType, Uri, g.Count()))
                .ToArray(), token);
    }

    // ---- Doing something about them ----

    public Task DiscardAsync(DeadLetterEnvelopeQuery query, CancellationToken token) =>
        DiscardMatchingAsync(query, token);

    public Task ReplayAsync(DeadLetterEnvelopeQuery query, CancellationToken token) =>
        ReplayMatchingAsync(query, token);

    public Task<DeadLetterOperationResult> DiscardMatchingAsync(DeadLetterEnvelopeQuery query, CancellationToken token)
    {
        return changeAsync(query, query.EffectiveArchiveFilter(), (data, row) => data.DeadLetters.Remove(row), token);
    }

    // Only a flag. The durability agent does the rest
    public Task<DeadLetterOperationResult> ReplayMatchingAsync(DeadLetterEnvelopeQuery query, CancellationToken token)
    {
        return changeAsync(query, DeadLetterArchiveFilter.Exclude, (_, row) => row.Replayable = true, token);
    }

    public Task<DeadLetterOperationResult> ArchiveMatchingAsync(DeadLetterEnvelopeQuery query, CancellationToken token)
    {
        return changeAsync(query, DeadLetterArchiveFilter.Exclude, (_, row) =>
        {
            row.ArchivedAt = _clock.GetUtcNow();
            row.Replayable = false;
        }, token);
    }

    public Task<DeadLetterOperationResult> RestoreMatchingAsync(DeadLetterEnvelopeQuery query, CancellationToken token)
    {
        return changeAsync(query, DeadLetterArchiveFilter.Only, (_, row) => row.ArchivedAt = null, token);
    }

    private Task<DeadLetterOperationResult> changeAsync(DeadLetterEnvelopeQuery query,
        DeadLetterArchiveFilter archived, Action<StoredData, DeadLetterRow> change, CancellationToken token)
    {
        return _database.TransactAsync(data =>
        {
            var rows = find(data, query, archived).Select(x => x.Row).ToArray();
            foreach (var row in rows) change(data, row);

            return new DeadLetterOperationResult(rows.Length);
        }, token);
    }

    // The message itself was wrong, and somebody corrected it
    public Task EditAndReplayAsync(Guid envelopeId, byte[] newBody, CancellationToken token)
    {
        return _database.TransactAsync(data =>
        {
            foreach (var row in data.DeadLetters.Where(x => x.EnvelopeId == envelopeId))
            {
                var envelope = EnvelopeSerializer.Deserialize(row.Body);
                envelope.Data = newBody;

                row.Body = EnvelopeSerializer.Serialize(envelope);
                row.Replayable = true;
            }
        }, token);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/ExtendingWolverine/JsonFileMessageStore/JsonFileMessageStore.DeadLetters.cs#L9-L193' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_json_file_dead_letters' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Be honest in `Capabilities`. Monitoring tools use it to decide what to offer.

## Scheduled Messages

A scheduled message is just an inbox row with another status. That makes this part small:

<!-- snippet: sample_json_file_scheduled_messages -->
<a id='snippet-sample_json_file_scheduled_messages'></a>
```cs
// Looking at, cancelling and moving scheduled messages. Running them is up to the durability agent
public partial class JsonFileMessageStore : IScheduledMessages
{
    // Explicit, because IDeadLetters has a QueryAsync() too
    async Task<ScheduledMessageResults> IScheduledMessages.QueryAsync(ScheduledMessageQuery query,
        CancellationToken token)
    {
        // The saga and tenant are inside the serialized body. This does those in memory for a store that cannot query them,
        // calling back here with the criteria it can
        if (ScheduledMessageSagaFilter.AppliesTo(query))
        {
            return await ScheduledMessageSagaFilter.QueryAsync(this, query, token);
        }

        if (query.PageNumber <= 0) query.PageNumber = 1;

        return await _database.ReadAsync(data =>
        {
            var matches = findScheduled(data, query).OrderBy(x => x.ExecutionTime).ToArray();

            // A page size of 0 means all of them
            var page = query.PageSize > 0
                ? matches.Skip((query.PageNumber - 1) * query.PageSize).Take(query.PageSize)
                : matches;

            return new ScheduledMessageResults
            {
                PageNumber = query.PageNumber,
                TotalCount = matches.Length,
                DatabaseUri = Uri,
                Messages = page.Select(toSummary).ToList()
            };
        }, token);
    }

    private static IEnumerable<IncomingRow> findScheduled(StoredData data, ScheduledMessageQuery query)
    {
        return data.Incoming
            .Where(x => x.Status == EnvelopeStatus.Scheduled)
            .Where(x => query.MessageIds.Length == 0 || query.MessageIds.Contains(x.EnvelopeId))
            .Where(x => query.MessageType.IsEmpty() || x.MessageType == query.MessageType)
            .Where(x => query.GroupId == null || x.GroupId == query.GroupId)
            .Where(x => query.ExecutionTimeFrom == null || x.ExecutionTime >= query.ExecutionTimeFrom)
            .Where(x => query.ExecutionTimeTo == null || x.ExecutionTime <= query.ExecutionTimeTo);
    }

    private static ScheduledMessageSummary toSummary(IncomingRow row)
    {
        var summary = new ScheduledMessageSummary
        {
            Id = row.EnvelopeId,
            MessageType = row.MessageType,
            ScheduledTime = row.ExecutionTime,
            Destination = row.ReceivedAt?.ToString(),
            Attempts = row.Attempts,
            GroupId = row.GroupId
        };

        // The tenant, the saga, and the message type inside a scheduled message to another application
        summary.ReadEnvelopeIdentity(row.Body);
        return summary;
    }

    async Task IScheduledMessages.CancelAsync(ScheduledMessageQuery query, CancellationToken token)
    {
        if (ScheduledMessageSagaFilter.AppliesTo(query))
        {
            var byIds = await ScheduledMessageSagaFilter.ResolveCancellationAsync(this, query, token);
            if (byIds == null) return;
            query = byIds;
        }

        await _database.TransactAsync(data =>
        {
            var cancelled = findScheduled(data, query).ToHashSet();
            data.Incoming.RemoveAll(cancelled.Contains);
        }, token);
    }

    public Task RescheduleAsync(Guid envelopeId, DateTimeOffset newExecutionTime, CancellationToken token)
    {
        return _database.TransactAsync(data =>
        {
            foreach (var row in findScheduled(data, new ScheduledMessageQuery { MessageIds = [envelopeId] }))
            {
                row.ExecutionTime = newExecutionTime.ToUniversalTime();
            }
        }, token);
    }

    async Task<IReadOnlyList<ScheduledMessageCount>> IScheduledMessages.SummarizeAsync(string serviceName,
        CancellationToken token)
    {
        var counts = await _database.ReadAsync(data => data.Incoming
            .Where(x => x.Status == EnvelopeStatus.Scheduled)
            .GroupBy(x => x.MessageType ?? "")
            .Select(g => new ScheduledMessageCount(serviceName, g.Key, Uri, g.Count()))
            .ToArray(), token);

        return await ScheduledMessageSagaFilter.CountWrappedByMessageTypeAsync(this, counts, token);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/ExtendingWolverine/JsonFileMessageStore/JsonFileMessageStore.ScheduledMessages.cs#L7-L112' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_json_file_scheduled_messages' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Nodes and Leader Election

This is what `DurabilityMode.Balanced` needs, which is Wolverine's default:

<!-- snippet: sample_json_file_nodes -->
<a id='snippet-sample_json_file_nodes'></a>
```cs
public partial class JsonFileMessageStore : INodeAgentPersistence, IListenerStore
{
    private static readonly TimeSpan LeadershipLease = TimeSpan.FromMinutes(5);

    private Guid thisNode => _options.UniqueNodeId;

    // ---- Leader election ----

    // A lease and not a lock: a leader that crashed cannot release anything. The leader renews it by calling this again
    public Task<bool> TryAttainLeadershipLockAsync(CancellationToken token)
    {
        return _database.TransactAsync(data =>
        {
            var now = _clock.GetUtcNow();
            if (data.Leader != null && data.Leader.NodeId != thisNode && data.Leader.Expires > now) return false;

            data.Leader = new LeaderLease(thisNode, now.Add(LeadershipLease));
            return true;
        }, token);
    }

    public Task<bool> HasLeadershipLockAsync(CancellationToken token)
    {
        return _database.ReadAsync(
            data => data.Leader?.NodeId == thisNode && data.Leader.Expires > _clock.GetUtcNow(), token);
    }

    public Task ReleaseLeadershipLockAsync()
    {
        return _database.TransactAsync(data =>
        {
            if (data.Leader?.NodeId == thisNode) data.Leader = null;
        });
    }

    // ---- The nodes ----

    // The number is what goes into OwnerId. Never 0, and never one that was used before
    public Task<int> PersistAsync(WolverineNode node, CancellationToken cancellationToken)
    {
        return _database.TransactAsync(data =>
        {
            node.AssignedNodeNumber = ++data.LastNodeNumber;
            node.LastHealthCheck = _clock.GetUtcNow();

            save(data, node);
            return node.AssignedNodeNumber;
        }, cancellationToken);
    }

    // A node that was taken for dead, but was only slow, comes back with the number it had
    public Task ReregisterNodeAsync(WolverineNode node, CancellationToken cancellationToken)
    {
        node.LastHealthCheck = _clock.GetUtcNow();
        return _database.TransactAsync(data => save(data, node), cancellationToken);
    }

    private static void save(StoredData data, WolverineNode node)
    {
        data.Nodes.RemoveAll(x => x.NodeId == node.NodeId);
        data.Nodes.Add(node);
    }

    // The heart beat. False tells the node that the others have given up on it. Never insert it here
    public Task<bool> MarkHealthCheckAsync(WolverineNode node, CancellationToken cancellationToken)
    {
        return _database.TransactAsync(data =>
        {
            var existing = data.Nodes.FirstOrDefault(x => x.NodeId == node.NodeId);
            if (existing == null) return false;

            existing.LastHealthCheck = _clock.GetUtcNow();
            return true;
        }, cancellationToken);
    }

    // On shut down, or when the leader finds a node dead. Its agents and its messages become available to the others
    public Task DeleteAsync(Guid nodeId, int assignedNodeNumber)
    {
        return _database.TransactAsync(data =>
        {
            data.Nodes.RemoveAll(x => x.NodeId == nodeId);
            foreach (var uri in assignedTo(data, nodeId)) data.Assignments.Remove(uri.ToString());

            releaseOwnership(data, assignedNodeNumber);
        });
    }

    public Task<IReadOnlyList<WolverineNode>> LoadAllNodesAsync(CancellationToken cancellationToken)
    {
        return _database.ReadAsync(loadNodes, cancellationToken);
    }

    public Task<WolverineNode?> LoadNodeAsync(Guid nodeId, CancellationToken cancellationToken)
    {
        return _database.ReadAsync(data => loadNodes(data).FirstOrDefault(x => x.NodeId == nodeId), cancellationToken);
    }

    private static IReadOnlyList<WolverineNode> loadNodes(StoredData data)
    {
        foreach (var node in data.Nodes)
        {
            node.ActiveAgents.Clear();
            node.ActiveAgents.AddRange(assignedTo(data, node.NodeId));
        }

        return data.Nodes;
    }

    private static Uri[] assignedTo(StoredData data, Guid nodeId)
    {
        return data.Assignments.Where(x => x.Value == nodeId).Select(x => new Uri(x.Key)).ToArray();
    }

    public Task ClearAllAsync(CancellationToken cancellationToken)
    {
        return _database.TransactAsync(data =>
        {
            data.Nodes.Clear();
            data.Assignments.Clear();
        }, cancellationToken);
    }

    public Task OverwriteHealthCheckTimeAsync(Guid nodeId, DateTimeOffset lastHeartbeatTime)
    {
        return _database.TransactAsync(data =>
        {
            foreach (var node in data.Nodes.Where(x => x.NodeId == nodeId)) node.LastHealthCheck = lastHeartbeatTime;
        });
    }

    // ---- Which agent runs on which node ----

    public Task AssignAgentsAsync(Guid nodeId, IReadOnlyList<Uri> agents, CancellationToken cancellationToken)
    {
        return _database.TransactAsync(data =>
        {
            foreach (var agent in agents) data.Assignments[agent.ToString()] = nodeId;
        }, cancellationToken);
    }

    public Task AddAssignmentAsync(Guid nodeId, Uri agentUri, CancellationToken cancellationToken)
    {
        return AssignAgentsAsync(nodeId, [agentUri], cancellationToken);
    }

    // Unlike the two above, this one never takes an agent away from another node
    public Task<bool> TryClaimAssignmentAsync(Guid nodeId, Uri agentUri, CancellationToken cancellationToken)
    {
        return _database.TransactAsync(data =>
        {
            data.Assignments.TryAdd(agentUri.ToString(), nodeId);
            return data.Assignments[agentUri.ToString()] == nodeId;
        }, cancellationToken);
    }

    public Task RemoveAssignmentAsync(Guid nodeId, Uri agentUri, CancellationToken cancellationToken)
    {
        return _database.TransactAsync(data =>
        {
            // It may be running somewhere else by now
            if (data.Assignments.TryGetValue(agentUri.ToString(), out var owner) && owner == nodeId)
            {
                data.Assignments.Remove(agentUri.ToString());
            }
        }, cancellationToken);
    }

    public Task PersistAgentRestrictionsAsync(IReadOnlyList<AgentRestriction> restrictions,
        CancellationToken cancellationToken)
    {
        return _database.TransactAsync(data =>
        {
            foreach (var restriction in restrictions)
            {
                data.Restrictions.RemoveAll(x => x.Id == restriction.Id);
                if (restriction.Type != AgentRestrictionType.None) data.Restrictions.Add(restriction);
            }
        }, cancellationToken);
    }

    // All the leader needs to know to hand out the work
    public Task<NodeAgentState> LoadNodeAgentStateAsync(CancellationToken cancellationToken)
    {
        return _database.ReadAsync(
            data => new NodeAgentState(loadNodes(data), new AgentRestrictions([.. data.Restrictions])),
            cancellationToken);
    }

    // ---- A log of what happened in the cluster ----

    public Task LogRecordsAsync(params NodeRecord[] records)
    {
        return _database.TransactAsync(data => data.Records.AddRange(records));
    }

    public Task<IReadOnlyList<NodeRecord>> FetchRecentRecordsAsync(int count)
    {
        return _database.ReadAsync<IReadOnlyList<NodeRecord>>(data => data.Records.TakeLast(count).ToArray());
    }

    public Task DeleteOldNodeRecordsAsync(int retainCount)
    {
        return _database.TransactAsync(data => { data.Records = data.Records.TakeLast(retainCount).ToList(); });
    }

    // ---- IListenerStore: listeners that were added while the application was running ----

    public Task RegisterListenerAsync(Uri uri, CancellationToken cancellationToken = default)
    {
        return _database.TransactAsync(data =>
        {
            if (!data.Listeners.Contains(uri)) data.Listeners.Add(uri);
        }, cancellationToken);
    }

    public Task RemoveListenerAsync(Uri uri, CancellationToken cancellationToken = default)
    {
        return _database.TransactAsync(data => { data.Listeners.Remove(uri); }, cancellationToken);
    }

    public Task<IReadOnlyList<Uri>> AllListenersAsync(CancellationToken cancellationToken = default)
    {
        return _database.ReadAsync<IReadOnlyList<Uri>>(data => data.Listeners, cancellationToken);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/ExtendingWolverine/JsonFileMessageStore/JsonFileMessageStore.Nodes.cs#L7-L236' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_json_file_nodes' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Pay attention to:

* `PersistAsync()` gives out a **new number every time**, starting at 1. An old number may still be on messages that nobody has released yet.
* `MarkHealthCheckAsync()` must not bring back a node that was deleted. Its messages have been given to others.
* `TryAttainLeadershipLockAsync()` is called over and over, also by the node that is the leader already. That is what renews the lease. If your database has locks that disappear with
  the connection, such as the advisory locks of PostgreSQL, those are even better.

The nodes also need a way to talk to each other. Wolverine's own stores add a control endpoint that goes through the database when `Initialize()` is called. This sample
leaves that to the user, who can call `opts.UseTcpForControlEndpoint()`.

## Administration

<!-- snippet: sample_json_file_admin -->
<a id='snippet-sample_json_file_admin'></a>
```cs
public partial class JsonFileMessageStore : IMessageStoreAdmin
{
    // Create or update the tables. There is nothing to migrate in a file that comes into being when it is first written
    public Task MigrateAsync() => Task.CompletedTask;

    public Task CheckConnectivityAsync(CancellationToken token) => _database.ReadAsync(_ => true, token);

    // Messages only! The nodes stay
    public Task ClearAllAsync()
    {
        return _database.TransactAsync(data =>
        {
            data.Incoming.Clear();
            data.Outgoing.Clear();
            data.DeadLetters.Clear();
        });
    }

    public Task RebuildAsync() => ClearAllAsync();

    public Task DeleteAllHandledAsync()
    {
        return _database.TransactAsync(data =>
        {
            data.Incoming.RemoveAll(x => x.Status == EnvelopeStatus.Handled);
        });
    }

    public Task<PersistedCounts> FetchCountsAsync()
    {
        return _database.ReadAsync(data => new PersistedCounts
        {
            Incoming = data.Incoming.Count(x => x.Status == EnvelopeStatus.Incoming),
            Scheduled = data.Incoming.Count(x => x.Status == EnvelopeStatus.Scheduled),
            Handled = data.Incoming.Count(x => x.Status == EnvelopeStatus.Handled),
            Outgoing = data.Outgoing.Count,
            DeadLetter = data.DeadLetters.Count
        });
    }

    public Task<IReadOnlyList<Envelope>> AllIncomingAsync()
    {
        return _database.ReadAsync<IReadOnlyList<Envelope>>(
            data => data.Incoming.Select(x => x.ToEnvelope()).ToArray());
    }

    public Task<IReadOnlyList<Envelope>> AllOutgoingAsync()
    {
        return _database.ReadAsync<IReadOnlyList<Envelope>>(
            data => data.Outgoing.Select(x => x.ToEnvelope()).ToArray());
    }

    // Everybody lets go of everything. This is what a single node application starts with
    public Task ReleaseAllOwnershipAsync() => _database.TransactAsync(data => releaseOwnership(data, null));

    // One node does, when it shuts down
    public Task ReleaseAllOwnershipAsync(int ownerId)
    {
        return _database.TransactAsync(data => releaseOwnership(data, ownerId));
    }

    private static void releaseOwnership(StoredData data, int? ownerId)
    {
        foreach (var row in data.Incoming.Where(x => ownerId == null || x.OwnerId == ownerId))
        {
            row.OwnerId = TransportConstants.AnyNode;
        }

        foreach (var row in data.Outgoing.Where(x => ownerId == null || x.OwnerId == ownerId))
        {
            row.OwnerId = TransportConstants.AnyNode;
        }
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/ExtendingWolverine/JsonFileMessageStore/JsonFileMessageStore.Admin.cs#L8-L85' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_json_file_admin' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## The Durability Agent

So far, everything happened because Wolverine asked for it. The durability agent does the work that nobody asks for:

```mermaid
flowchart TD
    wait[Wait for ScheduledJobPollingTime] --> s1
    s1["1. Scheduled messages that are due<br/>Scheduled → Incoming, owned by this node, then enqueued"] --> s2
    s2["2. Replayable dead letters<br/>→ Incoming, owned by nobody"] --> s3
    s3["3. Incoming messages owned by nobody<br/>claimed, then given to their listener"] --> s4
    s4["4. Outgoing messages owned by nobody<br/>claimed, then given to their sending agent"] --> s5
    s5["5. Delete what has expired"] --> wait
```

<!-- snippet: sample_json_file_durability_agent -->
<a id='snippet-sample_json_file_durability_agent'></a>
```cs
/// <summary>
/// Everything about durable messaging that has to happen without anybody asking for it. Wolverine makes sure this runs
/// on exactly one node of the cluster, and starts it on another one when that node goes away
/// </summary>
public class JsonFileDurabilityAgent : IAgent
{
    private readonly IWolverineRuntime _runtime;
    private readonly JsonFileDatabase _database;
    private readonly JsonFileMessageStore _store;
    private readonly TimeProvider _clock;
    private readonly DurabilitySettings _settings;
    private readonly ILogger _logger;
    private readonly DurabilityHealthSignals _health;
    private readonly CancellationTokenSource _cancellation;
    private Task? _loop;

    public JsonFileDurabilityAgent(IWolverineRuntime runtime, JsonFileDatabase database, JsonFileMessageStore store,
        TimeProvider clock)
    {
        _runtime = runtime;
        _database = database;
        _store = store;
        _clock = clock;
        _settings = runtime.DurabilitySettings;
        _logger = runtime.LoggerFactory.CreateLogger<JsonFileDurabilityAgent>();
        _health = new DurabilityHealthSignals(_settings);
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(runtime.Cancellation);
        Uri = store.Uri;
    }

    public Uri Uri { get; }

    // Wolverine sets this one
    public AgentStatus Status { get; set; }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _loop = Task.Run(pollAsync, _cancellation.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _cancellation.CancelAsync();
        if (_loop == null) return;

        try
        {
            // Wait for the pass that is running, because another node may start this agent as soon as this returns
            await _loop.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task pollAsync()
    {
        await Task.Delay(_settings.ScheduledJobFirstExecution, _cancellation.Token);
        using var timer = new PeriodicTimer(_settings.ScheduledJobPollingTime);

        do
        {
            try
            {
                await runDueScheduledMessagesAsync();
                await returnReplayedDeadLettersAsync();
                await recoverIncomingAsync();
                await recoverOutgoingAsync();
                await deleteExpiredAsync();

                _health.RecordPollSuccess();
            }
            catch (Exception e) when (!_cancellation.IsCancellationRequested)
            {
                // Never let one bad pass be the last one
                _health.RecordPollFailure(e);
                _logger.LogError(e, "The durability agent for {Uri} failed, and will try again", Uri);
            }
        } while (await timer.WaitForNextTickAsync(_cancellation.Token));
    }

    // Step 1. Scheduled => Incoming, owned by this node because it is about to run them
    private async Task runDueScheduledMessagesAsync()
    {
        var now = _clock.GetUtcNow();

        var envelopes = await _database.TransactAsync(data =>
        {
            var due = data.Incoming
                .Where(x => x.Status == EnvelopeStatus.Scheduled && x.ExecutionTime <= now)
                .OrderBy(x => x.ExecutionTime)
                .Take(_settings.RecoveryBatchSize)
                .ToArray();

            foreach (var row in due)
            {
                row.Status = EnvelopeStatus.Incoming;
                row.OwnerId = _settings.AssignedNodeNumber;
            }

            return due.Select(x => x.ToEnvelope()).ToArray();
        }, _cancellation.Token);

        // After the commit, never before! This finds the listener or local queue each of them is meant for
        if (envelopes.Length > 0) await _runtime.EnqueueDirectlyAsync(envelopes);
    }

    // Step 2. Dead letters somebody marked as replayable go back to the inbox, for step 3 to find
    private Task returnReplayedDeadLettersAsync()
    {
        return _database.TransactAsync(data =>
        {
            foreach (var letter in data.DeadLetters.Where(x => x.Replayable).ToArray())
            {
                var envelope = letter.ToDeadLetter().Envelope;

                data.DeadLetters.Remove(letter);
                data.Incoming.RemoveAll(x => x.Key == letter.Key);
                data.Incoming.Add(new IncomingRow
                {
                    Key = letter.Key,
                    EnvelopeId = letter.EnvelopeId,
                    Status = EnvelopeStatus.Incoming,
                    OwnerId = TransportConstants.AnyNode,
                    Attempts = 0, // A fresh start for the error policies
                    MessageType = envelope.MessageType,
                    GroupId = envelope.StoredGroupId,
                    ReceivedAt = envelope.Destination,
                    Body = letter.Body
                });
            }
        }, _cancellation.Token);
    }

    // Step 3. Messages that were received, but whose node went away before it could handle them
    private async Task recoverIncomingAsync()
    {
        var counts = await _database.ReadAsync(data => data.Incoming
            .Where(x => x.Status == EnvelopeStatus.Incoming && x.OwnerId == TransportConstants.AnyNode)
            .Where(x => x.ReceivedAt != null)
            .GroupBy(x => x.ReceivedAt!)
            .Select(g => new IncomingCount(g.Key, g.Count()))
            .ToArray(), _cancellation.Token);

        foreach (var count in counts)
        {
            // A listener that runs on one node only does this for itself, on the node where it is
            if (_runtime.Endpoints.ListenerOwnsItsInboxRecovery(count.Destination)) continue;

            // Not every node has every listener, and a listener can be paused or have too much to do already
            var circuit = _runtime.Endpoints.FindListenerCircuit(count.Destination);
            if (circuit?.Status != ListeningStatus.Accepting) continue;

            // Load a page, claim it with TryClaimIncomingAsync(), enqueue it, and so on for as long as there is room
            var command = new RecoverIncomingMessagesCommand(_store, count, circuit, _settings, _logger);
            await command.ExecuteAsync(_runtime, _cancellation.Token);
        }
    }

    // Step 4. Messages that were published, but whose node went away before it could send them
    private async Task recoverOutgoingAsync()
    {
        var destinations = await _database.ReadAsync(data => data.Outgoing
            .Where(x => x.OwnerId == TransportConstants.AnyNode && x.Destination != null)
            .Select(x => x.Destination!)
            .Distinct()
            .ToArray(), _cancellation.Token);

        foreach (var destination in destinations)
        {
            var sender = _runtime.Endpoints.GetOrBuildSendingAgent(destination);
            if (sender.Latched) continue; // The broker is down

            var command = new RecoverOutgoingMessagesCommand(sender, _store, _logger);
            await command.ExecuteAsync(_runtime, _cancellation.Token);
        }
    }

    // Step 5. Keep it from growing forever
    private Task deleteExpiredAsync()
    {
        var now = _clock.GetUtcNow();

        return _database.TransactAsync(data =>
        {
            data.Incoming.RemoveAll(x => x.Status == EnvelopeStatus.Handled && x.KeepUntil <= now);

            if (_settings.DeadLetterQueueExpirationEnabled)
            {
                data.DeadLetters.RemoveAll(x => x.ExpirationTime <= now);
            }
        }, _cancellation.Token);
    }

    // For the application's health checks
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        var counts = Status == AgentStatus.Running ? await _store.FetchCountsAsync() : null;
        return _health.Evaluate(Status, Uri, counts, _clock.GetUtcNow());
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/ExtendingWolverine/JsonFileMessageStore/JsonFileDurabilityAgent.cs#L13-L219' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_json_file_durability_agent' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Wolverine sees to it that this runs on one node at a time. Still, don't depend on it: when a node is slow instead of dead, two of them can overlap for a while. That is why
each step claims its messages before it does anything with them.

::: tip
A real store should do these jobs with separate queries, and preferably in separate loops, so that a large recovery doesn't hold up scheduled messages.
:::

## Registration

<!-- snippet: sample_json_file_persistence_extensions -->
<a id='snippet-sample_json_file_persistence_extensions'></a>
```cs
public static class JsonFilePersistenceExtensions
{
    /// <summary>
    /// Keep Wolverine's durable inbox, outbox and node information in a JSON file. An example, not for production!
    /// </summary>
    public static WolverineOptions PersistMessagesWithJsonFile(this WolverineOptions options, string path)
    {
        options.Services.AddSingleton(new JsonFileDatabase(path));

        // This is all it takes. Wolverine uses whichever IMessageStore it finds
        options.Services.AddSingleton<IMessageStore, JsonFileMessageStore>();

        return options;
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/ExtendingWolverine/JsonFileMessageStore/JsonFilePersistenceExtensions.cs#L7-L25' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_json_file_persistence_extensions' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Transactional Middleware

With what we have now, durable endpoints work and survive crashes. But the store writes outgoing messages in a transaction of its own, not in the one of the
message handler. If your users keep their *own* data in this database too, they will want both in one transaction. That is the
[transactional outbox](/guide/durability/) at its best, and it needs two more things:

* An `IEnvelopeTransaction`, which writes envelopes with the user's session or connection
* An `IPersistenceFrameProvider`, which generates the code around a handler that opens the session, enlists the `MessageContext` in the transaction, commits, and flushes the messages. It is also how
  Wolverine loads and stores [sagas](/guide/durability/sagas) and entities. Register it with `opts.CodeGeneration.InsertFirstPersistenceStrategy<T>()`

```mermaid
sequenceDiagram
    participant G as Generated code
    participant S as Session
    participant C as MessageContext
    participant T as IEnvelopeTransaction
    participant H as Your handler

    G->>S: Open
    G->>C: EnlistInOutbox(transaction)
    G->>H: Handle(message, session)
    H->>S: Store something
    H-->>G: Cascading messages
    G->>C: Publish them
    C->>T: PersistOutgoingAsync()
    T->>S: Store the envelopes too
    G->>S: Commit everything
    G->>C: FlushOutgoingMessagesAsync()
    Note over C: Only now the messages are sent
```

The [RavenDb integration](https://github.com/JasperFx/wolverine/tree/main/src/Persistence/Wolverine.RavenDb/Internals) is the most compact example. See `RavenDbEnvelopeTransaction` and
`RavenDbPersistenceFrameProvider`.

## Testing It

As with transports, `Wolverine.ComplianceTests` in Wolverine's source code has the tests, and you provide the host:

<!-- snippet: sample_json_file_message_store_compliance -->
<a id='snippet-sample_json_file_message_store_compliance'></a>
```cs
public class json_file_message_store_compliance : MessageStoreCompliance, IDisposable
{
    private readonly JsonFileStorage _storage = new();

    // Otherwise the tests for some of the batched operations are skipped
    protected override bool runsInboxBatchCompliance => true;

    // This store keeps no actor registry, so the actors_* tests are skipped for it
    public override bool SupportsActorRegistry => false;

    protected virtual MessageIdentity Identity => MessageIdentity.IdOnly;

    public override Task<IHost> BuildCleanHost()
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.MessageIdentity = Identity;

                opts.PersistMessagesWithJsonFile(_storage.FilePath);

                opts.ListenAtPort(PortFinder.GetAvailablePort()).UseDurableInbox();
            }).StartAsync();
    }

    public void Dispose() => _storage.Dispose();
}

// And everything again with the other way to identify a message
public class json_file_message_store_compliance_with_id_and_destination : json_file_message_store_compliance
{
    protected override MessageIdentity Identity => MessageIdentity.IdAndDestination;
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/ExtendingWolverine/ExtendingWolverine.Tests/json_file_message_store_compliance.cs#L16-L53' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_json_file_message_store_compliance' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

There is a suite for each part:

| Suite | Covers |
|-------|--------|
| `MessageStoreCompliance` | The inbox, outbox, administration and dead letters |
| `NodePersistenceCompliance` | Nodes, assignments and restrictions |
| `DeadLetterAdminCompliance`, `DeadLetterFailureGroupCompliance` | Queries and operations on dead letters |
| `ScheduledMessageQueryCompliance`, `ScheduledMessageCancellationCompliance` | Managing scheduled messages |
| `ScheduledJobCompliance` | Running scheduled messages |
| `OutboxRecoveryOwnershipCompliance` | Nodes that compete for the same outgoing messages |

### A store without actors <Badge type="tip" text="7.5" />

`MessageStoreCompliance` also holds the `actors_*` tests, the contract of the actor registry and reminders (`IActorStore`) that
[actors](/guide/durability/actors) keep in the main message store. Every message store Wolverine ships keeps one, so those tests
run by default. If your store does not support actors, as the JSON file store above does not, override `SupportsActorRegistry`
to `false`, and every `actors_*` test is reported as skipped for your store instead of failing:

```cs
public override bool SupportsActorRegistry => false;
```

Leave it at `true` once your store implements `IMessageStore.Actors`, and turn the registry on in `BuildCleanHost()` with
`opts.EnableActorStoreForCompliance()`.

They can't know how your store behaves when something crashes. For that, put rows in the store that belong to a node that doesn't exist any more, start a host, and see
that it finishes the work. [surviving_a_restart.cs](https://github.com/JasperFx/wolverine/blob/main/src/Samples/ExtendingWolverine/ExtendingWolverine.Tests/surviving_a_restart.cs) does this for received, published
and scheduled messages, and for an agent that moves to another node.

## What This Example Leaves Out

* **Multi-tenancy and ancillary stores.** This store can only be the main store of an application. Supporting several in one application needs access to members of
  Wolverine that are internal today.
* **Optional services** that `IMessageStore` has a "not supported" default for: `Deduplication`, `RecurringMessages`, `Actors` and `NativeScheduledMessages`.
* **Metrics.** Wolverine's own stores publish the number of stored messages through `PersistenceMetrics`.
* **Performance.** Batch your writes, and index the status, the owner and the execution time of messages.
