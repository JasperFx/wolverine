# EM Spec JSON Schema fixture (GH-6007)

`eventmodeling.schema.json` is the published JSON Schema of the Event Modeling Specification, the shape
eventmodelers.ai exports as `config.json` and the one `event-model --format emspec` writes. The tests in
`event_model_emspec_6007.cs` and the BankAccountES sample's `EventModel` specs validate every export against it.
**It is untrusted data**: the tests read it; nothing executes it, and nothing here is compiled.

Copied byte for byte from the commit named below. Refresh it by copying the file again and updating this row.

| File | Source | Commit | Licence |
|---|---|---|---|
| `eventmodeling.schema.json` | https://github.com/dilgerma/event-modeling-spec (`eventmodeling.schema.json`, Draft-07) | `724059e9bc9bec09d72c15991d1ca205c7b7966c` (2026-09-12; fetched 2026-11-28, SHA-256 `b7e2b0fb701520b271d8b13ef09920152418039c4f05fa5d4ac1a0858e3d153d`) | MIT, stated in the repository's `README.md` ("This schema is licensed under the MIT License"); the repository carries no `LICENSE` file, so there is none to copy beside this one |

The schema is behind the platform's own exports: it allows no property it does not list (`additionalProperties:
false` everywhere), yet eventmodelers.ai writes `chapter`, `notes`, `lane` and more that it has no entry for, and
Bobcat's `EventModelersJsonReader` reads `chapter`, `description` and `tag`. The export writes exactly three
properties past the schema -- `chapter` and `description` on a slice, `tag` on a field, listed in
`EventModelEmSpec.SchemaExtensions` -- and the tests assert that a strict validation fails on those and nothing else,
and passes once they are removed.

<!-- JEREMY: the licence rests on the README's one sentence rather than a LICENSE file. Fine to carry as a test
input, but your call; the alternative is fetching the schema at test time, which puts the network in the test. -->
