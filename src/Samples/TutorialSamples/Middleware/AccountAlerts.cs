using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine;

namespace AppWithMiddleware;

// The messages DebitAccountHandler sends. The ones that implement IAccountCommand get the
// AccountLookupMiddleware too, so their handlers are handed the Account like any other

public record LowBalanceDetected(Guid AccountId) : IAccountCommand;

public record AccountOverdrawn(Guid AccountId) : IAccountCommand;

public record EnforceAccountOverdrawnDeadline(Guid AccountId) : IAccountCommand;

public static class LowBalanceDetectedHandler
{
    public static void Handle(LowBalanceDetected message, Account account, ILogger logger)
        => logger.LogInformation("Account {AccountId} is down to {Balance}", account.Id, account.Balance);
}

public static class AccountOverdrawnHandler
{
    public static void Handle(AccountOverdrawn message, Account account, ILogger logger)
        => logger.LogWarning("Account {AccountId} is overdrawn: {Balance}", account.Id, account.Balance);
}

// Arrives ten days after the account was overdrawn
public static class EnforceAccountOverdrawnDeadlineHandler
{
    public static void Handle(EnforceAccountOverdrawnDeadline message, Account account, ILogger logger)
    {
        if (account.Balance < 0)
        {
            logger.LogWarning("Account {AccountId} is still overdrawn after 10 days", account.Id);
        }
    }
}

// Handles the AccountUpdated messages on the "signalr" local queue. In a real system this is
// where a browser would be told about the new balance
public static class AccountUpdatedHandler
{
    public static void Handle(AccountUpdated message, ILogger logger)
        => logger.LogInformation("Account {AccountId} now has a balance of {Balance}", message.AccountId, message.Balance);
}

// Published by AccountLookupMiddleware when there's no such account
public static class InvalidAccountHandler
{
    public static void Handle(InvalidAccount message, ILogger logger)
        => logger.LogWarning("Somebody used account {AccountId}, which doesn't exist", message.AccountId);
}
