# Tests

Area notes: past decisions, rejected approaches, measured reasons and hazards. Nothing loads this file automatically; grep it before changing the area. Where it disagrees with the code, the code wins: fix the note in the same change.

Covers: `tests/**`, `frontend/**/*.stories.tsx`

The suite was audited in December 2026 by asking one question of every test: does it name a realistic production bug we would fix, and is it the only test that would catch it? New tests answer the same question before they land.

- **Write a test for behaviour that can break unseen:** data and migrations, auth and permission boundaries, anything that deletes, moves or links user files, matching, parsing and reconciling, read progress, protocol payloads (OPDS, Komga, KOReader, trackers, sources), concurrency and resource limits. A bug fix in one of these gets a test that fails without the fix.
- **Do not add tests for:** what the compiler already checks, pass-through wrappers and field-copying DTO mapping, exact English copy or styling, a fake returning what the test told it to, inputs no real source or client sends, or log and label formatting. Exceptions: a mapping that shapes the wire format a client matches (casing, enum names) is a contract; hostile inputs at a trust boundary (origins, URLs, paths, archive entries) are exactly what such a test is for; and a log test that guards redaction (tokens, secrets) protects a boundary.
- **One `InlineData` row per real branch or boundary.** Ten spellings of the same path are one test. A row that pins an allowlist or set entry guarding an auth, secret or data boundary is its own case, even though every entry takes the same lookup.
- **Before adding a test, look for its twin.** Extend the existing one instead of copying its body.
- **Prefer a unit test to a host-booting one.** `WebApplicationFactory` tests run one class at a time inside `ConfigDirCollection` (`Maki.Api.Startup.Tests`) or share a single boot in `Maki.Api.Host.Tests`; add a host test only for wiring a unit test cannot reach (auth pipeline, routing, middleware order). Both projects run in parallel with `Maki.Api.Tests`, and `Program.cs` skips `Log.CloseAndFlush()` on `HostAbortedException` so `WebApplicationFactory` boots never close the static Serilog logger out from under the running test host.
- **`Maki.Api.Tests` performance invariants:**
  - `TestDb` pools migrated in-memory SQLite connections via `TestMigrations` (copied via SQLite backup API and reset via `DELETE` on return). A `_disposed` guard throws `ObjectDisposedException` from `NewContext` after disposal so lingering fire-and-forget tasks cannot touch a connection already handed to another test.
  - `TestModuleInit` sets `UpgradeTrash.MoveBackoff`, `ScrobbleService.DefaultPaceOverride`, `ImageWorkGate.BypassInTests = true`, and `SQLITE_CONFIG_MEMSTATUS = 0` before the first test runs; gate-blocking tests opt back in with `EnforceGateScope`.
  - `Maki.Api.Tests.csproj` enables Server GC with `System.GC.DynamicAdaptationMode = 0` so parallel EF/image tests do not wait for DATAS heap ramp-up. Keep Server GC off on the smaller test assemblies (`Maki.Core.Tests`, `Maki.Metadata.Tests`) so their GC threads do not contend with `Maki.Api.Tests`.
  - Keep `PageConversionPreviewTests` sample images at least `400x600` (`MinSampleWidth`/`MinSampleHeight`) and keep `WatermarkTestBase.PageHeight = 520` (golden SHA256 fingerprints depend on it).
- **Storybook:** the test runner ends a story when its first render finishes and does not wait for mocked requests. A story whose content arrives through a request needs a play that awaits the loaded state (one `findBy*`), or that state is never tested. Beyond that, a play earns its place with an interaction (click, type, keyboard path) that changes state or calls an endpoint; extra assertions on copy or styling do not.
- **A comment on a test says which incident or invariant it guards** when the name alone does not.
