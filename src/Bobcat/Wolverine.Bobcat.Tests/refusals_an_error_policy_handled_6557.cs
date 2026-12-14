using Microsoft.Extensions.Hosting;
using Wolverine.ErrorHandling;

namespace Wolverine.Bobcat.Tests.RefusalsAnErrorPolicyHandled;

// GH-6557: a handler refuses by throwing, and an error policy discards the message (or dead-letters it while dead
// letters do not fail the act). The act itself succeeds, but the refusal is still the refusal: the steps find it in the
// tracked session's record of the failure, and say what the error policy did with it.

public record CloseTill(Guid Id);
public record VoidReceipt(Guid Id);
public record OpenTill(Guid Id);

public class TillAlreadyClosed() : Exception("The till is already closed");
public class ReceiptAlreadyVoided() : Exception("The receipt is already voided");

public static class TillHandlers
{
    public static void Handle(CloseTill command) => throw new TillAlreadyClosed();

    public static void Handle(VoidReceipt command) => throw new ReceiptAlreadyVoided();

    public static void Handle(OpenTill command)
    {
    }
}

public sealed class TillHost : IAsyncLifetime
{
    public IHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(TillHandlers));

                opts.OnException<TillAlreadyClosed>().Discard();
                opts.OnException<ReceiptAlreadyVoided>().MoveToErrorQueue();
            })
            .StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await Host.StopAsync();
        Host.Dispose();
    }
}

public class refusals_an_error_policy_handled(TillHost app) : WolverineSpec(app.Host), IClassFixture<TillHost>
{
    [Fact]
    public async Task a_refusal_an_error_policy_discarded_is_still_the_refusal()
    {
        await WhenReceived(new CloseTill(Guid.NewGuid()));

        // The act did not fail: the policy chose to discard the message
        LastAct.Error.ShouldBeNull();

        ThenRefusedWith("The till is already closed");
        ThenValidationFails("already closed");
        ThenRefusedWith<TillAlreadyClosed>();
    }

    [Fact]
    public async Task a_refusal_with_another_reason_says_the_message_was_discarded()
    {
        await WhenReceived(new CloseTill(Guid.NewGuid()));

        var failure = Should.Throw<SpecificationFailedException>(() => ThenRefusedWith("The till is open"));
        failure.Message.ShouldBe(
            "Expected a refusal containing \"The till is open\" but it was: The till is already closed " +
            "(the CloseTill message failed with TillAlreadyClosed and was discarded by an error policy)");

        Should.Throw<SpecificationFailedException>(() => ThenRefusedWith<ArgumentException>())
            .Message.ShouldContain("was discarded by an error policy");
    }

    [Fact]
    public async Task a_refusal_dead_lettered_while_dead_letters_do_not_fail_the_act_is_still_the_refusal()
    {
        DeadLettersFailTheAct = false;
        await WhenReceived(new VoidReceipt(Guid.NewGuid()));

        LastAct.Error.ShouldBeNull();
        ThenRefusedWith("The receipt is already voided");

        Should.Throw<SpecificationFailedException>(() => ThenRefusedWith("The receipt is open"))
            .Message.ShouldEndWith("(the VoidReceipt message failed with ReceiptAlreadyVoided and was dead-lettered by an error policy)");
    }

    [Fact]
    public async Task an_act_nothing_refused_still_succeeded()
    {
        await WhenReceived(new OpenTill(Guid.NewGuid()));

        Should.Throw<SpecificationFailedException>(() => ThenRefusedWith("The till is already closed"))
            .Message.ShouldBe("Expected the act to be refused with \"The till is already closed\", but it succeeded.");
    }
}
