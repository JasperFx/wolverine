The fourth 7.0 release candidate. Everything merged since 7.0.0-rc.3.

**What's in rc.4:**
- **Event model tooling:**
  - `wolverine scaffold` scaffolds a person-triggered command or query as the HTTP endpoint `write-specs` reaches (#6085, #6087), with a round-trip test of import, `write-specs` and scaffold run back to back (#6090).
  - `describe-event-model` writes its exports alone on stdout, or to a file with `--out` (#6084, #6089).
  - Re-running `write-specs` keeps stub members you removed out of the regenerated code (#6086, #6089).
- **Fixes:**
  - An `IStorageAction<T>` Update of an `IRevisioned` document writes at the next revision (#6067, #6088).
  - Kafka: producer option sets that differ only by `Partitioner` no longer share one producer, so a per-topic partitioner no longer leaks to other endpoints such as the dead letter queue (#6091, #6092, thanks @lahma).
- **Dependencies:** Bobcat 1.2.6 (#6083 took 1.2.5). JasperFx stays on 3.20.1, its latest.
