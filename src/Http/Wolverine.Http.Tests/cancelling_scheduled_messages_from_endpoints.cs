using JasperFx.Core;
using Shouldly;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Tracking;
using WolverineWebApi;

namespace Wolverine.Http.Tests;

// GH-6187. The CancelScheduled and RescheduleScheduled side effects returned from Wolverine.Http endpoints
public class cancelling_scheduled_messages_from_endpoints : IntegrationContext
{
    public cancelling_scheduled_messages_from_endpoints(AppFixture fixture) : base(fixture)
    {
    }

    private async Task scheduleRemindersAsync(string bookingId)
    {
        var bus = Host.MessageBus();
        await bus.ScheduleAsync(new WebBookingReminder(bookingId), 1.Hours(),
            new DeliveryOptions { GroupId = $"booking/{bookingId}" });
        await bus.ScheduleAsync(new WebBookingReminder(bookingId), 2.Hours(),
            new DeliveryOptions { GroupId = $"booking/{bookingId}" });
    }

    private Task<ScheduledMessageResults> remindersFor(string bookingId)
    {
        return Host.GetRuntime().Storage.ScheduledMessages.QueryAsync(
            new ScheduledMessageQuery { GroupId = $"booking/{bookingId}" }, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task cancel_from_a_transactional_endpoint()
    {
        var bookingId = Guid.NewGuid().ToString();
        await scheduleRemindersAsync(bookingId);
        (await remindersFor(bookingId)).TotalCount.ShouldBe(2);

        await Scenario(x =>
        {
            x.Post.Url($"/bookings/{bookingId}/cancel");
            x.StatusCodeShouldBe(204);
        });

        (await remindersFor(bookingId)).TotalCount.ShouldBe(0);

        await using var session = Store.QuerySession();
        (await session.LoadAsync<WebBooking>(bookingId, TestContext.Current.CancellationToken))!.Cancelled
            .ShouldBeTrue();
    }

    [Fact]
    public async Task reschedule_from_an_endpoint()
    {
        var bookingId = Guid.NewGuid().ToString();
        await scheduleRemindersAsync(bookingId);

        var newTime = DateTimeOffset.UtcNow.AddDays(3);
        await Scenario(x =>
        {
            x.Post.Json(new MoveWebBooking(newTime)).ToUrl($"/bookings/{bookingId}/move");
            x.StatusCodeShouldBe(204);
        });

        var reminders = await remindersFor(bookingId);
        reminders.TotalCount.ShouldBe(2);
        reminders.Messages.ShouldAllBe(x => x.ScheduledTime!.Value > DateTimeOffset.UtcNow.AddDays(2));
    }
}
