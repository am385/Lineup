# UniFi Protect physical input

The Web host can use one local UniFi Protect console as a Physical Device.
Each discovered camera becomes one numbered channel that can feed the existing
Web Player, virtual HDHomeRun and Lineup Link outputs. Camera channels do not
require a guide source and do not fabricate programme listings.

## Setup

1. Use a Protect release exposing the local Integration API. The implementation
   follows the [v7.4.112 documentation](https://developer.ui.com/protect/v7.4.112/gettingstarted)
   and [OpenAPI contract](https://developer.ui.com/protect/v7.4.112/openapi.json).
   This is a documentation baseline, not a hardware-certified minimum firmware.
   The existing camera/NVR and RTSPS REST operation definitions are unchanged
   from the previous v7.1.87 reference; optional newer APIs are not required.
2. Create an integration API key with permission to read NVR details, cameras and
   their RTSPS URLs on the target console. Key provisioning and permission names depend on
   console software; confirm them in its integration settings.
3. In Protect, enable the RTSPS quality you want to use: high, medium or low.
   Alternatively, explicitly enable **Create RTSPS stream if missing** in Lineup.
   This off-by-default policy allows a tune to create only the selected quality,
   after a successful stream lookup shows it is unavailable. It never uses creation
   to bypass authorization, TLS or malformed-response failures, and never deletes
   streams afterward. Discovery, status and connection tests remain read-only.
   Recording and camera encoding settings are not changed.
4. In **Settings > Physical Devices**, add **UniFi Protect**. Enter the local
   console HTTPS root URL, API key, selected quality, assigned major channel and
   simultaneous source-stream limit. The limit defaults to four; it is a Lineup
   admission policy, not the camera count or a guaranteed NVR capability.
5. Test the connection and save. The probe reads application metadata, camera
   inventory and the console name from the public `GET /proxy/protect/integration/v1/nvrs`
   endpoint using the same API key. **Use discovered name** applies the console's
   name only when requested; testing alone never replaces your device name.
   A null or blank console name falls back to **UniFi Protect**, while API errors
   remain visible connection-test failures. This lookup requires no private telemetry
   credentials. The probe does not certify playback, open a camera stream or test optional
   private telemetry. Select channels and subscriptions using the existing editors.

Only local HTTPS API requests are made. Runtime operation does not require the
UniFi cloud. Do not configure a public proxy or expose these local credentials
through a public deployment.

Each console client serializes official integration requests so a multi-camera
tune does not send its inventory and stream lookups in parallel. HTTP 429 responses
establish a shared cooldown using `Retry-After` (delta or date), or one second when
the header is absent. Read-only GETs retry once after that cooldown; creation POSTs
are never automatically replayed. Admission, cooldown and sending remain bounded
and cancelable. Failed reads do not substitute stale inventory or cached media URLs.
If throttling persists, startup reports `protect_rate_limited` as unavailable rather
than claiming the cameras have no signal. Other applications can still consume
the console's API quota.

## Certificates and media

Certificate verification is enabled by default for HTTPS and RTSPS. Use a trusted
certificate with a matching console hostname. On a PEM-capable FFmpeg build,
you can configure an absolute path to a local PEM CA bundle.
**The pinned Windows build uses Schannel, which ignores PEM CA files.** On
Windows, have the operator explicitly trust the console CA in the operating
system certificate store and leave the CA file setting empty. With verification enabled, Lineup rejects
the Schannel/custom-PEM combination before starting a tokenized input; it never
installs roots or silently disables verification.
Container paths must refer to a read-only mounted file
inside the container, not the Windows host path. Include the trust chain needed
by both the HTTPS and media endpoints. Certificate support also depends on the
installed Jellyfin FFmpeg TLS backend; there is no automatic insecure fallback.
Use the repository-pinned Jellyfin FFmpeg 8.1.3 build. Before launching a
tokenized input, the shared network acquisition checks the requested TLS options
in FFmpeg's RTSP demuxer; older builds lacking them fail without receiving the URL.
A failed check is retried on the next acquisition after replacing FFmpeg in place.
Protect opts into pinning the verified hostname for this direct RTSPS connection.

For a trusted local network where you explicitly accept the risk, enable
**Skip certificate validation (insecure)** on this Physical Device. This
off-by-default setting (`skipCertificateValidation` in portable settings)
disables certificate-chain and hostname checks for this console's integration
API, optional private telemetry and RTSPS acquisitions. HTTPS and RTSPS remain
encrypted, but an impersonated console can steal the API key or telemetry
credentials. Local networking alone does not establish server identity.
The option never changes other devices or operating-system certificate stores.
CA file settings are ignored while it is enabled, including on Windows Schannel.
Disabling it restores normal verification and CA file handling.
**Test & Identify** uses the current checkbox value without saving; saving applies
it to the configured device.

The RTSPS hostname returned by Protect must match the configured console
hostname. If Protect returns an IP address while the configured URL uses an
alias, choose a consistent address and certificates rather than redirecting
credentials to another host. Lineup preserves the returned port, token and
`enableSrtp` query; it never rewrites RTSPS into plaintext RTSP. The URI scheme
alone does not certify encryption of every media packet: verify the installed
Protect/FFmpeg transport combination before relying on it.

Acquisition uses an owned, admitted FFmpeg process with RTSP-over-TCP, bounded
startup and input timeouts, required video and optional audio. H.264 and HEVC are
copied/remuxed into MPEG-TS, with program-table and random-access video checks
before publishing a stream. Unsupported video fails explicitly instead of
publishing private-data video as a healthy channel. The existing physical and
virtual transcoding profiles perform downstream conversion; enable HEVC-to-H.264
where a consumer requires it. Camera channels do not add an unconditional second
encoder. Live View channels require the separate compositor described below.
Audio-less/muted camera sources are allowed.

The acquisition bridge repeats the camera's out-of-band video parameter sets on
every copied video packet. MPEG-TS `resend_headers` repeats program tables, not
H.264 SPS/PPS or HEVC VPS/SPS/PPS. Repeating only at keyframes can still leave a
new shared-source subscriber without codec dimensions for longer than its bounded
metadata probe. This bitstream filter adds small codec headers without decoding,
re-encoding, changing the camera's keyframe interval, or opening another connection.
It prevents late joins from failing CMAF initialization with `non-existing PPS`
and `dimensions not set`; decodable video still requires the next keyframe.

Each acquisition fetches a fresh URL. A media startup failure triggers at most
one refetch/retry, not indefinite retries of a rejected API key or disabled
quality. Camera acquisition, including an optional creation request and retry,
has an overall 45-second startup deadline. Successful acquisitions are shared by Core's existing effective-source
graph. Stopping the last viewer releases the process and source slot after any
applicable output or camera keep-warm grace.

Media tokens are not stored in channel metadata. Diagnostic source URIs contain
only Lineup device/camera IDs, and terminal FFmpeg diagnostics expose predefined
safe messages rather than raw URL-bearing stderr. The `unifi-protect://` diagnostic
identity is not a playable URL and is never fetched for HTTP tuner-error headers.
Media startup failures retain their own diagnostics instead. Like other local
processes, FFmpeg receives its input URL as a process argument: protect local OS access.
API keys and optional passwords remain part of Lineup's persisted settings;
protect application-data files and backups.

## Numbering and capacity

Camera IDs, not names or inventory order, define identity. Non-secret assignments
are persisted under `unifi-protect/<physical-device-id>.json` in Lineup's
application-data directory and written using an atomic same-directory rename.
Back up this directory with the rest of the application data. Factory reset
removes it.

Every camera uses `<AssignedChannel>.<CameraNumber>`, for example `1000.1`,
`1000.2`, and `1000.3` under assigned major channel `1000`. Camera numbers are
one-based, assigned in camera-ID order on first discovery and persisted by
camera identity. They do not come from a mutable camera name or a firmware
inventory position. Removed cameras retain their reserved minor numbers; new
cameras receive increasing minors without reusing them. Changing the assigned
major channel changes every camera's prefix while retaining its minor number
and source identity.

Existing integer-only assignments migrate automatically once, in their previous
numeric order, including reservations for removed cameras. The same file then
stores a `cameraNumbers` map of camera IDs to minor numbers; it does not persist
the major prefix. The existing `startingChannelNumber` setting is retained for
compatibility and supplies the camera major channel number. A separate
`liveViewNumbers` map reserves stable Live View minors independently; enabling,
disabling or renaming Live Views never changes existing camera reservations.

Use the existing channel editor for global display-number/name overrides and
resolve cross-device number conflicts there. Explicit number overrides still
take precedence; clear them to use the provider's new dotted numbers.
Offline cameras remain in the lineup.
Failed discovery or corrupt allocation state reports an error instead of
silently replacing the lineup or renumbering cameras.

The finite source limit supplies meaningful advertised capacity to existing
virtual HDHomeRun outputs, including camera-only lineups. Repeated viewers
sharing one effective source do not consume additional physical acquisitions.
Changing/removing a device follows Core's existing generation and lease
ownership rules.

## Live View channels

The settings card has four sections: **Connection**, **Streams**, **Live Views**
and **Optional Data**. Enable **Live Views** and choose a valid major channel
different from the camera major. Both the Live Views toggle and stream-creation
toggle default off; disabling Live Views retains the chosen major for later use.
The integration key must also be authorized to read the selected Live Views.

Lineup discovers named channels with the official `GET /v1/liveviews` endpoint.
View IDs, not names, define identity; removed views retain their reserved minors.
Every new tune reauthorizes and refreshes the selected definition. Existing viewers
keep their immutable definition; layout or membership edits affect newly tuned
outputs. Equivalent viewers share one compositor and encoder. Renaming a view
does not restart its media. Normal channel name/number overrides still apply.

The local preset catalog covers layouts 1–26, including the three-large/four-small
layout 7. Geometry is scaled using shared even pixel boundaries and each camera
keeps its aspect ratio with padding. These mappings implement the planned catalog;
**exact Protect rendering proportions and API slot order are not hardware-certified**.
Unsupported layouts, invalid slot counts and rotating multi-camera slots fail
explicitly; timed/motion cycling is not implemented. Empty slots remain black.

The initial output is **1920×1080 at 15 fps, H.264, video-only**. The effective
physical profile selects the wall encoder and controls explicit hardware fallback.
Each distinct camera/tile-size pair uses a one-thread decoder; the software wall
encoder uses two threads. These bounds apply only to the new compositor, not global
camera playback or transcoding policy. Raw frames are bounded to one complete and
one in-flight frame per decoder plus one output canvas, rather than queued per viewer.

Core, not the Protect plugin, retains recently used compressed camera acquisitions
using the global streaming keep-warm duration. Protect explicitly opts known camera
sources into the generic `IPhysicalStreamRetentionCapability`; Live View outputs,
unknown identities and foreign devices are not eligible. Eligibility is a local query
and does not perform API requests. Composition support alone never enables retention.
After a wall stops, its camera sources
can remain available to another wall or a direct camera viewer without repeating
their API lookups and RTSPS connection setup. Retired wall decoders and encoders are
not retained by this camera policy. Zero seconds disables independent camera retention;
the existing output warm policy remains unchanged, and camera grace begins after
the last downstream subscriber releases it. Fresh Live View validation still runs.
Warm cameras count against source-stream limits and may be reclaimed early for
unrelated requests; requested shared cameras are protected during view admission.
Failure, configuration retirement and shutdown close their owned connections.

The wall's output filter repeats available H.264 parameter sets on every packet so later metadata,
CMAF and decoder subscribers can discover dimensions without the initial headers.
This is separate from MPEG-TS program-table repetition. AMF also explicitly requests
an IDR every two seconds: its GOP setting alone does not guarantee periodic random-access
frames for static camera tiles. These policies preserve GPU encoding and allow late joins
without extending discovery deadlines or falling back to software.

When software fallback is explicitly enabled and hardware initialization fails after
consuming part of a raw wall frame, the failed encoder and its input pump are fully
released before the software attempt begins at a fresh frame boundary. Camera
subscriptions, frame freshness rules and startup deadlines are unchanged.

Core owns the camera dependencies: a camera acquisition at the configured quality
is shared with direct viewers and overlapping walls. The wall itself consumes no
extra physical slot. Group admission reserves all currently connected cameras
atomically or fails without partially starting them. A seven-camera view needs
seven available source slots; the default limit of four is not automatically raised.
Stopping a wall releases only its own subscriptions, preserving other viewers.
The same generated MPEG-TS source feeds Web/CMAF, HDHomeRun and Lineup Link outputs,
including their existing dedicated-worker path.

Inputs start concurrently with 20-second acquisition/first-frame and five-second
subsequent-frame deadlines. The wall starts encoding as soon as one camera delivers
a fresh decoded frame; it does not wait for the other cameras to connect or time out.
Pending and unavailable cameras show placeholders and join the running wall independently
when their video becomes available. Frames older than three seconds are never presented
as live: stale/offline tiles become a dark red cross while healthy tiles continue.
Compressed connections remain shared across reordered views, but each new wall still
starts its own decoders and encoder; camera retention does not promise an instantaneous switch.
Unavailable inputs reconnect with bounded individual attempts and backoff capped at 30 seconds;
authorization/configuration rejections require a new tune. If no camera supplies a
first frame, startup reports a structured no-signal failure instead of an empty wall.
Device status reports each active wall's fresh-camera count without inventing an
aggregate signal percentage. Runtime graph diagnostics expose every camera parent
and attribute decoder/encoder process resources to the shared composition.
Camera decoder subscriptions use Core's existing one-time 35-second processing-input
buffer grace during startup, rather than ordinary viewer eviction after five seconds.
The byte limits and five-second steady-state age limit remain unchanged. An entirely
unusable wall preserves structured authorization, throttling or processing failures;
only confirmed no-signal inputs produce the aggregate no-signal outcome.

## Optional connection telemetry

The public camera API does not expose camera wired/Wi-Fi classification or
camera Wi-Fi strength. Its similarly named Bluetooth fields are not used.
Without additional telemetry, strength is explicitly unavailable, not zero or
an invented Ethernet reading.

To opt in, provide a dedicated local Protect username and password with
read-camera access. This isolated read path logs in through `/api/auth/login`
and reads `/proxy/protect/api/cameras`, renewing a rejected session once. It
does not send the integration API key to private endpoints. These endpoints
use a separate HTTP client and cookie session. Integration API requests ignore
cookies, so a private telemetry login cannot override API-key authentication;
integration responses cannot replace the private session either.
The private endpoints are undocumented and can change after firmware updates; telemetry errors are
reported independently and do not stop otherwise healthy video.

View live signal information on the Dashboard or under **Watch > Stream Information > Tuner**.
Watch matches the playing camera by its physical device and stable camera identity,
not a broadcast channel number or camera name. Missing telemetry shows **N/A** with
its reason, and unavailable RF quality/symbol metrics are omitted.

For connected, successfully acquired media:

| Private connection evidence | Display |
| --- | --- |
| Positive wired PHY rate, with no Wi-Fi connection object | 100%, the wired-link convention |
| Wi-Fi connection with negative integer `signalStrength` in dBm, without a positive wired link | `clamp(2 * (dBm + 100), 0, 100)` |
| Missing, invalid, disconnected or ambiguous telemetry | Unavailable with an explicit reason |

The Wi-Fi estimate maps -100 dBm to 0%, -75 dBm to 50% and -50 dBm to 100%.
It is a documented Lineup display policy, not a manufacturer-calibrated
percentage. The private field's dBm interpretation follows the established
[Home Assistant mapping](https://github.com/home-assistant/core/blob/2025.11.0/homeassistant/components/unifiprotect/sensor.py)
and [community connection models](https://github.com/uilibs/uiprotect/blob/main/src/uiprotect/data/base.py).
Actual field availability and transport classification require verification on
the target camera/firmware. RF signal quality and symbol quality stay unset.
Offline or failed media never reports a successful lock/strength.

Password fields are blank with a configured-secret placeholder when editing;
leaving them blank preserves the saved value. The telemetry **Clear** button
removes both optional credentials. The API key must be replaced, not cleared.

## Validation and limitations

Deterministic tests cover API requests/failures, stable state, secret edits,
signal normalization, finite slots, safe errors, media readiness and owned
process cleanup without accessing cameras.

Optional native regressions use synthetic media and a test-owned loopback endpoint, not Protect:

```powershell
$env:LINEUP_TEST_PROTECT_FFMPEG = (Resolve-Path .ffmpeg\ffmpeg.exe).Path
dotnet test tests\Plugins\UniFiProtect\Lineup.Plugin.UniFiProtect.Tests -c Release
```

On PEM-capable backends they verify the real FFmpeg command accepts an
explicitly trusted certificate and rejects an unknown issuer or mismatched
hostname before sending RTSP. On Windows, the unknown-issuer rejection runs;
positive private-CA/hostname cases explicitly skip because tests do not alter
the operating-system trust store. Deterministic tests also cover the explicit
Schannel/custom-PEM rejection before a process receives the stream URL.
Native opt-in cases also verify that an unknown issuer and mismatched hostname
reach RTSP only when certificate bypass is explicitly enabled, including on
Windows Schannel; they do not install trusted roots.
They do not certify Protect's SRTP negotiation or real camera playback.
The media cases generate H.264 and HEVC with out-of-band parameter sets and
ten-second keyframe intervals, use the production acquisition output arguments,
join after the initial headers, and verify bounded CMAF discovery and a decoded
video frame. They require the pinned build's lavfi, libx264, libx265 and AAC support.

No live Protect console has been certified for this implementation. Manual
acceptance must verify the actual returned RTSPS/SRTP behavior and certificate
chain with the shipped Jellyfin FFmpeg, decoded H.264/HEVC video, audio on/off,
wired/Wi-Fi telemetry, multiple viewers/cameras, camera reboot/disconnect recovery,
each selected output and Windows/Linux-container deployments. Use the repository
streaming-sweep skill for hardware certification work; do not put live checks in
ordinary tests or CI.

The Web host composes this adapter; TUI composition is not included in this
initial implementation. PTZ, talkback, recordings, motion events, cloud access,
package-camera secondary channels and automatic Protect reconfiguration are
outside its scope.
