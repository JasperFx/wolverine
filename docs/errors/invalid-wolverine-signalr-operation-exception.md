# InvalidWolverineSignalROperationException

`Wolverine.SignalR.InvalidWolverineSignalROperationException` in the `WolverineFx.SignalR` package.

A handler returned a SignalR action that only makes sense for a message received over SignalR, but the message it handled came from somewhere else. The message reads "The current message was not received from SignalR". It is thrown by:

- **`AddConnectionToGroup`** and **`RemoveConnectionToGroup`**, which act on the connection that sent the message.
- **`ResponseToCallingWebSocket<T>`**, usually created with `RespondToCallingWebSocket()`, which replies to that connection.

With no SignalR connection behind the message, there is no connection to add, remove or answer. The usual causes:

- **The same handler is reached by another route**, such as a local queue, a broker, `InvokeAsync()` in a test, or an HTTP endpoint.
- **The message was cascaded from a SignalR message** instead of being received over SignalR itself. A cascaded message is handled with its own envelope, not the SignalR one.

## What to do

- Return these actions only from handlers of messages that arrive over SignalR.
- To reach the original browser from a later step of the workflow, put `[EnlistInCurrentConnectionSaga]` on the handler of the message the browser sent. Wolverine then carries the connection id along with the cascaded messages, and a message published with `ToSignalR()` goes back to that browser:

```cs
[EnlistInCurrentConnectionSaga]
public static DoMath Handle(AddNumbers numbers)
{
    return new DoMath(numbers.X, numbers.Y);
}
```

- To reach a known group from anywhere, send to the group instead with `ToWebSocketGroup(groupName)`.

## Related

- [Using SignalR](/guide/messaging/transports/signalr)

<AiSkillCallout covers="Wolverine.SignalR.InvalidWolverineSignalROperationException" />
