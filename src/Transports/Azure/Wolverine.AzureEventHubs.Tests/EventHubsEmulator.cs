using System.Runtime.CompilerServices;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Networks;
using Microsoft.Extensions.Logging.Abstractions;
using Testcontainers.Azurite;
using Testcontainers.EventHubs;

namespace Wolverine.AzureEventHubs.Tests;

/// <summary>
/// Starts the Event Hubs emulator, with an Azurite of its own, through Testcontainers, and points
/// <see cref="IntegrationTests.Servers.AzureEventHubsConnectionString" /> and
/// <see cref="IntegrationTests.Servers.AzureEventHubsCheckpointConnectionString" /> at them.
///
/// <para>An emulator that is already running wins: set WOLVERINE_AZURE_EVENT_HUBS (or
/// ConnectionStrings__azureeventhubs), and WOLVERINE_AZURE_EVENT_HUBS_CHECKPOINTS for its Azurite, and nothing is
/// started. Same shape as the MQTT suite's MosquittoContainerFixture.</para>
/// </summary>
internal static class EventHubsEmulator
{
    private const string ConnectionVariable = "WOLVERINE_AZURE_EVENT_HUBS";
    private const string ConnectionStringVariable = "ConnectionStrings__azureeventhubs";
    private const string CheckpointVariable = "WOLVERINE_AZURE_EVENT_HUBS_CHECKPOINTS";
    private const string CheckpointConnectionStringVariable = "ConnectionStrings__azureeventhubscheckpoints";

    private const string EmulatorImage = "mcr.microsoft.com/azure-messaging/eventhubs-emulator:2.2.1";

    // The emulator needs tables as well as blobs, and the Event Hubs SDK asks for newer storage API versions than
    // Azurite knows unless it skips the check
    private const string AzuriteImage = "mcr.microsoft.com/azure-storage/azurite:3.36.0";
    private const string AzuriteAlias = "eventhubs-azurite";

    /// <summary>
    /// The emulator allows at most 10 hubs, and has only the hubs and consumer groups it is started with. The tests
    /// share hub1 to hub10, each with 4 partitions and the groups group1 to group4 besides $Default
    /// </summary>
    internal const int HubCount = 10;

    internal const int PartitionCount = 4;
    internal static readonly string[] ConsumerGroups = ["group1", "group2", "group3", "group4"];

    private static INetwork? _network;
    private static AzuriteContainer? _azurite;
    private static EventHubsContainer? _emulator;

    [ModuleInitializer]
    internal static void Initialize()
    {
        // Runs before Main, so before Servers reads these variables into its static fields
        if (isSet(ConnectionVariable) || isSet(ConnectionStringVariable)) return;

        // Testcontainers' default logger writes to the console. Under xUnit v3 the test project is an executable
        // that speaks JSON to the runner over stdout, and a module initializer runs before xUnit has redirected
        // Console.Out, so every builder gets the null logger
        _network = new NetworkBuilder().WithLogger(NullLogger.Instance).Build();

        _azurite = new AzuriteBuilder(AzuriteImage)
            .WithCommand("--skipApiVersionCheck")
            .WithNetwork(_network)
            .WithNetworkAliases(AzuriteAlias)
            .WithLogger(NullLogger.Instance)
            .Build();

        var configuration = EventHubsServiceConfiguration.Create();
        for (var i = 1; i <= HubCount; i++)
        {
            configuration = configuration.WithEntity($"hub{i}", PartitionCount, ConsumerGroups);
        }

        _emulator = new EventHubsBuilder(EmulatorImage)
            .WithAcceptLicenseAgreement(true)
            .WithAzuriteContainer(_network, _azurite, AzuriteAlias)
            .WithConfigurationBuilder(configuration)
            .WithLogger(NullLogger.Instance)
            .Build();

#pragma warning disable VSTHRD002 // Avoid problematic synchronous waits: a module initializer cannot be async
        // Starting the emulator starts the Azurite it depends on
        _emulator.StartAsync().GetAwaiter().GetResult();
#pragma warning restore VSTHRD002

        AppDomain.CurrentDomain.ProcessExit += (_, _) => shutdown();

        Environment.SetEnvironmentVariable(ConnectionVariable, _emulator.GetConnectionString());
        if (!isSet(CheckpointVariable) && !isSet(CheckpointConnectionStringVariable))
        {
            Environment.SetEnvironmentVariable(CheckpointVariable, _azurite.GetConnectionString());
        }
    }

    private static bool isSet(string variable)
    {
        return !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variable));
    }

    /// <summary>
    /// Stops the containers on a graceful exit. Testcontainers' Ryuk reaper normally does it, but it is not always
    /// running (ryuk.disabled=true is a common local setting), and every test process starts containers of its own
    /// </summary>
    private static void shutdown()
    {
#pragma warning disable VSTHRD002 // Avoid problematic synchronous waits
        Interlocked.Exchange(ref _emulator, null)?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Interlocked.Exchange(ref _azurite, null)?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Interlocked.Exchange(ref _network, null)?.DisposeAsync().AsTask().GetAwaiter().GetResult();
#pragma warning restore VSTHRD002
    }
}
