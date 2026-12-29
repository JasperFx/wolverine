using Wolverine.Http;

namespace BankAccountES.Tests;

/// <summary>
/// The overdraft rule for any history of an account, rather than for the one history a specification thought of
/// (Bobcat 1.6's <c>AnyHistory</c>, GH-7069). Each generated deposit or withdrawal stands for the request that would have
/// recorded it: a withdrawal joins a history only when <see cref="WithdrawFundsEndpoint.Validate" /> lets it through, and
/// the fold applies the event the endpoints' own decider functions return, new balance and all. No host and no store:
/// the histories are folded in memory, so a few hundred of them take milliseconds.
/// </summary>
[BobcatFeature("Any account history")]
public class AnyAccountHistory
{
    [BobcatSpec]
    public void an_account_is_never_overdrawn()
        => AnyHistory.StartingWith<AccountOpened>()
            .Including<FundsDeposited>()
            .Including<FundsWithdrawn>()
            .Each<FundsDeposited, decimal>(x => x.Amount, random => random.Next(1, 200))
            .Each<FundsWithdrawn, decimal>(x => x.Amount, random => random.Next(1, 300))
            // The decider functions work the new balance out; the generated one is never read
            .Each<FundsDeposited, decimal>(x => x.NewBalance, _ => 0m)
            .Each<FundsWithdrawn, decimal>(x => x.NewBalance, _ => 0m)
            .FoldedBy<Account>(evolve)
            .Allowing((account, e) => e is not FundsWithdrawn withdrawn
                                      || WithdrawFundsEndpoint.Validate(new WithdrawFunds(account.Id, withdrawn.Amount), account)
                                      == WolverineContinue.NoProblems)
            .Always("the balance never goes below zero", account => account.Balance >= 0);

    // A copy for every event, so no history shares an instance with another
    private static Account? evolve(Account? account, object e)
    {
        var next = new Account
        {
            Id = account?.Id ?? Guid.Empty,
            ClientId = account?.ClientId ?? Guid.Empty,
            Currency = account?.Currency ?? "USD",
            Balance = account?.Balance ?? 0,
            IsFrozen = account?.IsFrozen ?? false
        };

        switch (e)
        {
            case AccountOpened opened:
                next.Apply(opened);
                break;
            case FundsDeposited deposited:
                next.Apply(DepositFundsEndpoint.Post(new DepositFunds(next.Id, deposited.Amount), next).Item2);
                break;
            case FundsWithdrawn withdrawn:
                next.Apply(WithdrawFundsEndpoint.Post(new WithdrawFunds(next.Id, withdrawn.Amount), next).Item2);
                break;
        }

        return next;
    }
}
