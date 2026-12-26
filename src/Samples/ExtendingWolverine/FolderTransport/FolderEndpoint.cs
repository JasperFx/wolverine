using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace FolderTransport;

#region sample_folder_endpoint

public class FolderEndpoint : Endpoint, IBrokerQueue, ISupportIdleDelay
{
    private readonly FolderTransport _transport;

    public FolderEndpoint(string queueName, FolderTransport transport, EndpointRole role = EndpointRole.Application)
        : base(new Uri($"{FolderTransport.ProtocolName}://{queueName}"), role)
    {
        _transport = transport;
        QueueName = queueName;
        EndpointName = queueName;
        BrokerRole = "queue";
    }

    public string QueueName { get; }

    // Resolved late, because UseFolderTransport() may come after the endpoint was mentioned
    public FolderQueue Queue => new(Path.Combine(_transport.RootDirectory, QueueName));

    // What users can configure. See FolderListenerConfiguration
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(5);
    public bool DeadLetterQueueEnabled { get; set; } = true;
    public TimeSpan? IdleDelay { get; set; }

    // ---- At run time ----

    public override ValueTask<IListener> BuildListenerAsync(IWolverineRuntime runtime, IReceiver receiver)
    {
        return ValueTask.FromResult<IListener>(new FolderListener(this, runtime, receiver));
    }

    protected override ISender CreateSender(IWolverineRuntime runtime)
    {
        // Wolverine can be asked to send to an address it first hears of after start up
        if (_transport.AutoProvision) Queue.Create();

        return new FolderSender(Uri, Queue, runtime.Services.GetRequiredService<TimeProvider>());
    }

    // ---- What the transport is capable of ----

    // Every delivery is settled on its own and in any order, which is what EndpointMode.NativeAck asks for...
    protected override bool supportsNativeAck => true;

    // ...and an unsettled delivery comes back when its lease expires, so FolderListener implements ISupportLeaseRenewal
    protected override bool holdsExpiringLease => true;

    public override DeadLetterStorageMode DeadLetterStorage =>
        DeadLetterQueueEnabled ? DeadLetterStorageMode.Native : DeadLetterStorageMode.Durable;

    // ---- Declaring the queue on the broker ----

    // At application start up
    public override async ValueTask InitializeAsync(ILogger logger)
    {
        // The reply queue belongs to Wolverine, so it is created whether or not the user asked for AutoProvision()
        if (_transport.AutoProvision || Role == EndpointRole.System) await SetupAsync(logger);
        if (_transport.AutoPurgeAllQueues) await PurgeAsync(logger);
    }

    // The rest is for "dotnet run -- resources" and AddResourceSetupOnStartup()
    public ValueTask<bool> CheckAsync() => ValueTask.FromResult(Queue.Exists());

    public ValueTask SetupAsync(ILogger logger)
    {
        Queue.Create();
        return ValueTask.CompletedTask;
    }

    public ValueTask TeardownAsync(ILogger logger)
    {
        Queue.Delete();
        return ValueTask.CompletedTask;
    }

    public ValueTask PurgeAsync(ILogger logger)
    {
        Queue.Purge();
        return ValueTask.CompletedTask;
    }

    public ValueTask<Dictionary<string, string>> GetAttributesAsync()
    {
        return ValueTask.FromResult(new Dictionary<string, string>
        {
            { "name", QueueName },
            { "count", Queue.CountReady().ToString() },
            { "errors", Queue.CountErrors().ToString() }
        });
    }
}

#endregion
