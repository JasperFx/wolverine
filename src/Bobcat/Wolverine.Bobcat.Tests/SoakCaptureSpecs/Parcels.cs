using Bobcat.CritterStack;
using Fisher;
using IntegrationTests;
using JasperFx;
using JasperFx.Events.Projections;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Polecat;
using Wolverine.Fisher;
using Wolverine.Marten;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Polecat;

namespace Wolverine.Bobcat.Tests.SoakCaptureSpecs;

// GH-7084: an application with something in every place a soak capture reads -- a stream, an inline view, an async one no
// daemon runs, a handled message, a dead letter -- on Marten, Polecat and Fisher, each with Wolverine's message storage

public record ParcelBooked(Guid ParcelId, [JasperFx.Pii] string Recipient, string Depot);

public record ParcelScanned(Guid ParcelId, string Depot);

public record ScanParcel(Guid ParcelId, string Depot);

public record TextRecipient(Guid ParcelId, string PhoneNumber);

public class Parcel
{
    public Guid Id { get; set; }

    [JasperFx.Pii]
    public string Recipient { get; set; } = "";

    public string Depot { get; set; } = "";

    public void Apply(ParcelBooked e)
    {
        Id = e.ParcelId;
        Recipient = e.Recipient;
        Depot = e.Depot;
    }

    public void Apply(ParcelScanned e) => Depot = e.Depot;
}

public class ParcelScans
{
    public Guid Id { get; set; }
    public int Scans { get; set; }

    public void Apply(ParcelBooked e) => Id = e.ParcelId;
    public void Apply(ParcelScanned e) => Scans++;
}

public static class ParcelHandlers
{
    public const string Recipient = "Ada Lovelace";
    public const string PhoneNumber = "+44 20 7946 0000";

    public static (ParcelScanned, OutgoingMessages) Handle(ScanParcel command, [WriteModel] Parcel parcel)
        => (new ParcelScanned(command.ParcelId, command.Depot), new OutgoingMessages { new TextRecipient(command.ParcelId, PhoneNumber) });

    public static void Handle(TextRecipient message)
        => throw new InvalidOperationException($"{message.PhoneNumber} does not take texts");
}

public abstract class ParcelsHost : IAsyncLifetime
{
    public const string ServiceName = "parcels";

    public IHost Host { get; private set; } = null!;

    protected virtual DurabilityMode Mode => DurabilityMode.Solo;

    protected abstract void ConfigureStore(WolverineOptions opts);

    protected virtual Task BeforeStartAsync() => Task.CompletedTask;

    private void configure(WolverineOptions opts)
    {
        opts.ServiceName = ServiceName;
        opts.Durability.Mode = Mode;
        opts.Policies.AutoApplyTransactions();
        opts.Policies.UseDurableLocalQueues();
        opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(ParcelHandlers));
        ConfigureStore(opts);
        opts.Services.AddResourceSetupOnStartup();
    }

    #region sample_bobcat_capture_soak_failures
    public async ValueTask InitializeAsync()
    {
        await BeforeStartAsync();

        Host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWolverine(configure)
            .StartAsync();

        // When a specification fails in `bobcat soak`, write down what this host's stores held.
        // In an ordinary run this does nothing
        Host.CaptureSoakFailures();
    }
    #endregion

    public virtual async ValueTask DisposeAsync()
    {
        if (Host is null) return;

        await Host.StopAsync();
        Host.Dispose();
    }
}

public class MartenParcels : ParcelsHost
{
    protected virtual string Schema => "bobcat_soak_parcels";

    protected virtual string ConnectionString => Servers.PostgresConnectionString;

    protected override void ConfigureStore(WolverineOptions opts)
        => opts.Services.AddMarten(m =>
        {
            m.Connection(ConnectionString);
            m.DatabaseSchemaName = Schema;
            m.DisableNpgsqlLogging = true;
            m.Projections.Snapshot<Parcel>(SnapshotLifecycle.Inline);
            m.Projections.Snapshot<ParcelScans>(SnapshotLifecycle.Async);
        }).IntegrateWithWolverine();
}

/// <summary>A node of a cluster, so that there are assignments to read.</summary>
public sealed class ClusteredParcels : MartenParcels
{
    protected override string Schema => "bobcat_soak_clustered";

    protected override DurabilityMode Mode => DurabilityMode.Balanced;
}

public sealed class PolecatParcels : ParcelsHost
{
    protected override void ConfigureStore(WolverineOptions opts)
        => opts.Services.AddPolecat(m =>
            {
                m.ConnectionString = Servers.SqlServerConnectionString;
                m.DatabaseSchemaName = "bobcat_soak_parcels";
                m.Projections.Snapshot<Parcel>(SnapshotLifecycle.Inline);
                m.Projections.Snapshot<ParcelScans>(SnapshotLifecycle.Async);
            })
            .ApplyAllDatabaseChangesOnStartup()
            .IntegrateWithWolverine();
}

public sealed class FisherParcels : ParcelsHost
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"bobcat_soak_parcels_{Guid.NewGuid():N}.db");

    protected override void ConfigureStore(WolverineOptions opts)
        => opts.Services.AddFisher(f =>
            {
                f.Connection($"Data Source={_file}");
                f.AutoCreateSchemaObjects = AutoCreate.All;
                f.Projections.Snapshot<Parcel>(SnapshotLifecycle.Inline);
                f.Projections.Snapshot<ParcelScans>(SnapshotLifecycle.Async);
            })
            .ApplyAllDatabaseChangesOnStartup()
            .IntegrateWithWolverine();

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        foreach (var file in new[] { _file, _file + "-wal", _file + "-shm" }) File.Delete(file);
    }
}
