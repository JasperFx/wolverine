# InvalidHandlerException

`Wolverine.InvalidHandlerException` in the `WolverineFx` package.

Wolverine found a handler method it cannot generate code for. Today it is thrown when a handler returns or creates an `Envelope`. Handlers return the message itself, and Wolverine builds the envelope. The message names the handler method.

People usually write this because they want to control how a cascading message is delivered: a delay, a header, a destination. Wolverine supports that in other ways.

## What to do

Return the message and choose one of these instead of returning an `Envelope`:

- Wrap the message with `DeliveryMessage<T>` to set delivery options:

```cs
public static DeliveryMessage<OrderReminder> Handle(OrderPlaced placed)
{
    return new DeliveryMessage<OrderReminder>(
        new OrderReminder(placed.OrderId),
        new DeliveryOptions { ScheduleDelay = TimeSpan.FromHours(1) });
}
```

- Implement `ISendMyself` on the message type, so the message decides how it is sent.
- Return an `OutgoingMessages` collection when you send several messages.
- Take `IMessageBus` as a parameter and send with full control from inside the handler.

## Related

- [Cascading messages](/guide/handlers/cascading)
- [Message handlers](/guide/handlers/)

<AiSkillCallout covers="Wolverine.InvalidHandlerException" />
