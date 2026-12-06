using IntegrationTests;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.Resources;
using Marten;
using Marten.Events;
using JasperFx.Events.Projections;
using Marten.Events.Projections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Marten;
using Wolverine.Tracking;

namespace MartenTests.AggregateHandlerWorkflow;

public class version_source_override : PostgresqlContext, IAsyncLifetime
{
    private IHost theHost = null!;
    private IDocumentStore theStore = null!;
    private Guid theStreamId;

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(ParamVersionSourceHandler))
                    .IncludeType(typeof(CustomVersionSourceHandler));
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Services.AddMarten(m =>
                    {
                        m.Connection(Servers.PostgresConnectionString);
                        m.Projections.Snapshot<VersionSourceAggregate>(SnapshotLifecycle.Inline);
                        m.DisableNpgsqlLogging = true;
                    })
                    .UseLightweightSessions()
                    .IntegrateWithWolverine();

                opts.Services.AddResourceSetupOnStartup();
                opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Auto;
            }).StartAsync();

        theStore = theHost.Services.GetRequiredService<IDocumentStore>();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    private async Task GivenAggregate()
    {
        await using var session = theStore.LightweightSession();
        var action = session.Events.StartStream<VersionSourceAggregate>(new VersionSourceStarted());
        await session.SaveChangesAsync();

        theStreamId = action.Id;
    }

    private async Task<VersionSourceAggregate> LoadAggregate()
    {
        await using var session = theStore.LightweightSession();
        return (await session.LoadAsync<VersionSourceAggregate>(theStreamId))!;
    }

    [Fact]
    public async Task happy_path_with_custom_version_source_on_aggregate_handler()
    {
        await GivenAggregate();

        // ExpectedVersion = 1 matches the stream version after the start event
        await theHost.InvokeMessageAndWaitAsync(
            new IncrementWithCustomVersion(theStreamId, ExpectedVersion: 1));

        var aggregate = await LoadAggregate();
        aggregate.Count.ShouldBe(1);
    }

    [Fact]
    public async Task wrong_version_with_custom_version_source_on_aggregate_handler()
    {
        await GivenAggregate();

        // ExpectedVersion = 99 does not match the actual stream version of 1
        await Should.ThrowAsync<ConcurrencyException>(
            theHost.InvokeMessageAndWaitAsync(
                new IncrementWithCustomVersion(theStreamId, ExpectedVersion: 99)));
    }

    [Fact]
    public async Task happy_path_with_custom_version_source_on_write_aggregate()
    {
        await GivenAggregate();

        await theHost.InvokeMessageAndWaitAsync(
            new IncrementWithParamVersionSource(theStreamId, MyVersion: 1));

        var aggregate = await LoadAggregate();
        aggregate.Count.ShouldBe(1);
    }

    [Fact]
    public async Task wrong_version_with_custom_version_source_on_write_aggregate()
    {
        await GivenAggregate();

        await Should.ThrowAsync<ConcurrencyException>(
            theHost.InvokeMessageAndWaitAsync(
                new IncrementWithParamVersionSource(theStreamId, MyVersion: 99)));
    }

    // An HTTP endpoint answers 404 for a missing stream whatever the expected version. A message handler keeps the
    // version in the load, so a missing stream is a ConcurrencyException that a retry policy can wait out, for an
    // out-of-order message that arrives before the one that starts the stream
    [Fact]
    public async Task missing_stream_with_a_version_on_write_aggregate_is_still_a_concurrency_failure()
    {
        var streamId = Guid.NewGuid();

        var exception = await Should.ThrowAsync<ConcurrencyException>(
            theHost.InvokeMessageAndWaitAsync(
                new IncrementWithParamVersionSource(streamId, MyVersion: 3)));

        // JasperFx 3.21 (jasperfx#1341) ends the message with a line linking to its error reference page
        exception.Message.ShouldBe(ExceptionHelpLink.AppendTo("Expected the existing version to be 3, but was 0",
            ExceptionHelpLink.JasperFxErrorReference + "concurrency-exception"));

        await using var session = theStore.LightweightSession();
        (await session.Events.FetchStreamStateAsync(streamId, TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    [Fact]
    public async Task missing_stream_with_a_version_on_aggregate_handler_is_still_a_concurrency_failure()
    {
        var streamId = Guid.NewGuid();

        var exception = await Should.ThrowAsync<ConcurrencyException>(
            theHost.InvokeMessageAndWaitAsync(
                new IncrementWithCustomVersion(streamId, ExpectedVersion: 3)));

        // JasperFx 3.21 (jasperfx#1341) ends the message with a line linking to its error reference page
        exception.Message.ShouldBe(ExceptionHelpLink.AppendTo("Expected the existing version to be 3, but was 0",
            ExceptionHelpLink.JasperFxErrorReference + "concurrency-exception"));

        await using var session = theStore.LightweightSession();
        (await session.Events.FetchStreamStateAsync(streamId, TestContext.Current.CancellationToken)).ShouldBeNull();
    }
}

#region Types
public class VersionSourceAggregate
{
    public VersionSourceAggregate()
    {
    }

    public VersionSourceAggregate(VersionSourceStarted started)
    {
    }

    public Guid Id { get; set; }
    public int Count { get; set; }

    public void Apply(VersionSourceIncremented e) => Count++;
}

public record VersionSourceStarted;
public record VersionSourceIncremented;

#endregion

#region Commands
// Command with a non-standard version property name for AggregateHandler usage
public record IncrementWithCustomVersion(Guid VersionSourceAggregateId, long ExpectedVersion);

// Command with a non-standard version property name for WriteAggregate parameter usage
public record IncrementWithParamVersionSource(Guid VersionSourceAggregateId, long MyVersion);

#endregion

#region Handlers
[AggregateHandler(VersionSource = nameof(IncrementWithCustomVersion.ExpectedVersion))]
public static class CustomVersionSourceHandler
{
    public static VersionSourceIncremented Handle(IncrementWithCustomVersion command,
        VersionSourceAggregate aggregate)
    {
        return new VersionSourceIncremented();
    }
}

public static class ParamVersionSourceHandler
{
    public static VersionSourceIncremented Handle(IncrementWithParamVersionSource command,
        [WriteAggregate(VersionSource = nameof(IncrementWithParamVersionSource.MyVersion))]
        VersionSourceAggregate aggregate)
    {
        return new VersionSourceIncremented();
    }
}

#endregion
