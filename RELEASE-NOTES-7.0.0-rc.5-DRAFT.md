Fifth release candidate for Wolverine 7.0. Same dependency set as rc.4: JasperFx 3.20.1, Marten 10.0.0-rc.4, Bobcat 1.2.6.

## Command-line diagnostics

- **`wolverine-diagnostics describe-routing` and `describe` show local routes again** (#6117, #6121). A message type with a local handler was reported as "No routes found … will not be delivered anywhere", although it routed fine at run time. `--explain` now shows `LocalRouting` matching, and `--all` lists the local queues.
- **`codegen-preview` and `describe-routing` no longer start the whole host** (#6119, #6120). They start Wolverine alone, so the async daemon, Kestrel and other hosted services stay down: no page of `fail:` daemon cancellations after the output, and no port clash with a running copy of the app.
- **`describe-event-model --mermaid` / `--emspec` on standard output carry only the export** (#6095, #6114), even when `Program.cs` maps Wolverine.HTTP endpoints before the command runs. JasperFx's "Searching … for commands" banner is fixed separately in JasperFx (jasperfx#1330); until that ships, `--out <file>` is the fully clean form.

## Kafka

- Broker-per-tenant listeners connect with the tenant's own credentials (#6100, #6105).
- A Kafka replay no longer creates the topic it describes (#6102, #6108).
- The Kafka transport registers the LZ4, Zstd and Snappy codecs (#6099, #6110).
- Consumers read committed records by default, and a topic's own consumer options inherit the node's isolation level (#6098, #6104).
- Dekaf 1.25.0 → 1.31.0 (#6103, #6106).

## Housekeeping

- The vendored CC BY-SA dcb.events test fixture is replaced with MIT-licensed dcb-playground fixtures, and the EM Spec schema fixture gets its LICENSE (#6096, #6114).
- Docs: review-marker decisions applied (#6097).
