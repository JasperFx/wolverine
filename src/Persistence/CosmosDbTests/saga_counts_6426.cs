using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.CosmosDb;
using Wolverine.Tracking;

namespace CosmosDbTests;

// GH-6426: open saga counts over CosmosDB saga documents. CountedSaga is this host's only saga type, which is what lets
// the untyped saga documents be counted
[Collection("cosmosdb")]
public class saga_counts_6426 : SagaCountCompliance
{
    private readonly AppFixture _fixture;

    public saga_counts_6426(AppFixture fixture)
    {
        _fixture = fixture;
    }

    protected override void ConfigureStorage(WolverineOptions opts)
    {
        opts.Durability.Mode = DurabilityMode.Solo;
        opts.Services.AddSingleton(_fixture.Client);
        opts.UseCosmosDbPersistence(AppFixture.DatabaseName);
    }
}

// GH-6426: with two saga types in the container, their documents cannot be told apart, so counts are refused rather
// than answered with a number that mixes them
[Collection("cosmosdb")]
public class saga_counts_with_several_saga_types_6426 : IAsyncLifetime
{
    private readonly AppFixture _fixture;
    private IHost _host = null!;

    public saga_counts_with_several_saga_types_6426(AppFixture fixture)
    {
        _fixture = fixture;
    }

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Services.AddSingleton(_fixture.Client);
                opts.UseCosmosDbPersistence(AppFixture.DatabaseName);
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<CountedSaga>()
                    .IncludeType<CosmosDiagSaga>();
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task counts_are_refused()
    {
        var storage = _host.GetRuntime().SagaStorage;
        var name = typeof(CountedSaga).FullName!;

        storage.SupportsSagaCounts(name).ShouldBeFalse();

        var ex = await Should.ThrowAsync<NotSupportedException>(() =>
            storage.CountSagasAsync(name, null, TestContext.Current.CancellationToken));
        ex.Message.ShouldContain("only saga type");
    }
}
