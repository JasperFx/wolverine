using FolderTransport;
using JasperFx.Core;
using JsonFileMessageStore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Tcp;
using Xunit;

namespace ExtendingWolverine.Tests;

/// <summary>
/// What a message store is for: whatever was in it when a node went away is finished by the next one
/// </summary>
public class surviving_a_restart : IDisposable
{
    private readonly JsonFileStorage _storage = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"folders-{Guid.NewGuid():N}");
    private readonly ShipmentLog _log = new();

    public void Dispose()
    {
        _storage.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private JsonFileDatabase database => new(_storage.FilePath);

    private Task<IHost> startAsync(Action<WolverineOptions>? configure = null)
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                #region sample_using_folder_transport_and_json_file_store

                opts.PersistMessagesWithJsonFile(_storage.FilePath);

                opts.UseFolderTransport(_root).AutoProvision();
                opts.ListenToFolder("shipments").UseDurableInbox();
                opts.PublishMessage<ShipOrder>().ToFolder("shipments").UseDurableOutbox();

                #endregion

                opts.Discovery.DisableConventionalDiscovery().IncludeType<ShipOrderHandler>();
                opts.Services.AddSingleton(_log);
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobFirstExecution = 100.Milliseconds();
                opts.Durability.ScheduledJobPollingTime = 200.Milliseconds();
                configure?.Invoke(opts);
            }).StartAsync();
    }

    // Take real rows of a real host, and put them back as if the host had died instead of finishing them
    private async Task<Envelope> captureAsync(string name, Uri destination)
    {
        using var host = await startAsync();
        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();

        var envelope = runtime.RoutingFor(typeof(ShipOrder)).RouteForPublish(new ShipOrder(name), null).Single();
        envelope.Data = envelope.Serializer!.Write(envelope);
        envelope.Destination = destination;
        await host.StopAsync();
        return envelope;
    }

    [Fact]
    public async Task finishes_received_messages()
    {
        var envelope = await captureAsync("received", new Uri("folder://shipments"));
        envelope.Status = EnvelopeStatus.Incoming;
        envelope.OwnerId = 77;
        await buildStore().Inbox.StoreIncomingAsync(envelope);

        using var host = await startAsync();
        await _log.WaitForAsync("received");
        await eventuallyAsync(data => data.Incoming.Single().Status == EnvelopeStatus.Handled);
    }

    [Fact]
    public async Task sends_published_messages()
    {
        var envelope = await captureAsync("published", new Uri("folder://shipments"));
        await buildStore().Outbox.StoreOutgoingAsync(envelope, 77);

        using var host = await startAsync();
        await _log.WaitForAsync("published");
        await eventuallyAsync(data => data.Outgoing.Count == 0);
    }

    [Fact]
    public async Task runs_scheduled_messages()
    {
        var envelope = await captureAsync("scheduled", new Uri("folder://shipments"));
        envelope.Status = EnvelopeStatus.Scheduled;
        envelope.ScheduledTime = DateTimeOffset.UtcNow.AddSeconds(1);
        await buildStore().Inbox.StoreIncomingAsync(envelope);

        using var host = await startAsync();
        await _log.WaitForAsync("scheduled");
        DateTimeOffset.UtcNow.ShouldBeGreaterThanOrEqualTo(envelope.ScheduledTime.Value);
    }

    [Fact]
    public async Task replays_dead_letters()
    {
        var token = TestContext.Current.CancellationToken;
        using var host = await startAsync(opts => opts.ListenToFolder("shipments").DisableDeadLetterQueueing());
        _log.Fails = true;

        await host.MessageBus().PublishAsync(new ShipOrder("repaired"));
        await eventuallyAsync(data => data.DeadLetters.Count == 1);

        _log.Fails = false;
        var store = host.Services.GetRequiredService<IMessageStore>();
        await store.DeadLetters.ReplayAsync(new DeadLetterEnvelopeQuery(), token);

        await _log.WaitForAsync("repaired");
        await eventuallyAsync(data => data.DeadLetters.Count == 0);
    }

    [Fact]
    public async Task one_durability_agent_for_the_whole_cluster()
    {
        void balanced(WolverineOptions opts)
        {
            opts.Durability.Mode = DurabilityMode.Balanced;
            opts.Durability.CheckAssignmentPeriod = 250.Milliseconds();
            opts.UseTcpForControlEndpoint();
        }

        var agent = $"{PersistenceScheme}://jsonfile/wolverine";

        using var one = await startAsync(balanced);
        await eventuallyAsync(data => data.Assignments.ContainsKey(agent));
        using var two = await startAsync(balanced);

        var data = await database.ReadAsync(x => x, TestContext.Current.CancellationToken);
        data.Nodes.Count.ShouldBe(2);
        data.Assignments[agent].ShouldBe(nodeIdOf(one));

        // And the other one takes over
        await one.StopAsync(TestContext.Current.CancellationToken);
        await eventuallyAsync(x => x.Assignments.TryGetValue(agent, out var node) && node == nodeIdOf(two));

        await two.MessageBus().PublishAsync(new ShipOrder("after"));
        await _log.WaitForAsync("after");
    }

    private const string PersistenceScheme = "wolverinedb";

    private static Guid nodeIdOf(IHost host) =>
        host.Services.GetRequiredService<IWolverineRuntime>().Options.UniqueNodeId;

    private IMessageStore buildStore() =>
        new JsonFileMessageStore.JsonFileMessageStore(database, new WolverineOptions(), TimeProvider.System);

    private async Task eventuallyAsync(Func<StoredData, bool> condition)
    {
        using var timeout = new CancellationTokenSource(30.Seconds());
        while (!await database.ReadAsync(condition, timeout.Token)) await Task.Delay(50, timeout.Token);
    }
}

public record ShipOrder(string Name);

public class ShipmentLog
{
    private readonly List<string> _shipped = [];

    public bool Fails { get; set; }

    public void Add(string name)
    {
        lock (_shipped) _shipped.Add(name);
    }

    public async Task WaitForAsync(string name)
    {
        using var timeout = new CancellationTokenSource(30.Seconds());
        while (true)
        {
            lock (_shipped)
            {
                if (_shipped.Contains(name)) return;
            }

            await Task.Delay(50, timeout.Token);
        }
    }
}

public class ShipOrderHandler
{
    public static void Handle(ShipOrder order, ShipmentLog log)
    {
        if (log.Fails) throw new InvalidOperationException("No shipping today");
        log.Add(order.Name);
    }
}
