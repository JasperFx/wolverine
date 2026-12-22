using Alba;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace TutorialSamples.DeadLetters;

public class dead_letters_tutorial
{
    private static Task<IAlbaHost> startAsync(Action<WolverineOptions>? configure = null)
        => TutorialHost.StartWithMartenAsync("tutorial_dead_letters", ["TutorialSamples.DeadLetters"],
            configure: builder => builder.Services.AddSingleton<PaymentGateway>(),
            wolverine: opts =>
            {
                opts.Policies.UseDurableLocalQueues();
                configure?.Invoke(opts);
            });

    private static int attempts(ITrackedSession tracked)
        => tracked.AllRecordsInOrder().Count(x => x.MessageEventType == MessageEventType.ExecutionStarted);

    [Fact]
    public async Task fail_dead_letter_fix_and_replay()
    {
        await using var host = await startAsync(DeadLetterSamples.Configure);
        var gateway = host.Services.GetRequiredService<PaymentGateway>();
        var store = host.Services.GetRequiredService<IMessageStore>();
        await host.ClearAllWolverineStorageAsync();

        // The handler fails, and the message is dead lettered on the first attempt
        gateway.IsBroken = true;
        var tracked = await host.TrackActivity().DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new ProcessOrder(5, "invalid"));

        tracked.MovedToErrorQueue.SingleMessage<ProcessOrder>().OrderId.ShouldBe(5);
        attempts(tracked).ShouldBe(1);

        var stuck = await DeadLetterSamples.StillStuckAsync(store);
        var deadLetter = stuck.Envelopes.Single();
        deadLetter.ExceptionType.ShouldBe(typeof(InvalidPaymentException).FullName);
        deadLetter.ExceptionMessage.ShouldBe("The payment gateway refused the payment method");

        // Somebody fixes the problem, then replays the dead letters
        gateway.IsBroken = false;
        await DeadLetterSamples.ReplayAsync(store);

        // The durability agent moves them back to the queue the next time it polls
        var stopAt = DateTimeOffset.UtcNow.AddSeconds(60);
        while (gateway.Processed.Count == 0 && DateTimeOffset.UtcNow < stopAt)
        {
            await Task.Delay(250.Milliseconds(), TestContext.Current.CancellationToken);
        }

        gateway.Processed.ShouldBe([5]);
        (await DeadLetterSamples.StillStuckAsync(store)).Envelopes.ShouldBeEmpty();
    }

    [Fact]
    public async Task native_dead_letters_are_copied_to_the_database()
    {
        await using var host = await startAsync(opts =>
        {
            DeadLetterSamples.Configure(opts);
            DeadLetterSamples.ForwardNativeDeadLetters(opts);
        });
        var store = host.Services.GetRequiredService<IMessageStore>();
        await host.ClearAllWolverineStorageAsync();
        host.Services.GetRequiredService<PaymentGateway>().IsBroken = true;

        // Dead lettered by RabbitMQ itself...
        await host.TrackActivity().DoNotAssertOnExceptionsDetected().IncludeExternalTransports()
            .SendMessageAndWaitAsync(new ProcessOrder(7, "invalid"));

        // ...and then it shows up in the database
        var stopAt = DateTimeOffset.UtcNow.AddSeconds(60);
        var found = await DeadLetterSamples.StillStuckAsync(store);
        while (found.Envelopes.Count == 0 && DateTimeOffset.UtcNow < stopAt)
        {
            await Task.Delay(250.Milliseconds(), TestContext.Current.CancellationToken);
            found = await DeadLetterSamples.StillStuckAsync(store);
        }

        found.Envelopes.Single().MessageType.ShouldContain("ProcessOrder");
    }

    [Fact]
    public async Task with_no_policy_a_message_gets_one_attempt()
    {
        await using var host = await startAsync();
        host.Services.GetRequiredService<PaymentGateway>().IsBroken = true;

        var tracked = await host.TrackActivity().DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new ProcessOrder(6, "invalid"));

        attempts(tracked).ShouldBe(1);
        tracked.MovedToErrorQueue.SingleMessage<ProcessOrder>().OrderId.ShouldBe(6);
    }

    [Fact]
    public async Task dead_letters_expire_after_ten_days_by_default()
    {
        await using var host = await startAsync();
        var durability = host.GetRuntime().Options.Durability;

        durability.DeadLetterQueueExpirationEnabled.ShouldBeTrue();
        durability.DeadLetterQueueExpiration.ShouldBe(10.Days());
    }
}
