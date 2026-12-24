A 6.x patch release with two community fixes, backported from the 7.0 line.

## Fixes

- **Event forwarding and partitioned messaging:** a forwarded `IEvent<T>` matched by a partitioned local topology (`PublishToPartitionedLocalMessaging(...)` with `Message<IEvent<T>>()` or `MessagesImplementing<IEvent<T>>()`) is routed to the topology's slot queues. Before, the event went silently to its conventional local queue and was processed in parallel, losing per-group ordering. Applies to Marten, Polecat and Fisher (#6143, backport of #6116; #6115; thanks @carcer).
- **Message store migrations are add-only:** the message store's tables no longer drop columns, indexes or foreign keys the running version does not declare. Before, a node on an older Wolverine that migrated the store at startup or through `resources setup` / `AddResourceSetupOnStartup()` stripped what a newer version had added (dead letter columns and their data, the node record index), which broke the nodes still on the newer version. Rolling deployments, rollbacks and services sharing a store are now safe in that direction. Applies to PostgreSQL, SQL Server, MySQL, SQLite and Oracle, including Marten and Polecat stores (#6144, backport of #6138; #6137; thanks @cyclr-adrian).

## Behaviour change

- **Removing something from the message store now has to be explicit.** Because store migrations are add-only, a future release that wants to remove a store column or index must do so deliberately; Weasel logs each drop it withholds. On SQLite, a store table that needs a rebuild while it carries columns the model does not declare now fails the migration rather than guessing.

Upgrading from 6.67.0 needs no code changes.
