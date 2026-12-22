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

    [Fact]
    public async Task entity_attribute_loads_the_account()
    {
        var account = new Account { Id = Guid.NewGuid(), Balance = 100 };
        await _host.StoreAsync(account);

        await _host.InvokeMessageAndWaitAsync(new DepositFunds(account.Id, 50));

        (await _host.LoadAsync<Account>(account.Id))!.Balance.ShouldBe(150);
    }

    [Fact]
    public async Task entity_attribute_stops_when_there_is_no_account()
    {
        var id = Guid.NewGuid();

        // Not an exception: the handler is just not called
        var tracked = await _host.InvokeMessageAndWaitAsync(new DepositFunds(id, 50));

        (await _host.LoadAsync<Account>(id)).ShouldBeNull();
        tracked.Executed.SingleMessage<DepositFunds>().AccountId.ShouldBe(id);
    }

    #region sample_unit_testing_credit_account_handler
    [Fact]
    public void credits_the_account()
    {
        var account = new Account { Id = Guid.NewGuid(), Balance = 100 };

        // No database and no host: just hand the method an Account
        var update = CreditAccountHandler.Handle(new CreditAccount(account.Id, 50), account);

        update.Entity.Balance.ShouldBe(150);
    }
    #endregion
}
