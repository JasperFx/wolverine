# UnknownPartitionedHandlerTypeException <Badge type="tip" text="7.0" />

`Wolverine.Runtime.Partitioning.UnknownPartitionedHandlerTypeException` in the `WolverineFx` package.

<!-- Jeremy to review -->
A message type with several handler types runs on a partitioned topology slot as one copy per handler type, and each
copy names its handler type in a header. This copy names a handler type that the slot doesn't run for that message
type, so Wolverine can't tell which handler should get it. Wolverine moves the copy to the dead letter queue with this
exception instead of guessing. The message names the envelope, the message type, the handler type the copy asked for
and the handler types the slot does run, and the exception carries `HandlerType` and `MessageType`.

The usual cause is a handler type that was renamed, moved to another namespace or removed after the copy was made,
most often a copy that sat in the dead letter queue across a deploy and was then replayed.

## What to do

- If the handler type was renamed or moved, put it back, or deploy the version that still has it, then replay the dead
  letter.
- If the handler type was removed on purpose, delete the dead letter: nothing is left to handle that copy.
- Replaying it unchanged after that is pointless, since it fails the same way.

## Related

- [Several Handler Types for One Message Type](/guide/messaging/partitioning#several-handler-types-for-one-message-type)
- [Dead Letter Storage](/guide/durability/dead-letter-storage)

<AiSkillCallout covers="Wolverine.Runtime.Partitioning.UnknownPartitionedHandlerTypeException" />
