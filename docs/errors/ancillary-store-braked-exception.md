# AncillaryStoreBrakedException <Badge type="tip" text="7.6" />

`Wolverine.Persistence.Durability.AncillaryStoreBrakedException` in the `WolverineFx` package.

Like its tenant counterpart, [TenantDatabaseBrakedException](./tenant-database-braked-exception), this one doesn't mean
what it looks like. A listener's write to an [ancillary message store](/guide/durability/marten/ancillary-stores) failed
a moment ago, so that store is in a short cool-down. While it lasts, Wolverine holds back the listener's writes to that
store instead of opening a connection to a database that just refused one. Each write it holds back is reported with this
exception. The write was never attempted, and the database wasn't contacted.

The message names the store:

```
The ancillary message store 'orders' refused a recent write and is in its retry cool-down, so this write was not attempted. See DurabilitySettings.TenantWriteBrakeCycle.
```

## What to do

- Don't diagnose from this exception. The real failure belongs to an earlier write to the same store. Look a cycle or so
  earlier in the log for an inbox write failure against that ancillary store with a real database error, such as a
  timeout or a refused connection, and fix that.
- Expect a lot of these while the store is down. The listener keeps running for every other store, and the messages for
  this one go back to the broker, a few of them after a short wait (see
  [a short wait before the message goes back](/guide/durability/#a-short-wait-before-the-message-goes-back)), and come back
  again. Each of those turns is now cheap. Nothing is lost.
- Tune the cool-down if you need to. It's the same setting as the tenant databases' brake. One write per cycle is let
  through to see whether the store is back, and a write it answers lifts the brake at once:

```cs
opts.Durability.TenantWriteBrakeCycle = 2.Seconds();
```

The main message store is never braked: when it's down, the listener pauses for inbox recovery instead. An ancillary store
with a database per tenant isn't braked as a whole either; each of its tenant databases has a brake of its own, and those
report [TenantDatabaseBrakedException](./tenant-database-braked-exception).

## Related

- [What the redelivery costs you](/guide/durability/#what-the-redelivery-costs-you)
- [TenantDatabaseBrakedException](./tenant-database-braked-exception)

<AiSkillCallout covers="Wolverine.Persistence.Durability.AncillaryStoreBrakedException" />
