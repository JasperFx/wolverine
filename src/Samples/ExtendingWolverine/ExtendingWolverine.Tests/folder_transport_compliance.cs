using FolderTransport;
using JsonFileMessageStore;
using Wolverine.ComplianceTests.Compliance;
using Xunit;

namespace ExtendingWolverine.Tests;

#region sample_folder_transport_compliance

public class InlineFolderFixture : TransportComplianceFixture, IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"folders-{Guid.NewGuid():N}");

    public InlineFolderFixture() : base(new Uri("folder://receiver"), 30)
    {
        ExpectsTransportHealthCheck = true;
    }

    public async ValueTask InitializeAsync()
    {
        await ReceiverIs(opts =>
        {
            opts.UseFolderTransport(_root).AutoProvision();
            opts.ListenToFolder("receiver").ProcessInline();
        });

        await SenderIs(opts =>
        {
            opts.UseFolderTransport(_root).AutoProvision();
            opts.PublishAllMessages().ToFolder("receiver").SendInline();
        });
    }

    // Not a "new DisposeAsync()", which nothing would ever call
    protected override Task AfterDisposeAsync()
    {
        Directory.Delete(_root, true);
        return Task.CompletedTask;
    }
}

// This one line brings in all of the tests
public class inline_folder_compliance : TransportCompliance<InlineFolderFixture>;

#endregion

// The same again for the other endpoint modes
public abstract class FolderFixture : TransportComplianceFixture, IAsyncLifetime
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"folders-{Guid.NewGuid():N}");
    private readonly JsonFileStorage _receiverStorage = new();
    private readonly JsonFileStorage _senderStorage = new();

    protected FolderFixture() : base(new Uri("folder://receiver"), 30)
    {
        ExpectsTransportHealthCheck = true;
    }

    protected bool IsDurable { get; init; }
    protected abstract void configureListener(FolderListenerConfiguration listener);
    protected abstract void configureSubscriber(FolderSubscriberConfiguration subscriber);

    public async ValueTask InitializeAsync()
    {
        await ReceiverIs(opts =>
        {
            opts.UseFolderTransport(_root).AutoProvision();
            configureListener(opts.ListenToFolder("receiver"));
            if (IsDurable) opts.PersistMessagesWithJsonFile(_receiverStorage.FilePath);
        });

        await SenderIs(opts =>
        {
            opts.UseFolderTransport(_root).AutoProvision();
            configureSubscriber(opts.PublishAllMessages().ToFolder("receiver"));
            if (IsDurable) opts.PersistMessagesWithJsonFile(_senderStorage.FilePath);
        });
    }

    protected override Task AfterDisposeAsync()
    {
        _receiverStorage.Dispose();
        _senderStorage.Dispose();
        Directory.Delete(_root, true);
        return Task.CompletedTask;
    }
}

public class BufferedFolderFixture : FolderFixture
{
    protected override void configureListener(FolderListenerConfiguration listener) => listener.BufferedInMemory();
    protected override void configureSubscriber(FolderSubscriberConfiguration subscriber) => subscriber.BufferedInMemory();
}

public class buffered_folder_compliance : TransportCompliance<BufferedFolderFixture>;

public class NativeAckFolderFixture : FolderFixture
{
    protected override void configureListener(FolderListenerConfiguration listener) =>
        listener.ProcessInParallelWithNativeAcks();

    protected override void configureSubscriber(FolderSubscriberConfiguration subscriber) => subscriber.SendInline();
}

public class native_ack_folder_compliance : TransportCompliance<NativeAckFolderFixture>;

// Both samples at once: the folder transport, with the JSON file as its inbox and outbox
public class DurableFolderFixture : FolderFixture
{
    public DurableFolderFixture() => IsDurable = true;

    protected override void configureListener(FolderListenerConfiguration listener) => listener.UseDurableInbox();
    protected override void configureSubscriber(FolderSubscriberConfiguration subscriber) => subscriber.UseDurableOutbox();
}

public class durable_folder_compliance : TransportCompliance<DurableFolderFixture>;
