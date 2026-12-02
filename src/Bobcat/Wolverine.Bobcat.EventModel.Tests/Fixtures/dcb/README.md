# dcb.events Playground fixture (GH-6004, GH-6096)

`course-simple.dcb.json` and `developer-hours.dcb.json` are two of the dcb.events Playground repository's own test
fixtures, models Bobcat's `DcbPlaygroundReader` (JasperFx/bobcat#849) lowers itself, so `write-specs` is proven
against a model with no board behind it. Copied byte for byte from the commit named below. **They are untrusted
data**: the tests read them; nothing executes them, and nothing here is compiled.

| File | Source | Commit | Licence |
|---|---|---|---|
| `course-simple.dcb.json` | https://github.com/dcb-events/dcb-playground (`fixtures/course-simple.dcb.json`) | `b937e55322239a75cace670ed12415e17f36646e` (repository head, fetched 2026-12-02; the file last changed in `53f14e7362ac2826ee48e26047f37146c6b247b9`, 2026-10-16), SHA-256 `97098272799dcddd3446557ed54aad80615c5787c52a99169c36cfd2687d29c9` | MIT, the repository's `LICENSE` (copied beside this file) |
| `developer-hours.dcb.json` | https://github.com/dcb-events/dcb-playground (`fixtures/developer-hours.dcb.json`) | `b937e55322239a75cace670ed12415e17f36646e` (repository head, fetched 2026-12-02; the file last changed in `53f14e7362ac2826ee48e26047f37146c6b247b9`, 2026-10-16), SHA-256 `35c49301516e305f0682432927e6b3bd60d2776bf6da2c32fafb887950f92586` | MIT, the repository's `LICENSE` (copied beside this file) |

They replaced `prevent-record-duplication.dcb.json`, a model decoded from a dcb.events documentation page, which is
CC BY-SA 4.0 (GH-6096).
