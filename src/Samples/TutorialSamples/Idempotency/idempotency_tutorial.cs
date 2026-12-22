using Alba;
using Marten;
using Shouldly;
using Wolverine;
using Wolverine.Persistence;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace TutorialSamples.Idempotency;

public class idempotency_tutorial : IAsyncLifetime
{
    private IAlbaHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        RecordPaymentHandler.Calls = 0;
        SendReceiptHandler.Calls = 0;

        _host = await TutorialHost.StartWithMartenAsync("tutorial_idempotency", ["TutorialSamples.Idempotency"],
            wolverine: opts => opts.Policies.AutoApplyTransactions(IdempotencyStyle.Eager));
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    // Puts the very same envelope back into its listener, as a broker would in a redelivery
    private async Task<ITrackedSession> deliverAgain(Envelope envelope)
    {
        var circuit = _host.GetRuntime().Endpoints.FindListenerCircuit(envelope.Destination!);

        return await _host.TrackActivity().DoNotAssertOnExceptionsDetected()
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ =>
            {
                envelope.WasPersistedInInbox = false;
                envelope.Attempts = 0;
                return circuit!.EnqueueDirectlyAsync([envelope]);
            }));
    }

    [Fact]
    public async Task the_same_message_twice_runs_a_transactional_handler_once()
    {
        var id = Guid.NewGuid();
        var first = await _host.SendMessageAndWaitAsync(new RecordPayment(id, 100));

        var second = await deliverAgain(first.Executed.SingleEnvelope<RecordPayment>());

        second.Discarded.SingleEnvelope<RecordPayment>().ShouldNotBeNull();
        RecordPaymentHandler.Calls.ShouldBe(1);
        (await _host.LoadAsync<Payment>(id))!.Amount.ShouldBe(100);
    }

    [Fact]
    public async Task the_same_message_twice_runs_an_idempotent_handler_once()
    {
        var first = await _host.SendMessageAndWaitAsync(new SendReceipt(Guid.NewGuid(), "han@falcon.com"));

        var second = await deliverAgain(first.Executed.SingleEnvelope<SendReceipt>());

        second.Discarded.SingleEnvelope<SendReceipt>().ShouldNotBeNull();
        SendReceiptHandler.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task the_same_request_twice_over_http()
    {
        var key = Guid.NewGuid().ToString();

        await _host.Scenario(x =>
        {
            x.Post.Json(new StartPayment(50)).ToUrl("/payments");
            x.WithRequestHeader("Idempotency-Key", key);
            x.StatusCodeShouldBe(200);
        });

        // The retry is refused
        await _host.Scenario(x =>
        {
            x.Post.Json(new StartPayment(50)).ToUrl("/payments");
            x.WithRequestHeader("Idempotency-Key", key);
            x.StatusCodeShouldBe(409);
        });

        // And so is a request with no key at all
        await _host.Scenario(x =>
        {
            x.Post.Json(new StartPayment(50)).ToUrl("/payments");
            x.StatusCodeShouldBe(400);
        });

        await using var session = _host.DocumentStore().QuerySession();
        (await session.Query<Payment>().CountAsync(TestContext.Current.CancellationToken)).ShouldBe(1);
    }
}
