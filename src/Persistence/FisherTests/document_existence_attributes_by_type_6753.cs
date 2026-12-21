using Fisher;
using JasperFx;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Fisher;
using Wolverine.Persistence;
using Wolverine.Persistence.Requirements;
using Wolverine.Tracking;

namespace FisherTests;

// GH-6753: F# cannot apply a generic attribute, so [DocumentExists<T>] and [DocumentDoesNotExist<T>] were out of
// reach from an F# handler. The non-generic forms take the document type as an argument and behave the same way.
public class document_existence_attributes_by_type_6753 : IAsyncLifetime
{
    private FisherTestDatabase theDatabase = null!;
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        theDatabase = Servers.CreateDatabase("document_existence_6753");

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(FiExistenceByTypeHandler));
                opts.Durability.Mode = DurabilityMode.Solo;

                opts.Services.AddFisher(m =>
                    {
                        m.Connection(theDatabase.ConnectionString);
                        m.AutoCreateSchemaObjects = AutoCreate.All;
                    })
                    .ApplyAllDatabaseChangesOnStartup()
                    .IntegrateWithWolverine();

                opts.Policies.AutoApplyTransactions();
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        theDatabase.Dispose();
    }

    private async Task<Guid> storeAccount()
    {
        var account = new FiExistenceAccount();
        await using var session = _host.Services.GetRequiredService<IDocumentStore>().LightweightSession();
        session.Store(account);
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        return account.Id;
    }

    [Fact]
    public async Task document_exists_by_type_lets_the_handler_run_when_the_document_is_there()
    {
        var id = await storeAccount();

        var tracked = await _host.InvokeMessageAndWaitAsync(new FiDebitAccountByType(id));

        tracked.Executed.SingleMessage<FiDebitAccountByType>().FiExistenceAccountId.ShouldBe(id);
    }

    [Fact]
    public async Task document_exists_by_type_refuses_when_the_document_is_missing()
    {
        await Should.ThrowAsync<RequiredDataMissingException>(() =>
            _host.InvokeAsync(new FiDebitAccountByType(Guid.NewGuid())));
    }

    [Fact]
    public async Task document_exists_by_type_with_a_named_member()
    {
        var id = await storeAccount();
        await _host.InvokeMessageAndWaitAsync(new FiDebitNamedAccount(id));

        await Should.ThrowAsync<RequiredDataMissingException>(() =>
            _host.InvokeAsync(new FiDebitNamedAccount(Guid.NewGuid())));
    }

    [Fact]
    public async Task document_does_not_exist_by_type_lets_the_handler_run_when_the_document_is_missing()
    {
        var id = Guid.NewGuid();

        var tracked = await _host.InvokeMessageAndWaitAsync(new FiOpenAccountByType(id));

        tracked.Executed.SingleMessage<FiOpenAccountByType>().Id.ShouldBe(id);
    }

    [Fact]
    public async Task document_does_not_exist_by_type_refuses_when_the_document_is_there()
    {
        var id = await storeAccount();

        await Should.ThrowAsync<RequiredDataMissingException>(() =>
            _host.InvokeAsync(new FiOpenAccountByType(id)));
    }

    [Fact]
    public void the_document_type_must_be_a_reference_type()
    {
        Should.Throw<ArgumentException>(() => new DocumentExistsAttribute(typeof(int)));
        Should.Throw<ArgumentException>(() => new DocumentDoesNotExistAttribute(typeof(int)));
    }
}

public record FiDebitAccountByType(Guid FiExistenceAccountId);

public record FiDebitNamedAccount(Guid Account);

public record FiOpenAccountByType(Guid Id);

public static class FiExistenceByTypeHandler
{
    [DocumentExists(typeof(FiExistenceAccount))]
    public static void Handle(FiDebitAccountByType command)
    {
    }

    [DocumentExists(typeof(FiExistenceAccount), nameof(FiDebitNamedAccount.Account))]
    public static void Handle(FiDebitNamedAccount command)
    {
    }

    [DocumentDoesNotExist(typeof(FiExistenceAccount))]
    public static void Handle(FiOpenAccountByType command)
    {
    }
}
