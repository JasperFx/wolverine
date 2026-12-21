using Microsoft.Azure.Cosmos;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.CosmosDb.Internals;
using Wolverine.Transports;

namespace CosmosDbTests;

/// <summary>
/// GH-COSMOS-ETAG. Every change to an inbox document read it, changed the copy, and replaced the document with the copy
/// unconditionally. A mark as Handled from another node that landed in between was overwritten: a late retry booking
/// put a message that had already completed back to Scheduled (the GH-4216 guard looks at the copy it read, not at the
/// document it replaces), and a release of a dead node's documents put it back to Incoming. Either way the message ran
/// again. PostgreSQL makes the same change in one statement whose <c>WHERE</c> sees the committed row. The replace is
/// now conditional on the ETag that was read, and read again when the document changed in between.
/// </summary>
[Collection("cosmosdb")]
public class inbox_updates_do_not_overwrite_a_concurrent_mark : IAsyncLifetime
{
    private readonly AppFixture _fixture;
    private CosmosClient theInterceptedClient = null!;
    private MarkHandledBeforeTheFirstReplace theInterceptor = null!;
    private CosmosDbMessageStore theStore = null!;

    public inbox_updates_do_not_overwrite_a_concurrent_mark(AppFixture fixture)
    {
        _fixture = fixture;
    }

    public async ValueTask InitializeAsync()
    {
        await _fixture.ClearAll();

        theInterceptor = new MarkHandledBeforeTheFirstReplace(_fixture);
        theInterceptedClient = AppFixture.BuildClient(theInterceptor);
        var container = theInterceptedClient.GetContainer(AppFixture.DatabaseName, DocumentTypes.ContainerName);
        theStore = new CosmosDbMessageStore(theInterceptedClient, AppFixture.DatabaseName, container,
            new WolverineOptions());
    }

    public ValueTask DisposeAsync()
    {
        theInterceptedClient.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task<Envelope> storeIncomingAsync()
    {
        var envelope = ObjectMother.Envelope();
        envelope.Status = EnvelopeStatus.Incoming;
        envelope.OwnerId = 3;
        await _fixture.BuildMessageStore().Inbox.StoreIncomingAsync(envelope);

        theInterceptor.Watch(theStore.IdentityFor(envelope), theStore.IncomingPartitionKeyFor(envelope));
        return envelope;
    }

    private async Task<EnvelopeStatus> statusOfAsync(Envelope envelope)
    {
        var stored = (await _fixture.BuildMessageStore().Admin.AllIncomingAsync()).Single(x => x.Id == envelope.Id);
        return stored.Status;
    }

    [Fact]
    public async Task a_retry_booked_as_the_message_completes_elsewhere_does_not_resurrect_it()
    {
        var envelope = await storeIncomingAsync();
        envelope.ScheduledTime = DateTimeOffset.UtcNow.AddMinutes(5);

        await theStore.Inbox.ScheduleExecutionAsync(envelope);

        theInterceptor.Interfered.ShouldBeTrue();
        (await statusOfAsync(envelope)).ShouldBe(EnvelopeStatus.Handled,
            "The retry booking overwrote the Handled document, so the message runs again");
    }

    [Fact]
    public async Task releasing_a_dead_nodes_document_does_not_resurrect_a_handled_message()
    {
        var envelope = await storeIncomingAsync();

        await theStore.ReassignIncomingAsync(TransportConstants.AnyNode, [envelope]);

        theInterceptor.Interfered.ShouldBeTrue();
        (await statusOfAsync(envelope)).ShouldBe(EnvelopeStatus.Handled,
            "The release overwrote the Handled document, so recovery runs the message again");
    }

    [Fact]
    public async Task releasing_a_listeners_documents_does_not_resurrect_a_handled_message()
    {
        var envelope = await storeIncomingAsync();

        await theStore.Inbox.ReleaseIncomingAsync(3, envelope.Destination!);

        theInterceptor.Interfered.ShouldBeTrue();
        (await statusOfAsync(envelope)).ShouldBe(EnvelopeStatus.Handled,
            "The release overwrote the Handled document, so recovery runs the message again");
    }
}

/// <summary>
/// Marks the watched inbox document Handled, through the fixture's own client, just before the store's first replace
/// of it reaches the emulator: the mark of another node landing between the store's read and its write
/// </summary>
internal class MarkHandledBeforeTheFirstReplace(AppFixture fixture) : RequestHandler
{
    private string? _id;
    private string? _partitionKey;

    public bool Interfered { get; private set; }

    public void Watch(string id, string partitionKey)
    {
        _id = id;
        _partitionKey = partitionKey;
    }

    public override async Task<ResponseMessage> SendAsync(RequestMessage request, CancellationToken cancellationToken)
    {
        if (!Interfered && _id != null && request.Method == HttpMethod.Put &&
            request.RequestUri?.OriginalString.EndsWith("/docs/" + Uri.EscapeDataString(_id), StringComparison.Ordinal) == true)
        {
            Interfered = true;

            var partition = new PartitionKey(_partitionKey);
            var current = (await fixture.Container.ReadItemAsync<IncomingMessage>(_id, partition,
                cancellationToken: cancellationToken)).Resource;
            current.Status = EnvelopeStatus.Handled;
            current.OwnerId = TransportConstants.AnyNode;
            await fixture.Container.ReplaceItemAsync(current, _id, partition, cancellationToken: cancellationToken);
        }

        return await base.SendAsync(request, cancellationToken);
    }
}
