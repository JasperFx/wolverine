# RecurringSchedulePausedException

`Wolverine.Runtime.Recurring.RecurringSchedulePausedException` in the `WolverineFx` package.

You asked a recurring message schedule to run now with `IRecurringScheduleControl.TriggerAsync()`, and the schedule is paused. Pausing a schedule means it must not fire, so Wolverine refuses the manual trigger rather than let it override the pause. The message names the schedule.

The pause may have been set by someone else. With a message store that tracks recurring schedules, a pause lives on the schedule's durable row, so a schedule paused from another node, or before the last restart, is still paused.

## What to do

Resume the schedule first if you meant to let it run, then trigger it:

```cs
var control = host.Services.GetRequiredService<IRecurringScheduleControl>();

await control.ResumeAsync("daily-report");
await control.TriggerAsync("daily-report");
```

Resuming computes the next occurrence strictly after now, and never back-fills the paused window. Use `QueryAsync()` to see which schedules are paused before you trigger one.

A name that was never registered throws `UnknownRecurringScheduleException` instead.

## Related

- [Pausing, resuming and triggering a schedule](/guide/messaging/recurring)

<AiSkillCallout covers="Wolverine.Runtime.Recurring.RecurringSchedulePausedException" />
