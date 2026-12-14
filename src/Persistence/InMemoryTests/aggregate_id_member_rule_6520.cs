using JasperFx.Events.Documents;
using JasperFx.Events.Projections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Persistence.EventSourcing;

namespace InMemoryTests;

// GH-6520: [DeciderFunction] reads the stream id by [WriteModel]'s rule. {Aggregate}Id comes ahead of Id whatever order
// the command declares them in, and a member of the wrong type is passed over.
public class aggregate_id_member_rule_6520 : IAsyncLifetime
{
    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        theHost = await TestHosts.StartAsync(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(WithdrawIdFirst6520Handler))
                    .IncludeType(typeof(WithdrawAccountIdFirst6520Handler))
                    .IncludeType(typeof(WithdrawMismatched6520Handler));
            },
            store => store.ConfigureProjections(x => x.Snapshot<Account>(SnapshotLifecycle.Inline)));
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    private IDocumentSessionFactory Sessions => theHost.Services.GetRequiredService<IDocumentSessionFactory>();

    private async Task<Guid> givenAccount(decimal opening)
    {
        var streamId = Guid.NewGuid();
        await using var session = Sessions.LightweightSession();
        session.Events.StartStream<Account>(streamId, new AmountDeposited(opening));
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);

        return streamId;
    }

    private async Task<decimal> balanceOf(Guid streamId)
    {
        await using var session = Sessions.LightweightSession();
        return (await session.Events.FetchLatest<Account>(streamId, TestContext.Current.CancellationToken))!.Balance;
    }

    [Fact]
    public async Task account_id_wins_over_an_id_declared_ahead_of_it()
    {
        var account = await givenAccount(80m);

        await theHost.InvokeAsync(new WithdrawIdFirst6520(Guid.NewGuid(), account, 30m));

        (await balanceOf(account)).ShouldBe(50m);
    }

    [Fact]
    public async Task account_id_wins_over_an_id_declared_after_it()
    {
        var account = await givenAccount(80m);

        await theHost.InvokeAsync(new WithdrawAccountIdFirst6520(account, Guid.NewGuid(), 20m));

        (await balanceOf(account)).ShouldBe(60m);
    }

    [Fact]
    public async Task an_account_id_of_the_wrong_type_is_passed_over_for_id()
    {
        var account = await givenAccount(80m);

        await theHost.InvokeAsync(new WithdrawMismatched6520("not-the-stream", account, 10m));

        (await balanceOf(account)).ShouldBe(70m);
    }
}

public record WithdrawIdFirst6520(Guid Id, Guid AccountId, decimal Amount);

public record WithdrawAccountIdFirst6520(Guid AccountId, Guid Id, decimal Amount);

public record WithdrawMismatched6520(string AccountId, Guid Id, decimal Amount);

[DeciderFunction]
public static class WithdrawIdFirst6520Handler
{
    public static AmountWithdrawn Handle(WithdrawIdFirst6520 command, Account account) => new(command.Amount);
}

[DeciderFunction]
public static class WithdrawAccountIdFirst6520Handler
{
    public static AmountWithdrawn Handle(WithdrawAccountIdFirst6520 command, Account account) => new(command.Amount);
}

[DeciderFunction]
public static class WithdrawMismatched6520Handler
{
    public static AmountWithdrawn Handle(WithdrawMismatched6520 command, Account account) => new(command.Amount);
}
