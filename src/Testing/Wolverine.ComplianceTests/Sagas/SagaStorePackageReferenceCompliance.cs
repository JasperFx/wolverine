using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Sagas;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.ComplianceTests.Sagas;

[WolverineIgnore]
public class UnreferencedStoreSaga : Saga
{
    public Guid Id { get; set; }
    public int Steps { get; set; }

    public static UnreferencedStoreSaga Start(StartUnreferencedStoreSaga command) => new() { Id = command.Id };

    public void Handle(StepUnreferencedStoreSaga command) => Steps++;
}

public record StartUnreferencedStoreSaga(Guid Id);

public record StepUnreferencedStoreSaga(Guid Id);

/// <summary>
/// GH-7095. The application's own assembly does not reference the package of the store its sagas are kept in, because a
/// module or another assembly configures it. This assembly is that application: it references none of the store packages.
/// The generated saga handlers name the store's saga schema type, and failed to compile (CS0234)
/// </summary>
public abstract class SagaStorePackageReferenceCompliance : IAsyncLifetime
{
    private IHost _host = null!;

    protected abstract void configureStorage(WolverineOptions opts);

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;

                opts.ApplicationAssembly = typeof(UnreferencedStoreSaga).Assembly;
                opts.RememberApplicationAssembly = false;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<UnreferencedStoreSaga>();

                configureStorage(opts);
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task the_sagas_handlers_compile_and_run()
    {
        var store = _host.Services.GetRequiredService<IMessageStore>();
        typeof(UnreferencedStoreSaga).Assembly.GetReferencedAssemblies().Select(x => x.Name)
            .ShouldNotContain(store.GetType().Assembly.GetName().Name);

        var id = Guid.NewGuid();
        await _host.InvokeMessageAndWaitAsync(new StartUnreferencedStoreSaga(id));
        await _host.InvokeMessageAndWaitAsync(new StepUnreferencedStoreSaga(id));

        var saga = await ((ISagaStateLoader)store).LoadSagaAsync(typeof(UnreferencedStoreSaga), typeof(Guid), id,
            TestContext.Current.CancellationToken);
        saga.ShouldBeOfType<UnreferencedStoreSaga>().Steps.ShouldBe(1);
    }
}
