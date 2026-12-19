using Alba;
using IntegrationTests;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine.Marten;
using TutorialSamples;
using Wolverine;
using Wolverine.Tracking;

namespace AppWithMiddleware.Tests;

public class account_middleware : IAsyncLifetime
{
    private IAlbaHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = TutorialHost.CreateBuilder();
        builder.Services.AddMarten(opts =>
        {
            opts.Connection(Servers.PostgresConnectionString);
            opts.DatabaseSchemaName = "tutorial_accounts";
        }).IntegrateWithWolverine();

        Program.ConfigureWolverine(builder);
        builder.Services.ConfigureWolverine(opts => opts.OnlyDiscover("AppWithMiddleware"));
        builder.Services.AddResourceSetupOnStartup();

        _host = await AlbaHost.For(builder, _ => { });
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    #region sample_testing_account_middleware
    [Fact]
    public async Task loads_the_account_for_the_handler()
    {
        var account = new Account { Id = Guid.NewGuid(), Balance = 100 };
        await _host.StoreAsync(account);

        await _host.InvokeMessageAndWaitAsync(new CreditAccount(account.Id, 50));

        (await _host.LoadAsync<Account>(account.Id))!.Balance.ShouldBe(150);
    }

    [Fact]
    public async Task stops_when_there_is_no_account()
    {
        var id = Guid.NewGuid();
        var tracked = await _host.InvokeMessageAndWaitAsync(new CreditAccount(id, 50));

        (await _host.LoadAsync<Account>(id)).ShouldBeNull();
        tracked.Executed.SingleMessage<InvalidAccount>().AccountId.ShouldBe(id);
    }
    #endregion
}
