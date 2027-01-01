# Contributing to Lineup

Thank you for considering contributing to Lineup! This is the canonical source for repository-wide standards.
Project-specific requirements in the linked guides also apply.

See [Development Setup](#development-setup), [How to Contribute](#how-to-contribute),
[Coding Standards](#coding-standards), [Required Validation](#required-validation), and [Project Structure](#project-structure).

## Development Setup

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download) (version pinned in `global.json`).
- [Node.js 24 LTS](https://nodejs.org/) for dependency-free browser regression tests.
- An HDHomeRun device on your local network, only for explicitly invoked hardware integration tests.
- Git.

### Building

```bash
# Clone the repository
git clone https://github.com/am385/lineup.git
cd lineup

# Restore and build
dotnet restore
dotnet build Lineup.slnx
```

NuGet dependencies restore from nuget.org. Add a versionless `PackageReference` to the consuming project and set the
version in [`Directory.Packages.props`](Directory.Packages.props). Update versions there, not in individual projects;
project-level version overrides are disabled.

All project build outputs and intermediate files are centralized beneath the repository-level `out` directory.
Web builds also restore hash-pinned browser dependencies into `out/browser-assets`, reusing verified cached files offline.
An empty or corrupt cache requires network access. The .NET-only restore tool and `build/browser-assets.json` are checked in;
downloaded libraries, fonts, licenses, and notices are not. Standard publishing includes these assets for offline playback.
Browser-asset targets must evaluate with both `dotnet` MSBuild and Visual Studio's .NET Framework MSBuild; use
MSBuild's cross-runtime path helpers rather than framework-specific overloads. Project-load evaluation does not download assets.
Cached content must register its physical content root so development/F5 serves the same files as publishing.
Browser-asset regressions exercise original and fingerprinted asset URLs over HTTP in both Debug and Release development hosts.

See the [build guide](build/README.md) for local Jellyfin FFmpeg, browser-asset caching and isolated-worker packaging.

### Running Tests

```bash
dotnet test Lineup.slnx
```

Keep ad hoc test artifacts under the ignored `out/` directory. When running FFmpeg manually, write manifests and
media fragments to a dedicated directory under `out/`, not the repository root.

Browser regressions use Node.js's built-in test runner, with no npm dependencies:

```powershell
node --test tests\Apps\Lineup.App.Web.Tests\Browser\subtitle-polling.test.cjs
node --test tests\Apps\Lineup.App.Web.Tests\Browser\shutdown.test.cjs
node --test tests\Apps\Lineup.App.Web.Tests\Browser\dashboard-resources.test.cjs
node --test tests\Apps\Lineup.App.Web.Tests\Browser\streaming-flow-graph.test.cjs
```

Run the relevant browser tests when changing captions, shutdown, dashboard sampling or the streaming graph.
Caption regressions execute the production player script with controlled responses and timers; they do not launch
a browser or require tuner hardware. Dedicated-worker CORS response-header regressions also run in the normal .NET gate.
Shutdown regressions exercise owned stop routing, repeated-stop HTTP 404 handling, explicit HTTP/network failures,
player destruction failures and isolation from replacement players.
Dashboard-resource regressions cover visibility demand, non-overlapping callbacks, in-flight visibility changes and timer/listener cleanup.
Streaming-graph regressions use the real cached Cytoscape bundle to cover card-to-card SVG connections, graph reconciliation,
path highlighting, scroll preservation, resizing, and visibility-aware refresh/disposal. Build the Web app first to populate the hash-verified browser-asset cache.

Slate parser regressions additionally support native FFmpeg through `LINEUP_TEST_SLATE_FFMPEG`, an explicit executable path with drawtext support.
With that variable set, `ProtectedContentSlateServiceTests` renders one synthetic frame per case and checks literal text, disabled expansion and filter isolation;
it requires no tuner, network source or application deployment. Native cases explicitly skip when no executable is configured.
Run these cases on both Windows and Linux when changing FFmpeg slate text encoding; fake process tests do not exercise the parser.

Ordinary CI and development/release publishing share `.github/workflows/validate.yml`. Both Linux and Windows run the full Release build/test gate,
the browser regressions, formatting verification, and installed-worker smoke tests. The smoke tests use the hash-verified worker packages installed
by the Web host build, exercising Web Player startup/captions/stop and shared HDHomeRun/Lineup Link admission and crash recovery without physical hardware.
Publishing waits for both platforms to pass.
On Windows, CI runs one test module at a time with `--max-parallel-test-modules 1` so real SDK publishes, worker launches,
and FFmpeg diagnostics cannot compete across test assemblies. Each module retains its existing xUnit collection parallelism
and explicit concurrent-viewer/process coverage. No tests are filtered out, and the Linux test invocation is unchanged.

The streaming-sweep harness is checked in as an opt-in hardware certification test:

```powershell
dotnet run --project tests\Integration\Lineup.Integration.Streaming.Sweep\Lineup.Integration.Streaming.Sweep.csproj -c Release -- verify-outcome-reporting
```

The executable is included in `Lineup.slnx` for normal builds and Visual Studio restore, with `IsTestProject=false`.
Building the solution does not run it, and `dotnet test` does not discover it as a test project.
Live sweeps remain manually invoked and must not run in CI/CD because they require exclusive access to physical tuner hardware.
See the [streaming sweep guide](tests/Integration/Lineup.Integration.Streaming.Sweep/README.md).
The separate `Lineup.Integration.Streaming.Sweep.Tests` xUnit project participates in the normal solution gate and
exercises only deterministic policies, persistence, ownership and reports; it never launches the live harness.

Packaging regressions run in `Lineup.Tools.VirtualOutputWorkerPackager.Tests` as part of the solution gate. They use the installed SDK to publish tiny owned temporary projects and verify shared inventory, manifests, cache repair and real MSBuild publish/opt-out behavior without hardware.
Temporary packaging and browser-asset SDK commands disable MSBuild node reuse, the CLI MSBuild server, and shared compilation in their child environment so build processes cannot retain deleted fixture working directories.
Worker publishing sets deployment mode with `PublishSelfContained`, not a global `SelfContained=false`: the latter can create distinct executable-reference build nodes that concurrently overwrite the same intermediate assembly. The real-SDK graph regression verifies one compilation per helper intermediate directory and preserves portable/self-contained runtime configurations.
RID-specific worker publishing also sets `PublishRuntimeIdentifier`: project-reference negotiation can remove `RuntimeIdentifier`,
otherwise causing executable helpers to infer the build host's architecture instead of the deployment target. The graph regression
cross-publishes to a different architecture and verifies both worker and helper dependency manifests without executing foreign binaries.
For installed Windows or Linux worker validation, set `LINEUP_TEST_WORKER_PACKAGE_ROOT` to a package tree before running `HdHomeRunWorkerProcessTests` or the `Worker_*` cases in `WebPlayerWorkerProcessTests`. These fixtures resolve hash-verified packaged workers instead of test-output assemblies and exercise local authenticated IPC, loopback HTTP and deterministic media cleanup. Explicit worker paths used by host-build tests take precedence. Leave the variable unset for ordinary source tests.

Guide-reader regressions retain pooled concurrent connections and verify distinct native handles while every owner remains open,
then begin independent read transactions. SQLite provider versions before 10.0.13 can lend the same pooled handle to two live owners
([upstream fix](https://github.com/dotnet/efcore/pull/39012)), causing nested-transaction failures. Keep the direct `Microsoft.Data.Sqlite.Core`
reference at or above that fixed version. Preserve this coverage rather than
serializing readers or disabling pooling to hide the race.

See the [testing guide](tests/README.md) for additional module-specific commands and optional native checks.

### Running the Web App

```powershell
dotnet run --project src\Apps\Lineup.App.Web
```

Open <http://localhost:8080>. Development profiles keep runtime data under ignored `.lineup`.

## How to Contribute

### Reporting Bugs

- Use the [Bug Report](https://github.com/am385/lineup/issues/new?template=bug_report.md) issue template.
- Include steps to reproduce, expected vs actual behavior, and your environment details.
- Check existing issues first to avoid duplicates.

### Suggesting Features

- Use the [Feature Request](https://github.com/am385/lineup/issues/new?template=feature_request.md) issue template.
- Describe the use case and expected behavior.

### Submitting Pull Requests

1. Fork the repository and create a branch from `main`.
2. Name your branch descriptively (e.g., `fix/epg-parsing-bug`, `feature/new-tuner-support`).
3. Make focused changes that follow the coding standards below.
4. Add or update tests for changed functionality and synchronize the documentation.
5. Run relevant tests during development, then the complete [validation gate](#required-validation).
6. Submit a pull request against `main`.

## Coding Standards

- Follow all conventions defined in the root `.editorconfig`.
- Use file-scoped namespaces.
- Maintain nullable reference type safety; nullable reference types are enabled repository-wide.
- Prefer `var` only when the type is apparent from the right-hand side.
- Name private fields using `_camelCase`.
- Use PascalCase for types, methods, properties, and public members.
- Keep methods focused, cohesive, and small enough to understand without unrelated context.
- Reuse existing helpers and patterns instead of duplicating logic.
- Surface failures explicitly. Do not use broad catches, silent fallbacks, or success-shaped error results.
- Preserve type safety and avoid unnecessary casts such as `as any` or `as unknown as`.
- Do not disable analyzers, warnings, tests, or coding-standard checks to make a change pass.

### Tests

- Add or update focused regression tests for every behavior change and bug fix.
- Every test must contain explicit `// Arrange`, `// Act`, and `// Assert` sections.
- Test the requested outcome directly, including meaningful failure and edge cases.
- Keep tests deterministic and independent of execution order.
- The Web UI's `Dashboard_RemainingDurationFormat` and `Dashboard_ChannelGapDurationFormat` resources are executable .NET `TimeSpan` formats, not ordinary translated text. Preserve `d`, `h`, and `m` numeric tokens and quote literal units, for example `h' hrs 'm' min'`. `UiLocalizationTests` exercises both formats with zero, hourly, and multi-day durations in every supported culture.
- Own bUnit contexts with `await using` so component cleanup finishes before scoped services are disposed. The shared `LineupWebBunitContext` also surfaces renderer disposal failures.
- In bUnit tests, await `ClickAsync(new())`, `ChangeAsync(...)`, and other async event dispatch when the handler performs asynchronous work before asserting completion. Use synchronous dispatch only for synchronous handlers.
- When testing an in-flight operation, retain the `ClickAsync` task, assert the pending state, release any controlled dependency, and await the task before disposing the component.
- Pass the shared `LineupWebBunitContext.WaitTimeout` explicitly to bUnit waits instead of mutating the process-wide `DefaultWaitTimeout`.
- Use `ControlledTimeProvider` for elapsed-time behavior and wait for timer registration before advancing time. Use completion barriers or an operation's known pending state instead of sleeps to establish concurrency.
- Do not use short real cancellation timers to establish test ordering. First prove the intended operation is blocked, then cancel explicitly or advance its injected clock. Keep request, producer, and maintenance deadlines on the intended clocks.
- Do not let short worker leases bound real-process setup. Test crash/disconnect cleanup separately from precise lease expiration; use the same controlled clock for session authorization and maintenance sweeps in expiry tests.
- Release controlled dependencies in `finally` and observe all owned work before teardown. Keep real-time watchdogs bounded, but do not use elapsed-time performance thresholds to prove lifecycle ordering.
- Keep real-process readiness reports activation-specific so recovery never replaces a report still being inspected. Include drained child output when reporting an early process exit.
- Use the shared `TestProcessSupport` for test-owned output, exit observation and cleanup, and `AtomicTestReport` for readiness payloads. Prepare pre-exited probes during Arrange with controlled support executables, never ambient SDK inventories.
- On .NET 10 Windows, redirected process-output reads can block thread-pool workers for the child's lifetime. Keep long-lived test-worker output drains off the broker's thread pool and await them after stopping the child.
- When replacing a stateful NSubstitute callback, use `Configure()` so configuring a failure does not execute the previous callback. Verify Arrange leaves controlled workers alive until the intended exit or stop.
- Observe short-lived test processes through their original `Process` instance before handing ownership to the code under test; retain exit signals after disposal instead of reopening a PID that may already be gone. Cover probes that exit before the factory returns.
- Await retained process-exit signals with a bounded watchdog before terminal assertions and during teardown. Another owner's completed exit wait does not synchronize an independent observer; never substitute immediate task-status checks or sleeps.
- Real Web Player process tests run in an isolated collection to keep unrelated launch/IPC stress from consuming production admission deadlines. Keep their explicit concurrent-viewer tests and production deadlines unchanged.
- Unobserved task calls (`CS4014`) and unawaited async assertions (`xUnit2021`) are errors in test code; retain and eventually await tasks intentionally started in flight.
- Read [test conventions](tests/README.md) before changing tests: they preserve controlled-clock ordering, asynchronous
  bUnit disposal, owned process cleanup, stateful substitutes and module-specific validation.

### Formatting

- Run `dotnet format Lineup.slnx --verify-no-changes --no-restore` before submitting code.
- Prefer unwrapped method and constructor declarations. Keep the complete declaration, including all parameters and constraints, on one line whenever it fits within the 225-character limit.
- Wrap a method or constructor declaration only when its complete unwrapped form would exceed 225 characters. When wrapping is required, place one parameter per line and keep the closing parenthesis on its own line.
- Keep every C# line within 225 characters.
- Avoid unrelated formatting changes.
- Keep `<data>` entries in every `src/Apps/Lineup.App.Web/Resources/UiStrings*.resx` file sorted by their `name` using case-sensitive ordinal ordering (`StringComparer.Ordinal`). Preserve resource values and XML formatting when reordering entries.
- Plugin-owned contract text (adapter setting labels and help, choice labels, probe details, and API endpoint text) belongs in that plugin's `Resources/PluginStrings*.resx` catalog, not in `UiStrings`. Every supported culture must have exactly the neutral catalog's keys in the same ordinal order.

```csharp
public static WatchTrackSelection SelectTracks(MediaProbeResult source, int? audioIndex, int? subtitleIndex, SubtitlePresentation? subtitlePresentation = null)

public StreamController(
    ILogger<StreamController> logger,
    IAppSettingsService settingsService,
    IActiveStreamRegistry activeStreamRegistry)
```

### Documentation

- Every non-private entity must have an XML documentation comment.
- Keep documentation synchronized with behavior and public API changes.
- Write comments only when they clarify non-obvious intent; do not narrate self-explanatory code.
- Keep the root README the main entry point for what Lineup is, installation, first use, issue reporting and contributing.
  It must let a new user get started without searching project guides. Put advanced subsystem manuals in linked project READMEs
  or focused `docs` guides, while retaining detailed contributor standards in this document.

### Error Handling and Logging

- Validate external input at the boundary and return repository-standard errors.
- Catch only exceptions that can be handled meaningfully; preserve cancellation behavior.
- Log at the established level: Trace for high-volume stream traffic, Debug for routine API details, Information for meaningful operations, Warning for actionable failures, and Error for server failures or unhandled exceptions.
- Do not log credentials, request bodies, authorization data, or other sensitive values.

## Required Validation

Run the smallest relevant tests while developing. Before submitting any code change, run the complete validation gate:

```powershell
dotnet build Lineup.slnx -c Release --no-restore
dotnet test Lineup.slnx -c Release --no-build --no-restore
node --test tests\Apps\Lineup.App.Web.Tests\Browser\subtitle-polling.test.cjs tests\Apps\Lineup.App.Web.Tests\Browser\shutdown.test.cjs
dotnet format Lineup.slnx --verify-no-changes --no-restore
git diff --check
```

Restore dependencies first only when they are missing or dependency manifests changed. Documentation-only changes do not require a build or test run unless they affect generated documentation or validation tooling.

Windows CI runs one test module at a time with `--max-parallel-test-modules 1`; explicit in-module concurrency remains covered.
The [testing guide](tests/README.md) documents browser, native FFmpeg, installed-worker and manual sweep checks.
Live sweeps require exclusive hardware access and remain manually invoked, outside CI/CD; the executable participates in solution builds and restore only.

## Project Structure

Production and test projects are grouped by dependency role:

- `src/Apps` — executable Web and TUI hosts.
- `src/Core` — the dependency-free shared model, stable plugin API, and provider-neutral application and streaming foundations.
- `src/Plugins` — independently composable adapters and their support libraries, grouped by provider or product family (`SiliconDust`, `LineupLink`, and `WebPlayer`).
- `tests` — a hierarchy that mirrors the production project roles.
- `tools` — compiled `Lineup.Tools.*` build and diagnostic utilities, with automated tests under `tests/Tools`.
- `scripts` — PowerShell entry points for build, packaging, setup, and profiling workflows.

Project directories, `.csproj` filenames, root namespaces, and assembly names must agree. Use `Lineup.App.*` for application hosts, `Lineup.Core` or `Lineup.Core.*` for foundations, and `Lineup.Plugin.*` for plugin families and their support libraries.
Use `Lineup.Integration.*` for integration harnesses, `Lineup.TestSupport.*` for test helpers, and `Lineup.Tools.*` for build tools. Automated test projects use their subject project's name followed by `.Tests`, with the same root namespace.

`Lineup.Core.Common` has no project or package dependencies and contains only shared data types. `Lineup.Core.Extensibility` references only `Lineup.Core.Common` and contains plugin/runtime interfaces, portable diagnostics and boundary validation. Production plugin projects may reference it, the provider-neutral `Lineup.Core.Streaming.FFmpeg` foundation when media processing is required, and designated support libraries in the same provider family, but must not reference `Lineup.Core`.
Provider family folders are organizational only; every adapter and support library remains an independently referenced assembly. Support libraries may not depend on adapters or projects from another plugin family.

Architecture tests check direct production dependencies and transitive paths from portable libraries and worker executables to trusted host implementations.
`Lineup.Plugin.SiliconDust.HDHomeRun.DiscoveryRuntime` is a trusted host-side supervisor, not a portable worker, and may reference the trusted worker runtime.
`Lineup.Core.Streaming.FFmpeg` contains portable process execution, media probing, metadata policies, and immutable-profile planners.
Core graph leases, application settings, cached channel metadata, subtitle storage, and DI composition belong in
`Lineup.Core.Hosting.Streaming`. Portable media libraries and worker executables must not depend transitively on Core, hosting, EF, or SQLite.
There is no portable-media dependency exception.
Common and Extensibility remain package-free, and portable projects may not add direct Entity Framework or SQLite implementation packages.

| Project | Description |
|---|---|
| `Lineup.Core.Common` | Dependency-free identifiers, configuration records, normalized guide models, streaming DTOs, and serialized metadata types |
| `Lineup.Core.Extensibility` | Plugin/runtime interfaces, portable diagnostics/validation, and narrow host capabilities built on `Lineup.Core.Common` |
| `Lineup.Plugin.SiliconDust.HDHomeRun.Device` | Local device communication — discovery, channel lineup, native binary protocol |
| `Lineup.Plugin.SiliconDust.HDHomeRun.Api` | Remote API client — fetches EPG data from `api.hdhomerun.com` |
| `Lineup.Core` | Provider-neutral business logic — orchestration, topology, guides, and storage |
| `Lineup.Core.Hosting` | Trusted topology/guide workers and graph, settings, storage, and FFmpeg application adapters |
| `Lineup.Core.Streaming.FFmpeg` | Portable FFmpeg execution, FFprobe probing, media metadata, and immutable-profile planners |
| `Lineup.Core.VirtualOutputs.Protocol` | Versioned local IPC contracts and framing shared by the trusted host and workers |
| `Lineup.Core.VirtualOutputs.Hosting` | Worker-side bootstrap, broker client, and lease handling |
| `Lineup.Core.VirtualOutputs.Runtime` | Trusted package validation, process supervision, IPC server, and capability broker |
| `Lineup.Plugin.GuideOutputs.Json` | Public versioned JSON guide document and serialization/deserialization API |
| `Lineup.Plugin.GuideOutputs.Json.Plugin` | JSON Guide Output driver, publisher adapter, settings, and host registration |
| `Lineup.Plugin.GuideOutputs.Xmltv` | Public serializer for normalized Lineup guide snapshots to XMLTV |
| `Lineup.Plugin.GuideOutputs.Xmltv.Plugin` | XMLTV Guide Output driver, global-output normalization, publisher adapter, and host registration |
| `Lineup.Plugin.SiliconDust.HDHomeRun.PhysicalTuner` | Physical HDHomeRun plugin |
| `Lineup.Plugin.SiliconDust.HDHomeRun.VirtualTuner` | Virtual HDHomeRun output plugin |
| `Lineup.Plugin.SiliconDust.HDHomeRun.VirtualOutputHost` | Isolated virtual HDHomeRun listener executable |
| `Lineup.Plugin.SiliconDust.HDHomeRun.DiscoveryRuntime` | Trusted shared-discovery snapshot reconciler |
| `Lineup.Plugin.SiliconDust.HDHomeRun.DiscoveryHost` | Isolated shared UDP and SSDP discovery executable |
| `Lineup.Plugin.WebPlayer` | Built-in Web Player contracts, compatibility policy, and shared output lifecycle |
| `Lineup.Plugin.WebPlayer.FFmpeg` | FFmpeg CMAF planning, manifest processing, and browser compatibility-test generation |
| `Lineup.Plugin.WebPlayer.VirtualOutputHost` | Isolated CMAF/HLS/DASH media executable |
| `Lineup.Plugin.SiliconDust.GuideSource` | SiliconDust guide-source plugin |
| `Lineup.Plugin.LineupLink` | Cohesive remote Lineup physical, virtual, guide, and protocol plugin |
| `Lineup.Plugin.LineupLink.VirtualOutputHost` | Isolated Lineup Link listener executable |
| `Lineup.Plugin.M3U` | M3U playlist input, XMLTV guide source, and playlist virtual output plugin |
| `Lineup.Plugin.M3U.VirtualOutputHost` | Isolated M3U playlist listener executable |
| `Lineup.App.Web` | Blazor Server web app — dashboard, EPG viewer, settings, live TV |
| `Lineup.App.Tui` | Terminal UI — interactive menu using Spectre.Console |
| `Lineup.Integration.Streaming.Sweep` | Opt-in six-matrix Docker/HDHomeRun and existing-instance streaming harness (not a solution test entry point) |
| `Lineup.Integration.Streaming.Sweep.Tests` | Non-live deterministic sweep regression tests in the normal solution gate |

See [architecture and naming rules](docs/architecture.md) and the [complete dependency map](docs/project-dependencies.md)
before adding projects or references. Build-specific invariants live in the [build guide](build/README.md);
Web localization rules live in the [Web project guide](src/Apps/Lineup.App.Web/README.md).

## Commit Messages

- Use clear, descriptive commit messages.
- Start with a verb in imperative mood (e.g., "Add", "Fix", "Update").
- Reference issue numbers where applicable (e.g., "Fix EPG parsing for edge case (#42)").

## License

By contributing, you agree that your contributions will be licensed under the [GNU General Public License v3.0](LICENSE).
