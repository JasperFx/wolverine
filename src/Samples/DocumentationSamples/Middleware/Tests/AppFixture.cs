using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Xunit;
using Alba;
using JasperFx;
using JasperFx.CommandLine;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;


namespace AppWithMiddleware.Tests;

public class AppFixture : IAsyncLifetime
{
    public IAlbaHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        JasperFxEnvironment.AutoStartHost = true;

        // Workaround for https://github.com/JasperFx/wolverine/issues/6193: under WebApplicationFactory,
        // UseFluentValidation() makes Wolverine adopt this test project as the application assembly.
        // Naming the application up front keeps handler and endpoint discovery on the application
        JasperFxOptions.RememberedApplicationAssembly = typeof(Program).Assembly;

        #region sample_disabling_the_transports_from_web_application_factory
        // This is using Alba to bootstrap a Wolverine application
        // for integration tests, but it's using WebApplicationFactory
        // to do the actual bootstrapping
        Host = await AlbaHost.For<Program>(x =>
        {
            // I'm overriding
            x.ConfigureServices(services => services.DisableAllExternalWolverineTransports());
        });
        #endregion

        await Host.CleanAllMartenDataAsync();
    }

    public async ValueTask DisposeAsync() => await Host.DisposeAsync();
}

[CollectionDefinition(nameof(AppCollection))]
public class AppCollection : ICollectionFixture<AppFixture>;

[Collection(nameof(AppCollection))]
public abstract class AccountContext(AppFixture fixture)
{
    protected IAlbaHost Host => fixture.Host;

    protected async Task<Account> OpenAccount(decimal balance, decimal minimumThreshold = 0)
    {
        var account = new Account { Id = Guid.NewGuid(), Balance = balance, MinimumThreshold = minimumThreshold };

        await using var session = Host.DocumentStore().LightweightSession();
        session.Store(account);
        await session.SaveChangesAsync();

        return account;
    }

    protected async Task<Account?> LoadAccount(Guid id)
    {
        await using var session = Host.DocumentStore().QuerySession();
        return await session.LoadAsync<Account>(id);
    }
}
