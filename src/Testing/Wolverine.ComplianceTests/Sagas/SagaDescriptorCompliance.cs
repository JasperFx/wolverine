using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Configuration.Capabilities;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.ComplianceTests.Sagas;

// GH-6424. An event-sourced saga, described by both the capabilities and the saga storage
public record StartDescribedShipment(Guid DescribedShipmentId);

public record DeliverDescribedShipment(Guid DescribedShipmentId);

public record DescribedShipmentStarted(Guid ShipmentId);

public record DescribedShipmentDelivered;

public class DescribedShipment : EventSourcedSaga
{
    public Guid Id { get; set; }
    public bool Delivered { get; set; }

    public static DescribedShipmentStarted Start(StartDescribedShipment command) => new(command.DescribedShipmentId);

    public DescribedShipmentDelivered Handle(DeliverDescribedShipment command) => new();

    public void Apply(DescribedShipmentStarted e) => Id = e.ShipmentId;

    public void Apply(DescribedShipmentDelivered e) => Delivered = true;
}

/// <summary>
/// GH-6424. What every saga storage that keeps event-sourced sagas (Marten, Polecat, Fisher) must report about a saga:
/// the capabilities a service sends to a monitoring console (<see cref="ServiceCapabilities.Sagas" />) and the saga
/// storage's own listing (<c>runtime.SagaStorage.GetRegisteredSagasAsync()</c>) describe it the same way.
/// </summary>
public abstract class SagaDescriptorCompliance : IAsyncLifetime
{
    protected IHost Host { get; private set; } = null!;

    private IReadOnlyList<SagaDescriptor> _fromCapabilities = null!;
    private IReadOnlyList<SagaDescriptor> _fromStorage = null!;

    /// <summary>
    /// Configure the saga storage under test. Handler discovery is already restricted to the sagas described here, and
    /// the host runs in Solo mode.
    /// </summary>
    protected abstract void ConfigureStorage(WolverineOptions opts);

    public async ValueTask InitializeAsync()
    {
        Host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<DescribedShipment>();
                opts.Durability.Mode = DurabilityMode.Solo;
                ConfigureStorage(opts);
            }).StartAsync(TestContext.Current.CancellationToken);

        var runtime = Host.GetRuntime();
        var capabilities = await ServiceCapabilities.ReadFrom(runtime, null, TestContext.Current.CancellationToken);
        _fromCapabilities = capabilities.Sagas;
        _fromStorage = await runtime.SagaStorage.GetRegisteredSagasAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await Host.StopAsync();
        Host.Dispose();
        await CleanUpAsync();
    }

    /// <summary>Release anything <see cref="ConfigureStorage" /> created, such as a database.</summary>
    protected virtual ValueTask CleanUpAsync() => ValueTask.CompletedTask;

    private static SagaDescriptor describedIn<TSaga>(IReadOnlyList<SagaDescriptor> descriptors)
        => descriptors.Single(x => x.StateType.FullName == typeof(TSaga).FullName);

    [Fact]
    public void the_capabilities_describe_an_event_sourced_saga_as_keeping_its_stream()
    {
        var descriptor = describedIn<DescribedShipment>(_fromCapabilities);
        descriptor.IsEventSourced.ShouldBeTrue();
        descriptor.SupportsHistory.ShouldBeTrue();
        descriptor.HistoryKind.ShouldBe(SagaHistoryKind.EventStream);
    }

    [Fact]
    public void the_saga_storage_describes_an_event_sourced_saga_as_keeping_its_stream()
    {
        var descriptor = describedIn<DescribedShipment>(_fromStorage);
        descriptor.IsEventSourced.ShouldBeTrue();
        descriptor.SupportsHistory.ShouldBeTrue();
        descriptor.HistoryKind.ShouldBe(SagaHistoryKind.EventStream);
    }
}
