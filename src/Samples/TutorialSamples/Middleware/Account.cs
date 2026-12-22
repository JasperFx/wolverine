using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using FluentValidation;
using JasperFx.Core;
using Marten;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Persistence;

namespace AppWithMiddleware;

public class Account
{
    public Guid Id { get; set; }
    public decimal Balance { get; set; }
    public decimal MinimumThreshold { get; set; }
}

// Not a handler (no "Handler" suffix): just the repetitive code that the
// middleware below takes away, for the tutorial's "before" picture
public static class Samples
{
    #region sample_common_scenario
    public static async Task Handle(DebitAccount command, IDocumentSession session, ILogger logger)
    {
        // Try to find a matching account for the incoming command
        var account = await session.LoadAsync<Account>(command.AccountId);
        if (account == null)
        {
            logger.LogInformation("Referenced account {AccountId} does not exist", command.AccountId);
            return;
        }

        // do the real processing
    }
    #endregion
}

// Wolverine's own [Entity] does most of what the middleware below does. DepositFunds is
// not an IAccountCommand, so the middleware doesn't apply to it
#region sample_account_with_entity_attribute
public record DepositFunds(Guid AccountId, decimal Amount);

public static class DepositFundsHandler
{
    public static Update<Account> Handle(DepositFunds command, [Entity] Account account)
    {
        account.Balance += command.Amount;
        return Storage.Update(account);
    }
}
#endregion

#region sample_iaccountcommand
public interface IAccountCommand
{
    Guid AccountId { get; }
}
#endregion

#region sample_creditaccount
public record CreditAccount(Guid AccountId, decimal Amount) : IAccountCommand;
#endregion

public class CreditAccountValidator : AbstractValidator<CreditAccount>
{
    public CreditAccountValidator()
    {
        RuleFor(x => x.Amount).GreaterThan(0);
    }
}

#region sample_creditaccounthandler
public static class CreditAccountHandler
{
    public static Update<Account> Handle(
        CreditAccount command,

        // Wouldn't it be nice to just have Wolverine "push"
        // the right account into this method?
        Account account)
    {
        account.Balance += command.Amount;

        // Tell Wolverine to store the changed account. The Marten
        // transaction around the handler commits it
        return Storage.Update(account);
    }
}
#endregion

public record InvalidAccount(Guid AccountId);

#region sample_accountlookupmiddleware
// This is *a* way to build middleware in Wolverine by basically just
// writing functions/methods. There's a naming convention that
// looks for Before/BeforeAsync, Load/LoadAsync, or After/AfterAsync
public static class AccountLookupMiddleware
{
    // Load or LoadAsync tells Wolverine this method should be called before the actual action
    public static async Task<(HandlerContinuation, Account?, OutgoingMessages)> LoadAsync(
        IAccountCommand command,
        ILogger logger,

        // This app is using Marten for persistence
        IDocumentSession session,

        CancellationToken cancellation)
    {
        var account = await session.LoadAsync<Account>(command.AccountId, cancellation);
        if (account == null)
        {
            logger.LogInformation("Unable to find an account for {AccountId}, aborting the requested operation", command.AccountId);

            // Stop here, and publish a message to tell the rest of the system about it
            return (HandlerContinuation.Stop, null, [new InvalidAccount(command.AccountId)]);
        }

        // Keep going, with no extra messages
        return (HandlerContinuation.Continue, account, []);
    }
}
#endregion

public class DebitAccountValidator : AbstractValidator<DebitAccount>
{
    public DebitAccountValidator()
    {
        RuleFor(x => x.Amount).GreaterThan(0);
    }
}

public record DebitAccount(Guid AccountId, decimal Amount) : IAccountCommand;

// The other way to write a handler: take in IMessageContext and send messages with it, rather than
// returning them. Wolverine's TestMessageContext makes this one testable too (see the tests)
public static class DebitAccountHandler
{
    #region sample_debitaccounthandler_that_uses_imessagecontext
    public static async Task Handle(
        DebitAccount command,
        Account account,
        IDocumentSession session,
        IMessageContext messaging)
    {
        account.Balance -= command.Amount;

        // This just marks the account as changed, but
        // doesn't actually commit changes to the database
        // yet. That actually matters as I hopefully explain
        session.Store(account);

        // Conditionally trigger other, cascading messages
        if (account.Balance > 0 && account.Balance < account.MinimumThreshold)
        {
            await messaging.SendAsync(new LowBalanceDetected(account.Id));
        }
        else if (account.Balance < 0)
        {
            await messaging.SendAsync(new AccountOverdrawn(account.Id), new DeliveryOptions{DeliverWithin = 1.Hours()});

            // Give the customer 10 days to deal with the overdrawn account
            await messaging.ScheduleAsync(new EnforceAccountOverdrawnDeadline(account.Id), 10.Days());
        }

        // "messaging" is a Wolverine IMessageContext or IMessageBus service
        // Do the deliver within rule on individual messages
        await messaging.SendAsync(new AccountUpdated(account.Id, account.Balance),
            new DeliveryOptions { DeliverWithin = 5.Seconds() });
    }
    #endregion
}

#region sample_using_deliver_within_attribute
// The attribute directs Wolverine to send this message with
// a "deliver within 5 seconds, or discard" directive
[DeliverWithin(5)]
public record AccountUpdated(Guid AccountId, decimal Balance);
#endregion
