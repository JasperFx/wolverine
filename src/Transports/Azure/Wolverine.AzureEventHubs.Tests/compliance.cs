using Azure.Storage.Blobs;
using IntegrationTests;
using JasperFx.Resources;
using Wolverine.ComplianceTests.Compliance;
using Xunit;

namespace Wolverine.AzureEventHubs.Tests;

internal static class Checkpoints
{
    /// <summary>
    /// A container of its own per test. The hubs are shared and never emptied, so with a container that has no
    /// checkpoints a listener begins at the end of the hub and sees nothing of the tests before it
    /// </summary>
    public static BlobContainerClient NewContainer()
    {
        return new BlobContainerClient(Servers.AzureEventHubsCheckpointConnectionString, "test-" + Guid.NewGuid().ToString("N"));
    }
}

public class BufferedComplianceFixture : TransportComplianceFixture, IAsyncLifetime
{
    private readonly BlobContainerClient _checkpoints = Checkpoints.NewContainer();

    public BufferedComplianceFixture() : base(AzureEventHubsEndpointUri.Hub("hub5"), 60)
    {
        ExpectsTransportHealthCheck = true;
    }

    public async ValueTask InitializeAsync()
    {
        await ReceiverIs(opts =>
        {
            opts.UseAzureEventHubs(Servers.AzureEventHubsConnectionString).CheckpointToBlobStorage(_checkpoints)
                .AutoProvision();
            opts.ListenToAzureEventHub("hub5").Named("receiver").BufferedInMemory();
            opts.Services.AddResourceSetupOnStartup();
        });

        await SenderIs(opts =>
        {
            opts.UseAzureEventHubs(Servers.AzureEventHubsConnectionString).CheckpointToBlobStorage(_checkpoints)
                .AutoProvision();
            opts.ListenToAzureEventHub("hub6").UseForReplies();
            opts.PublishAllMessages().ToAzureEventHub("hub5").BufferedInMemory();
            opts.Services.AddResourceSetupOnStartup();
        });
    }

    protected override Task AfterDisposeAsync() => _checkpoints.DeleteIfExistsAsync();
}

public class BufferedSendingAndReceivingCompliance : TransportCompliance<BufferedComplianceFixture>;

public class BufferedComplianceWithDeadLetterHubFixture : TransportComplianceFixture, IAsyncLifetime
{
    private readonly BlobContainerClient _checkpoints = Checkpoints.NewContainer();

    public BufferedComplianceWithDeadLetterHubFixture() : base(AzureEventHubsEndpointUri.Hub("hub5"), 60)
    {
        ExpectsTransportHealthCheck = true;
    }

    public async ValueTask InitializeAsync()
    {
        await ReceiverIs(opts =>
        {
            opts.UseAzureEventHubs(Servers.AzureEventHubsConnectionString).CheckpointToBlobStorage(_checkpoints)
                .DeadLetterHubName("hub8").AutoProvision();
            opts.ListenToAzureEventHub("hub5").Named("receiver").BufferedInMemory().EnableNativeDeadLetterQueue();
            opts.Services.AddResourceSetupOnStartup();
        });

        await SenderIs(opts =>
        {
            opts.UseAzureEventHubs(Servers.AzureEventHubsConnectionString).CheckpointToBlobStorage(_checkpoints)
                .AutoProvision();
            opts.ListenToAzureEventHub("hub6").UseForReplies();
            opts.PublishAllMessages().ToAzureEventHub("hub5").BufferedInMemory();
            opts.Services.AddResourceSetupOnStartup();
        });
    }

    protected override Task AfterDisposeAsync() => _checkpoints.DeleteIfExistsAsync();
}

public class BufferedSendingAndReceivingWithDeadLetterHubCompliance
    : TransportCompliance<BufferedComplianceWithDeadLetterHubFixture>;

public class InlineComplianceFixture : TransportComplianceFixture, IAsyncLifetime
{
    private readonly BlobContainerClient _checkpoints = Checkpoints.NewContainer();

    public InlineComplianceFixture() : base(AzureEventHubsEndpointUri.Hub("hub5"), 60)
    {
        ExpectsTransportHealthCheck = true;
    }

    public async ValueTask InitializeAsync()
    {
        await ReceiverIs(opts =>
        {
            opts.UseAzureEventHubs(Servers.AzureEventHubsConnectionString).CheckpointToBlobStorage(_checkpoints)
                .AutoProvision();
            opts.ListenToAzureEventHub("hub5").Named("receiver").ProcessInline();
            opts.Services.AddResourceSetupOnStartup();
        });

        await SenderIs(opts =>
        {
            opts.UseAzureEventHubs(Servers.AzureEventHubsConnectionString).CheckpointToBlobStorage(_checkpoints)
                .AutoProvision();
            opts.ListenToAzureEventHub("hub6").ProcessInline().UseForReplies();
            opts.PublishAllMessages().ToAzureEventHub("hub5").SendInline();
            opts.Services.AddResourceSetupOnStartup();
        });
    }

    protected override Task AfterDisposeAsync() => _checkpoints.DeleteIfExistsAsync();
}

public class InlineSendingAndReceivingCompliance : TransportCompliance<InlineComplianceFixture>;
