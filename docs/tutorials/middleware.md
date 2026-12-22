# Custom Middleware

::: tip
The code on this page is also available as a complete project with tests that you can clone and run: the
[Middleware sample](https://github.com/JasperFx/CritterStackSamples/tree/main/Middleware).
:::

While reviewing a very large system that used asynchronous messaging I noticed a common pattern in many of the message handlers:

1. Attempt to load account data referenced by the incoming command
2. If the account didn't exist, log that the account referenced by the command didn't exist and stop the processing

Like this code:

<!-- snippet: sample_common_scenario -->
<a id='snippet-sample_common_scenario'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Middleware/Account.cs#L28-L41' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_common_scenario' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

That added up to a lot of repetitive code. Wolverine has two ways to get rid of it.

## Try `[Entity]` First

If all you need is "load this, and stop if it isn't there", you don't have to write any middleware. The
[`[Entity]` attribute](/guide/handlers/persistence#automatically-loading-entities-to-method-parameters) does exactly that:

<!-- snippet: sample_account_with_entity_attribute -->
<a id='snippet-sample_account_with_entity_attribute'></a>
```cs
public record DepositFunds(Guid AccountId, decimal Amount);

public static class DepositFundsHandler
{
    public static Update<Account> Handle(DepositFunds command, [Entity] Account account)
    {
        account.Balance += command.Amount;
        return Storage.Update(account);
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Middleware/Account.cs#L46-L57' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_account_with_entity_attribute' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Wolverine finds `AccountId` on the command, loads the `Account` with the application's persistence tooling, and stops and logs when there is
no such account. In an HTTP endpoint the same attribute is a 404.

Likewise, if only one handler needs the extra step, put a `LoadAsync()` or `Validate()` method
[on the handler class itself](/guide/handlers/#compound-handlers).

Write middleware when many handlers need the same step and it does more than `[Entity]` can. In our case, the system also has to publish
an `InvalidAccount` message when somebody refers to an unknown account. So let's build that.

## Building the Middleware

Using Wolverine's [conventional middleware approach](/guide/handlers/middleware#conventional-middleware), we'll start by lifting a common interface for
command message types that reference an `Account` like so:

<!-- snippet: sample_iaccountcommand -->
<a id='snippet-sample_iaccountcommand'></a>
```cs
public interface IAccountCommand
{
    Guid AccountId { get; }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Middleware/Account.cs#L59-L64' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_iaccountcommand' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

So a command message might look like this:

<!-- snippet: sample_creditaccount -->
<a id='snippet-sample_creditaccount'></a>
```cs
public record CreditAccount(Guid AccountId, decimal Amount) : IAccountCommand;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Middleware/Account.cs#L66-L68' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_creditaccount' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Skipping ahead a little bit, if we had a handler for the `CreditAccount` command type above that was counting on some kind of middleware to just "push" the matching
`Account` data in, the handler might just be this:

<!-- snippet: sample_creditaccounthandler -->
<a id='snippet-sample_creditaccounthandler'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Middleware/Account.cs#L78-L95' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_creditaccounthandler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

You'll notice at this point that the message handler is synchronous because it's no longer doing any calls to the database. Besides removing some repetitive code, this approach
arguably makes the Wolverine message handler methods easier to unit test now that you can happily "push" in system state rather than fool around with stubs or mocks.

Next, let's build the actual middleware that will attempt to load an `Account` matching a command's `AccountId`, then determine if the message handling should continue
or be aborted. Here's sample code to do exactly that:

<!-- snippet: sample_accountlookupmiddleware -->
<a id='snippet-sample_accountlookupmiddleware'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Middleware/Account.cs#L99-L128' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_accountlookupmiddleware' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Now, some notes about the code above:

* Wolverine has a convention that generates a call to the middleware's `LoadAsync()` method before the actual message handler method (`CreditAccountHandler.Handle()`)
* The `ILogger` would be the `ILogger<T>` for the message type that is currently being handled. So in the case of the `CreditAccount`, the logger would be `ILogger<CreditAccount>`
* Wolverine can wire up the `Account` object returned from the middleware method to the actual `Handle()` method's `Account` argument
* By returning `HandlerContinuation` from the `LoadAsync()` method, we can conditionally tell Wolverine to abort the message processing
* Anything in the returned `OutgoingMessages` is published, even when the processing stops here

::: warning
Returning `OutgoingMessages` from middleware only works for message handlers. See [Sending Messages from Middleware](/guide/handlers/middleware#sending-messages-from-middleware)
for the alternatives in an HTTP endpoint.
:::

## Applying the Middleware

Lastly, let's apply the newly built middleware to only the message handlers that work against some kind of `IAccountCommand` message:

<!-- snippet: sample_registering_middleware_by_message_type -->
<a id='snippet-sample_registering_middleware_by_message_type'></a>
```cs
// Inside of UseWolverine(opts => { ... })

// This middleware should be applied to all handlers where the
// command type implements the IAccountCommand interface that is the
// "detected" message type of the middleware
opts.Policies.ForMessagesOfType<IAccountCommand>().AddMiddleware(typeof(AccountLookupMiddleware));

// Every handler that touches Marten runs in a Marten transaction,
// with Wolverine's outbox, and without a [Transactional] attribute
opts.Policies.AutoApplyTransactions();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Middleware/Program.cs#L71-L82' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_registering_middleware_by_message_type' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Testing It

The handler is a pure function, so it needs no more than a unit test:

<!-- snippet: sample_unit_testing_credit_account_handler -->
<a id='snippet-sample_unit_testing_credit_account_handler'></a>
```cs
[Fact]
public void credits_the_account()
{
    var account = new Account { Id = Guid.NewGuid(), Balance = 100 };

    // No database and no host: just hand the method an Account
    var update = CreditAccountHandler.Handle(new CreditAccount(account.Id, 50), account);

    update.Entity.Balance.ShouldBe(150);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Middleware/Tests/account_middleware.cs#L82-L93' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_unit_testing_credit_account_handler' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The middleware is best tested along with a handler it applies to, because
what you want to know is that it was applied, that the `Account` got to the handler, and that the handler is skipped without one. Use
a [tracked session](/guide/testing#integration-testing-with-tracked-sessions) for that. The
[Testing a Critter Stack Application](https://jasperfx.net/tutorials/testing/) tutorial covers tracked sessions in depth:

<!-- snippet: sample_testing_account_middleware -->
<a id='snippet-sample_testing_account_middleware'></a>
```cs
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
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/TutorialSamples/Middleware/Tests/account_middleware.cs#L36-L57' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_testing_account_middleware' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Next Steps

* [Middleware](/guide/handlers/middleware) is the full reference, including `After` and `Finally` methods, attributes, and policies
* [One Handler for HTTP and Messaging](/tutorials/http-and-messaging) shows how to apply middleware to only HTTP endpoints or only message handlers
* [Railway Programming](/tutorials/railway-programming) has the other ways for a step to stop the processing
* Run `dotnet run -- codegen preview` to [see the code](/guide/codegen) that Wolverine generates around your handler, middleware included
