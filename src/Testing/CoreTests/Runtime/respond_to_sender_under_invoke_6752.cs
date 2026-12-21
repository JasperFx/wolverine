using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Runtime;

/// <summary>
///     GH-6752. RespondToSender() depended on how the message was started: under InvokeAsync() it threw "There is no
///     ReplyUri", and under InvokeAsync&lt;T&gt;() the response was sent to the stub replies endpoint and lost.
/// </summary>
public class respond_to_sender_under_invoke_6752 : IAsyncLifetime
{
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        // Static state: a sibling test that debits an account leaves this true
        AccountCommand6752Handler.Debited = false;

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(AccountCommand6752Handler))
                    .IncludeType(typeof(AccountRejected6752Handler));
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task invoke_with_a_response_type_answers_with_the_response_given_to_respond_to_sender()
    {
        var response = await _host.MessageBus().InvokeAsync<InvalidAccount6752>(new DebitAccount6752(Guid.Empty, 10), TestContext.Current.CancellationToken);

        response.ShouldNotBeNull();
        response.AccountId.ShouldBe(Guid.Empty);
        AccountCommand6752Handler.Debited.ShouldBeFalse();
    }

    [Fact]
    public async Task invoke_with_a_response_type_still_answers_from_the_handler_when_there_is_no_problem()
    {
        var response = await _host.MessageBus().InvokeAsync<InvalidAccount6752>(new DebitAccount6752(Guid.NewGuid(), 10), TestContext.Current.CancellationToken);

        // The handler gave no InvalidAccount6752
        response.ShouldBeNull();
    }

    [Fact]
    public async Task invoke_without_a_response_type_does_not_throw()
    {
        await Should.NotThrowAsync(() => _host.MessageBus().InvokeAsync(new DebitAccount6752(Guid.Empty, 10), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task invoke_with_a_different_response_type_does_not_throw_and_gives_no_response()
    {
        var response = await _host.MessageBus().InvokeAsync<AccountDebited6752>(new DebitAccount6752(Guid.Empty, 10), TestContext.Current.CancellationToken);
        response.ShouldBeNull();
    }

    [Fact]
    public async Task a_message_from_a_local_queue_is_handled_as_before()
    {
        // The bus is the sender here, with no reply endpoint of its own, so the response is not answered, but nothing
        // throws, as before
        var tracked = await _host.TrackActivity().DoNotAssertOnExceptionsDetected()
            .PublishMessageAndWaitAsync(new DebitAccount6752(Guid.Empty, 10));

        tracked.Executed.SingleMessage<DebitAccount6752>().ShouldNotBeNull();
    }
}

public record DebitAccount6752(Guid AccountId, decimal Amount);

public record InvalidAccount6752(Guid AccountId);

public record AccountDebited6752(Guid AccountId);

public static class AccountCommand6752Handler
{
    public static bool Debited;

    public static (HandlerContinuation, OutgoingMessages) Load(DebitAccount6752 command)
    {
        var messages = new OutgoingMessages();

        // Guid.Empty stands in for an account that is not in the database
        if (command.AccountId == Guid.Empty)
        {
            messages.RespondToSender(new InvalidAccount6752(command.AccountId));
            return (HandlerContinuation.Stop, messages);
        }

        return (HandlerContinuation.Continue, messages);
    }

    public static void Handle(DebitAccount6752 command)
    {
        Debited = true;
    }
}

public static class AccountRejected6752Handler
{
    public static void Handle(InvalidAccount6752 message)
    {
    }
}
