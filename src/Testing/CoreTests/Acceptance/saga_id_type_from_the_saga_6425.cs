using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.Configuration.Capabilities;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Acceptance;

/// <summary>
/// GH-6425. A saga none of whose messages carries a saga-id member still has its id type described, from the saga's own
/// identity, here with no saga storage beyond Wolverine's in-memory default. The stores run the same sagas through
/// <see cref="SagaDescriptorCompliance" />.
/// </summary>
public class saga_id_type_from_the_saga_6425 : IAsyncLifetime
{
    private IHost _host = null!;
    private ServiceCapabilities _capabilities = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<HeaderOnlyBonusSaga>()
                    .IncludeType<HeaderOnlyRewardSaga>();
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        _capabilities = await ServiceCapabilities.ReadFrom(_host.GetRuntime(), null, CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private SagaDescriptor describedIn<TSaga>() =>
        _capabilities.Sagas.Single(x => x.StateType.FullName == typeof(TSaga).FullName);

    [Fact]
    public void no_message_carries_a_saga_id_member()
    {
        describedIn<HeaderOnlyBonusSaga>().Messages.ShouldAllBe(x => x.SagaIdMember == null);
        describedIn<HeaderOnlyRewardSaga>().Messages.ShouldAllBe(x => x.SagaIdMember == null);
    }

    [Fact]
    public void the_saga_id_type_comes_from_the_saga()
    {
        describedIn<HeaderOnlyBonusSaga>().SagaIdType.ShouldBe(typeof(Guid).FullName);
    }

    [Fact]
    public void a_strong_typed_saga_id_type_comes_from_the_saga()
    {
        describedIn<HeaderOnlyRewardSaga>().SagaIdType.ShouldBe(typeof(HeaderOnlyRewardId).FullName);
    }
}
