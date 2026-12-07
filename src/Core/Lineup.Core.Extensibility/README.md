# Lineup.Core.Extensibility

`Lineup.Core.Extensibility` is the stable compile-time boundary between the Lineup host and independently composable plugins.

It contains plugin-facing interfaces, portable validation behavior, and narrow host capabilities. Shared identifiers, configuration records, normalized guide models, and streaming DTOs live in `Lineup.Core.Common`.

`Lineup.Core.Extensibility` references only `Lineup.Core.Common` and does not contain persistence, catalogs, orchestration, settings services, or presentation behavior.

Production plugins may reference this project and designated support libraries in the same provider family, but must not reference `Lineup.Core`.

## Independent source lifetime and composition capabilities

`IPhysicalStreamRetentionCapability.CanRetainSource` declares per-source eligibility for host-owned idle
retention. The query must be thread-safe, use local state and perform no I/O. It grants no fixed duration
or reserved capacity: Core applies configured bounds, resource admission, early reclamation and shutdown.
Adapters that do not implement it keep their existing acquisition policy; composed outputs retain their
separate output policy.

`IPhysicalStreamCompositionCapability` independently declares a channel's source dependencies and canonical
media revision, then opens a compositor using Core-owned source leases. It neither implies nor requires
idle retention. Video-grid tiles are optional compositor instructions, not a requirement for generic
composition. Providers own discovery and provider-specific interpretations; Core owns source sharing,
runtime identity, atomic admission, startup reservations and cleanup.
