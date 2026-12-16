# Testing Lineup

Shared test conventions and specialized validation. These project-specific requirements supplement the canonical root CONTRIBUTING.md. Commands run from the repository root.

- [Running Tests](#running-tests)
- [Tests](#tests)

## Running Tests

```bash
dotnet test
```

The browser subtitle poller's deterministic JavaScript regressions use Node.js's built-in test runner, with no npm dependencies:

```powershell
node --test tests\Apps\Lineup.App.Web.Tests\Browser\subtitle-polling.test.cjs
node --test tests\Apps\Lineup.App.Web.Tests\Browser\shutdown.test.cjs
node --test tests\Apps\Lineup.App.Web.Tests\Browser\dashboard-resources.test.cjs
node --test tests\Apps\Lineup.App.Web.Tests\Browser\streaming-flow-graph.test.cjs
```

Run these tests when changing incremental caption delivery. They execute the production player script with controlled responses and timers;
they do not launch a browser or require tuner hardware. The dedicated worker's CORS response-header regressions also run in the normal .NET gate.
The shutdown regressions exercise owned stop routing, repeated-stop HTTP 404 handling, explicit HTTP/network failures,
player destruction failures and isolation from replacement players.
The dashboard-resource regressions cover visibility demand, non-overlapping callbacks, in-flight visibility changes and timer/listener cleanup.
Owned-media resource regressions cross the real launch-helper boundary and verify native counters attach to both the
media target and its lifetime helper, including Linux's boot-relative creation identity.
The streaming-graph regressions use the real cached Cytoscape bundle to cover card-to-card SVG connections, graph reconciliation,
path highlighting, scroll preservation, resizing, and visibility-aware refresh/disposal. Build the Web app first to populate the hash-verified browser-asset cache.
Active Streams operation badges report video and audio copy/encoding independently of transport pass-through/remux.
Focused planner, producer, worker IPC, flow projection and component tests cover same-codec re-encoding, copied AC-4,
mixed audio renditions, explicit absence versus incomplete discovery, stage attribution and selected-node track details.
These reporting tests do not require live tuners or change encoding policy.
Compositor-label regressions retain the original graph layout and distinguish composition from downstream normalization.
Physical-source badges cover all shared native inputs, cached names and fallback identifiers, retained inputs, direct-source coexistence, and lists longer than four sources.
Source-processing ordering regressions keep each physical input's native copy/transcoding cards above its compositor chains, preserve downstream normalization and selection, and cover active/warm telemetry refreshes.

Slate parser regressions additionally support native FFmpeg through `LINEUP_TEST_SLATE_FFMPEG`, an explicit executable path with drawtext support.
With that variable set, `ProtectedContentSlateServiceTests` renders one synthetic frame per case and checks literal text, disabled expansion and filter isolation;
it requires no tuner, network source or application deployment. Native cases explicitly skip when no executable is configured.
Run these cases on both Windows and Linux when changing FFmpeg slate text encoding; fake process tests do not exercise the parser.

Native MPEG-TS startup regressions use `LINEUP_TEST_MPEGTS_FFMPEG`, an explicit FFmpeg executable with lavfi, libx264 and AAC support.
With that variable set, `FfmpegStreamDiagnosticsTests.NativeMpegTs_MidstreamJoin_DiscoversParametersBeforeOutput` generates a
local transport with sparse program tables and video initialization, joins after its initial headers, and verifies complete
input discovery and decoded audio/video for Copy and forced H.264. No broadcast recording, network, GPU or tuner is required.
These cases explicitly skip when the executable is not configured.

Protect's `NativeRtspMediaTests` use `LINEUP_TEST_PROTECT_FFMPEG` with the pinned Jellyfin FFmpeg build.
They generate H.264/HEVC video with out-of-band parameter sets and ten-second keyframe intervals, apply production
acquisition output arguments, and verify late-joining CMAF discovery and decoded video without a camera or network.
The same opt-in variable enables the loopback TLS checks documented in the Protect plugin guide.

Shared-stream buffering regressions cover one-time transform-input, metadata-probe and hosted CMAF processing-input startup grace, unchanged byte/entry limits, ordinary viewer eviction,
and the steady-state age deadline. AC-4 signaling tests verify buffered packets are batched without waiting for another live input chunk.
Processing-input grace is bounded to 35 seconds to include remote startup draining; metadata operation deadlines remain unchanged.
During that one-time grace, fragmented startup queues may compact up to 64 KiB of unread tail data without changing byte/aggregate/entry bounds,
FIFO order or original timestamps. Regressions cover partial heads, independent readers, aggregate headroom, grace expiry and steady-state eviction.
Hosted processing regressions cover raw and normalized source subscriptions, fragmented input delivery, the absolute startup deadline,
and five-second steady-state eviction after the startup queue drains. CMAF media and caption pumps request this bounded protection explicitly;
ordinary viewers and MPEG-TS outputs retain their existing buffering policy.
Hardware output priming has the same bounded 35-second allowance; delayed readiness, deadline failure and caller cancellation release all owned processes without an unapproved software retry.
FFmpeg process diagnostics tests cover blocked stdin sampling, bounded progress observation, genuine EOF, and propagation of failed input
even when the media process exits successfully; nonzero process diagnostics retain precedence.
Source failover tests verify a sole candidate can use the configured overall acquisition allowance after ten seconds of discovery,
while multiple candidates retain fair shares, bounded timeout cleanup and caller-cancellation precedence.

Software preset regressions verify the opt-in Ultra fast profile reaches FFmpeg without changing AC-4 Copy or bitrate limits.
Very fast remains the default. Faster processing reduces compression efficiency; live throughput must still be measured on the deployment host.

Ordinary CI and development/release publishing share `.github/workflows/validate.yml`. Both Linux and Windows run the full Release build/test gate,
the browser regressions, formatting verification, and installed-worker smoke tests. The smoke tests use the hash-verified worker packages installed
by the Web host build, exercising Web Player startup/captions/stop and shared HDHomeRun/Lineup Link admission and crash recovery without physical hardware.
Publishing waits for both platforms to pass.
On Windows, CI runs one test module at a time with `--max-parallel-test-modules 1` so real SDK publishes, worker launches,
and FFmpeg diagnostics cannot compete across test assemblies. Each module retains its existing xUnit collection parallelism
and explicit concurrent-viewer/process coverage. No tests are filtered out, and the Linux test invocation is unchanged.

The streaming-sweep harness is checked in as an opt-in hardware certification test:

```bash
dotnet run --project tests/Integration/Lineup.Integration.Streaming.Sweep/Lineup.Integration.Streaming.Sweep.csproj -c Release -- verify-outcome-reporting
```

The executable is included in `Lineup.slnx` for builds and Visual Studio restore, with `IsTestProject=false`;
building the solution does not execute it, and `dotnet test` does not discover it as a test project.
Live sweeps remain manually invoked and must not run in CI/CD because they require exclusive access to physical tuner hardware.
See [`tests/Integration/Lineup.Integration.Streaming.Sweep/README.md`](Integration/Lineup.Integration.Streaming.Sweep/README.md).
The separate `Lineup.Integration.Streaming.Sweep.Tests` xunit project participates in the normal solution gate and
exercises only deterministic policies, persistence, ownership and reports; it never launches the live harness.

Packaging regressions run in `Lineup.Tools.VirtualOutputWorkerPackager.Tests` as part of the solution gate. They use the installed SDK to publish tiny owned temporary projects and verify shared inventory, manifests, cache repair and real MSBuild publish/opt-out behavior without hardware.
Temporary packaging and browser-asset SDK commands disable MSBuild node reuse, the CLI MSBuild server, and shared compilation in their child environment so build processes cannot retain deleted fixture working directories.
Worker publishing starts in the target repository root so its `global.json` controls SDK selection.
Worker publishing sets deployment mode with `PublishSelfContained`, not a global `SelfContained=false`: the latter can create distinct executable-reference build nodes that concurrently overwrite the same intermediate assembly. The real-SDK graph regression verifies one compilation per helper intermediate directory and preserves portable/self-contained runtime configurations.
RID-specific worker publishing also sets `PublishRuntimeIdentifier`: project-reference negotiation can remove `RuntimeIdentifier`,
otherwise causing executable helpers to infer the build host's architecture instead of the deployment target. The graph regression
cross-publishes to a different architecture and verifies both worker and helper dependency manifests without executing foreign binaries.
For installed Windows or Linux worker validation, set `LINEUP_TEST_WORKER_PACKAGE_ROOT` to a package tree before running `HdHomeRunWorkerProcessTests` or the `Worker_*` cases in `WebPlayerWorkerProcessTests`. These fixtures resolve hash-verified packaged workers instead of test-output assemblies and exercise local authenticated IPC, loopback HTTP and deterministic media cleanup. Explicit worker paths used by host-build tests take precedence. Leave the variable unset for ordinary source tests.
Dedicated HDHomeRun source-failure regressions use the real worker HTTP endpoint and authenticated broker to verify acquisition
errors return HTTP 502, while unavailable sources retain HTTP 503 and invalid requests retain HTTP 400.
They also verify safe error payloads and require no live source or tuner hardware.

Guide-reader regressions retain pooled concurrent connections and verify distinct native handles while every owner remains open,
then begin independent read transactions. SQLite provider versions before 10.0.13 can lend the same pooled handle to two live owners
([upstream fix](https://github.com/dotnet/efcore/pull/39012)), causing nested-transaction failures. The direct `Microsoft.Data.Sqlite.Core`
reference supplies that driver fix without requiring an EF Core or Extensions upgrade. Preserve this coverage rather than
serializing readers or disabling pooling to hide the race.

## Tests

UniFi Protect grid certification is synthetic and opt-in; it never contacts a
console or tunes hardware. Set `LINEUP_TEST_PROTECT_FFMPEG` to the pinned Jellyfin
FFmpeg executable (with FFprobe alongside it), then run:

```powershell
dotnet test --project tests\Plugins\UniFiProtect\Lineup.Plugin.UniFiProtect.Tests\Lineup.Plugin.UniFiProtect.Tests.csproj -c Release -- --filter-class "*NativeCameraGridTests"
```

These cases decode the actual 1080p/15 fps video-only output, check tile pixels,
offline/empty states, first-camera startup with a pending tile that later recovers,
independent input failure and process cleanup, and measure
one- and seven-camera software walls. Optional `LINEUP_TEST_PROTECT_GRID_REPORTS`
selects a directory for unique JSON benchmark reports. Native FFmpeg working set
and CPU are read from identity-pinned target counters, separately from lifetime
helpers; synthetic camera generators are excluded. Results describe 720p/15 fps
flat-color synthetic inputs, not live-camera motion, 4K/HEVC cost or hardware-encoder
performance. Ordinary solution tests skip these cases when the opt-in variable is unset.

To additionally certify an installed GPU, set `LINEUP_TEST_PROTECT_GRID_ENCODER`
to its `HardwareVideoEncoder` name, for example `Amf`, alongside the FFmpeg variable.
The hardware case requires the selected encoder with software fallback disabled,
discards the beginning of the generated transport, and verifies late-join dimensions,
frame rate, decoded pixels and owned-process cleanup. Without that second explicit
opt-in, ordinary tests do not use a GPU.

Protect's ordinary Live View regressions exercise serialized API admission,
shared HTTP 429 cooldowns, one bounded GET retry, non-replayed creation,
cancellation and truthful aggregate startup failures using controlled time.
First-camera startup regressions keep six acquisitions blocked while one decoded
camera starts a seven-input wall, including when an earlier input has failed.
They also verify a wall with no decoded input waits and cancels all owned attempts.
Core composition tests additionally verify decoder-input startup grace and
unchanged steady-state buffer eviction without hardware or native media.
Controlled-clock retention regressions cover overlapping composition switches at full
physical capacity, independent source reuse by direct viewers, bounded idle expiry,
zero retention, failed sources, shutdown, active-viewer protection and cancellation
before or after a reserved source's original idle deadline. Startup reservations
do not create unread media subscriptions or renew an unused source's deadline.
Boundary regressions additionally verify retention without composition support,
composition without retention or video tiles, and per-source eligibility within one
adapter. Protect tests verify only known camera sources opt in, without policy-query I/O.

Core's optional native shared-grid regression uses `LINEUP_TEST_GRID_FFMPEG` to run
seven synthetic sources through the actual acquisition graph, simultaneous reordered
grids and a subsequent warm switch. It asserts one acquisition per source, continued
first-viewer progress, zero buffer evictions, decoded pixels and owned-process cleanup
within the existing 20-second acquisition allowance. Set `LINEUP_TEST_GRID_ENCODER`
(for example `Amf`) to additionally exercise the installed GPU with software fallback
disabled. Neither variable enables networking or physical devices.
Ordinary Windows diagnostic tests verify sparse synchronous pipe readers run off the
shared thread pool and preserve borrowed-reader ownership. Management playback's
embedded-caption lifecycle regressions verify owned extractors stop before joining
their diagnostic drains during output cleanup.

- Add or update focused regression tests for every behavior change and bug fix.
- Every test must contain explicit `// Arrange`, `// Act`, and `// Assert` sections.
- Test the requested outcome directly, including meaningful failure and edge cases.
- Keep tests deterministic and independent of execution order.
- Lineup Link loopback fixtures use `LoopbackHttpListener` to retry address conflicts during actual HTTP listener startup; a released TCP probe does not reserve an HTTP prefix.
- Own bUnit contexts with `await using` so component cleanup finishes before scoped services are disposed. The shared `LineupWebBunitContext` also surfaces renderer disposal failures.
- In bUnit tests, await `ClickAsync(new())`, `ChangeAsync(...)`, and other async event dispatch when the handler performs asynchronous work before asserting completion. Use synchronous dispatch only for synchronous handlers.
- When testing an in-flight operation, retain the `ClickAsync` task, assert the pending state, release any controlled dependency, and await the task before disposing the component.
- Pass the shared `LineupWebBunitContext.WaitTimeout` explicitly to bUnit waits instead of mutating the process-wide `DefaultWaitTimeout`.
- Use `ControlledTimeProvider` for elapsed-time behavior and wait for timer registration before advancing time. Use completion barriers or an operation's known pending state instead of sleeps to establish concurrency.
- Do not use short real cancellation timers to establish test ordering. First prove the intended operation is blocked, then cancel explicitly or advance its injected clock. Keep request, producer, and maintenance deadlines on the intended clocks.
- Do not let short worker leases bound real-process setup. Test crash/disconnect cleanup separately from precise lease expiration; use the same controlled clock for session authorization and maintenance sweeps in expiry tests.
- Release controlled dependencies in `finally` and observe all owned work before teardown. Keep real-time watchdogs bounded, but do not use elapsed-time performance thresholds to prove lifecycle ordering.
- Keep real-process readiness reports activation-specific so recovery never replaces a report still being inspected. Include drained child output when reporting an early process exit.
- Use the linked `TestProcessSupport` helpers for test-owned output and process lifecycle. Start both output consumers immediately after launch, before bootstrap writes, readiness or exit waits; stop the owned tree and join consumers before disposal.
- Do not drain binary/media output owned by the system under test. Pre-exited probes use controlled empty-output support executables prepared asynchronously during Arrange, not `dotnet --list-runtimes` or another machine-dependent command inside an operation's deadline.
- Use `AtomicTestReport` for activation-specific readiness payloads: write a private staging file, close it and rename it once. File existence then means committed data; never poll/retry malformed reports to conceal a producer race. Empty release flags with no payload are separate signals.
- `TestProcessSupportTests` covers simultaneous pipe pressure, non-thread-pool lifetime drains, safe pre-exited handoff, exit signals surviving wrapper disposal and pending output callbacks, and incomplete/failed report publication. These are synchronization contracts, not elapsed-time performance assertions.
- On .NET 10 Windows, redirected process-output reads can block thread-pool workers for the child's lifetime. Keep long-lived test-worker output drains off the broker's thread pool and await them after stopping the child.
- When replacing a stateful NSubstitute callback, use `Configure()` so configuring a failure does not execute the previous callback. Verify Arrange leaves controlled workers alive until the intended exit or stop.
- Observe short-lived test processes through their original `Process` instance before handing ownership to the code under test; retain exit signals after disposal instead of reopening a PID that may already be gone. Cover probes that exit before the factory returns.
- Await retained process-exit signals with a bounded watchdog before terminal assertions and during teardown. Another owner's completed exit wait does not synchronize an independent observer; never substitute immediate task-status checks or sleeps.
- Real Web Player process tests run in an isolated collection to keep unrelated launch/IPC stress from consuming production admission deadlines. Keep their explicit concurrent-viewer tests and production deadlines unchanged.
- Unobserved task calls (`CS4014`) and unawaited async assertions (`xUnit2021`) are errors in test code; retain and eventually await tasks intentionally started in flight.

### Real-process fixture contracts

A test timeout is a watchdog outcome, not evidence that the application is slow. Real-process fixtures must establish
process ownership, output consumers and committed readiness before measuring an application operation.
Waiting for a child to exit before draining its redirected output creates a circular wait when the pipe fills.
Scheduling long-lived blocking pipe reads on the broker's thread pool can instead prevent the broker or test continuation
from making progress. Publishing a report's final filename before closing its contents creates a separate readiness race.
Retries, larger operation timeouts and module serialization do not repair any of those contracts.

The shared helpers implement these contracts across hardware probes, dedicated workers, temporary SDK builds,
packaging, development asset servers, schema processes and offline CLI tests. SDK commands remain real where SDK behavior
is under test; they are not substitutes for deterministic probe output. Setup uses a separate bounded watchdog and
controlled states, while production operation deadlines and fallback policies stay unchanged.

## Related documentation

[Project overview](../README.md) | [Contributor standards](../CONTRIBUTING.md)
