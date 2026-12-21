using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Tracking;
using Xunit;

namespace TutorialSamples.Resiliency;

public class resiliency_tutorial : IAsyncLifetime
{
    private readonly ScriptedPaymentGateway theGateway = new();
    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = Host.CreateApplicationBuilder(["--environment=Development"]);
        builder.Services.AddSingleton<IPaymentGateway>(theGateway);

        builder.UseWolverine(opts =>
        {
            opts.OnlyDiscover("TutorialSamples.Resiliency");
            PaymentQueue.Configure(opts);
            ResiliencyPolicies.Configure(opts);
        });

        theHost = builder.Build();
        await theHost.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    #region sample_resiliency_test_retries

    [Fact]
    public async Task a_timeout_is_retried_until_it_works()
    {
        var paymentId = Guid.NewGuid();
        theGateway.FailWith<GatewayTimeoutException>(paymentId, times: 2);

        // The session knows about the two failures, and that isn't what this test is about
        var session = await theHost.TrackActivity()
            .DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new ChargeCard(paymentId, 100m));

        // Two failures, and the third attempt went through
        theGateway.Attempts[paymentId].ShouldBe(3);
        session.Executed.SingleMessage<CardCharged>().PaymentId.ShouldBe(paymentId);
    }

    #endregion

    #region sample_resiliency_test_dead_letter

    [Fact]
    public async Task a_declined_card_goes_straight_to_the_dead_letter_queue()
    {
        var paymentId = Guid.NewGuid();
        theGateway.FailWith<CardDeclinedException>(paymentId, times: 1);

        var session = await theHost.TrackActivity()
            .DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new ChargeCard(paymentId, 100m));

        // One attempt, and no more
        theGateway.Attempts[paymentId].ShouldBe(1);
        session.MovedToErrorQueue.SingleMessage<ChargeCard>().PaymentId.ShouldBe(paymentId);
        session.Executed.MessagesOf<CardCharged>().ShouldBeEmpty();
    }

    #endregion

    #region sample_resiliency_test_exhausted

    [Fact]
    public async Task timeouts_that_never_stop_end_in_the_dead_letter_queue()
    {
        var paymentId = Guid.NewGuid();
        theGateway.FailWith<GatewayTimeoutException>(paymentId, times: 10);

        var session = await theHost.TrackActivity()
            .DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new ChargeCard(paymentId, 100m));

        // The first attempt and three retries
        theGateway.Attempts[paymentId].ShouldBe(4);
        session.MovedToErrorQueue.SingleMessage<ChargeCard>().PaymentId.ShouldBe(paymentId);
    }

    #endregion

    #region sample_resiliency_test_scheduled_retry

    [Fact]
    public async Task a_rate_limited_payment_is_tried_again_later()
    {
        var paymentId = Guid.NewGuid();
        theGateway.FailWith<RateLimitedException>(paymentId, times: 2);

        // The first attempt fails, and the retry is scheduled for a minute from now
        var session = await theHost.TrackActivity()
            .DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new ChargeCard(paymentId, 100m));

        session.Executed.MessagesOf<CardCharged>().ShouldBeEmpty();

        // Ten minutes pass: the retry at one minute fails too, and the one
        // five minutes after that goes through
        session = await session.PlayScheduledMessagesAsync(advanceBy: 10.Minutes());

        theGateway.Attempts[paymentId].ShouldBe(3);
        session.Executed.SingleMessage<CardCharged>().PaymentId.ShouldBe(paymentId);
    }

    #endregion
}
