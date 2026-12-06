# InvalidPulsarUriException

`Wolverine.Pulsar.InvalidPulsarUriException` in the `WolverineFx.Pulsar` package.

Wolverine could not read a Pulsar endpoint URI. A Wolverine Pulsar endpoint URI has exactly this shape:

```
pulsar://persistent/{tenant}/{namespace}/{topic}
pulsar://non-persistent/{tenant}/{namespace}/{topic}
```

The message shows the URI it was given. The usual causes:

- **A segment is missing**, for example `pulsar://persistent/orders` with no tenant or namespace, or there is an extra one.
- **The host is not `persistent` or `non-persistent`**, for example `pulsar://public/default/orders`.
- **A Pulsar service URL was used as an endpoint**, such as `pulsar://localhost:6650`. That is the broker address you pass to `UsePulsar()`, not a topic.

## What to do

- Give the topic path with all three parts. `ListenToPulsarTopic()` and `ToPulsarTopic()` take the Pulsar-native form and convert it for you:

```cs
opts.PublishMessage<Ping>().ToPulsarTopic("persistent://public/default/pings");
opts.ListenToPulsarTopic("persistent://public/default/pings");
```

- When you need a Wolverine endpoint URI yourself, build it with `PulsarEndpointUri` instead of by hand:

```cs
var uri = PulsarEndpointUri.PersistentTopic("public", "default", "orders");
// pulsar://persistent/public/default/orders
```

## Related

- [Using Pulsar](/guide/messaging/transports/pulsar)

<AiSkillCallout covers="Wolverine.Pulsar.InvalidPulsarUriException" />
