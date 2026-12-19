# M3U playlist input, guide and output

Lineup can use an HTTP or HTTPS M3U playlist as a Physical Device. Each playlist
entry becomes a channel that can be subscribed by any virtual output, guide
source or the Web Player, like a tuner channel. An XMLTV guide source supplies
program data for those channels, and an M3U playlist virtual output publishes
any Lineup lineup to M3U-capable players.

## Setup

1. In **Settings > Physical Devices**, add **M3U playlist**.
2. Enter the **Playlist URL**. It must be an absolute `http://` or `https://`
   address without embedded `user:password@` information. Credentials that
   providers place in the query string are supported; the URL is stored as a
   secret, never shown again, and omitted from diagnostics and status. Leave
   the field blank on later edits to keep the saved URL.
3. Optionally set an **HTTP user agent** if your provider requires one.
4. Set **Maximum source streams** to the number of simultaneous streams your
   provider allows (1-255, default 2). Lineup shares one acquisition across
   viewers of the same channel and rejects new channels when the limit is
   reached.
5. Choose **Channel numbering**:
   - **Use playlist numbers** keeps each entry's `tvg-chno` (or
     `channel-number`) the first time it appears. Entries without a number, or
     whose number is already used, are numbered sequentially from **First
     sequential channel number**, skipping numbers the playlist uses.
   - **Number sequentially** ignores playlist numbers.
6. Use **Test & Identify** to download the playlist and report its host,
   channel count, skipped entries and whether it advertises a guide.

The TUI exposes the same fields through its descriptor-driven source editor.

## Channels and identities

Supported playlist syntax is extended M3U (`#EXTM3U` header required) with
`#EXTINF` attributes `tvg-id`, `tvg-name`, `tvg-logo`, `tvg-chno`,
`channel-number` and `group-title`, plus `#EXTGRP` and `#EXTVLCOPT`
`http-user-agent`/`http-referrer` options and Kodi-style
`url|User-Agent=...&Referer=...` suffixes. Relative stream URLs resolve against
the playlist location. Entries whose URL is missing, invalid or uses an
unsupported scheme are skipped and counted. Playlists are limited to 32 MiB and
50,000 entries.

Each channel's identity is its `tvg-id` the first time that identifier appears,
so guide data keyed by XMLTV channel identifiers binds automatically. Duplicate
or missing identifiers receive a stable generated `m3u:` key derived from the
identifier, name and occurrence. Stream URLs are never part of an identity,
so providers that rotate URL tokens keep the same channels, subscriptions and
preferences. Logos, groups and identifiers are retained as channel metadata.

## Streaming

Stream URLs may use `http`, `https`, `rtsp`, `rtsps`, `udp` or `rtp`.
Progressive HTTP(S) MPEG-TS is relayed directly with every elementary stream
intact. HLS (`.m3u8`), other containers and non-HTTP schemes are remuxed to
MPEG-TS by an owned FFmpeg process restricted to the protocols that scheme
needs; it copies the first video stream and all audio streams without
transcoding, so subtitle and data streams from those sources are not carried.
Startup must deliver usable media within 30 seconds.

HTTP 401 and 403 responses are reported as invalid input, 404 and 410 as a
missing channel, and other failures as a retryable unavailable source. FFmpeg
failures are reported with safe messages rather than URL-bearing stderr. The
`m3u://` diagnostic URI identifies a channel by device and key only.

## Certificates

HTTPS and RTSPS certificates are validated by default. **Skip certificate
validation (insecure)** disables certificate and host-name checks for this
source's connections only; an impersonated server could then capture playlist
credentials. Use it only on a trusted network.

For HLS sources, only Lineup's playlist download and FFmpeg's first connection
are verified. FFmpeg does not apply certificate verification to the variant
playlists and media segments it then downloads, so those connections are not
verified even when validation is enabled.

## XMLTV guide

Add an **M3U XMLTV guide** in **Settings > Guide Sources** and subscribe it to
one or more M3U playlist devices.

- **XMLTV guide URL** overrides the guide. Leave it unset to use the `url-tvg`
  (or `x-tvg-url`) guide URLs advertised by the subscribed playlists; the
  playlist is downloaded first if it has not been loaded yet. The URL is a
  secret like the playlist URL, and **Use playlist guide instead** removes a
  saved override.
- Guides may be plain or gzip-compressed XML. Each download must finish within
  10 minutes; documents with a DTD, more than 1 GiB of characters or more than
  1,000,000 programmes are rejected.
- By default only XMLTV channels whose `id` matches a subscribed playlist
  entry's `tvg-id` are imported, so each imported channel binds automatically
  to the playlist channel with the same identity. **Import all guide channels**
  imports every channel for manual mapping.
- When several advertised guides describe the same channel, the first guide
  wins. A refresh that imports no channels fails rather than replacing the
  stored guide.
- Channel numbers come from `lcn`, then a numeric `display-name`, then the
  XMLTV channel identifier. Programmes keep titles, episode titles,
  descriptions, categories, `onscreen` or `xmltv_ns` episode numbers,
  first-airing markers, credits and other XMLTV metadata.
- The source refreshes on the configured guide refresh interval and uses its
  own optional HTTP user agent and certificate-validation setting.

## Playlist output

Add an **M3U playlist** output in **Settings > Virtual Devices** to publish a
virtual lineup as an extended M3U playlist with MPEG-TS stream links. Access is
open on the network, like an HDHomeRun output; do not expose it beyond trusted
clients.

- On the management host the playlist is served at
  `/m3u/{virtual-device-id}/playlist.m3u` and channels at
  `/m3u/{virtual-device-id}/stream/{channel-number}`. Turn on **Use a dedicated
  listener** under **Output Hosting** to serve the same output from its own isolated worker
  at `/playlist.m3u` and `/stream/{channel-number}` on the configured binding.
- The **API Endpoints** card shows the playlist URL for the selected hosting mode,
  with copy and open actions.
  **Advertised base URL** (management host only) replaces the request address
  in stream links, for example behind a reverse proxy; dedicated listeners use
  their public base URL.
- **XMLTV guide URL** is written as the playlist's `url-tvg` attribute. Pick an
  enabled XMLTV guide output to fill it in. Entries carry
  `tvg-id="lineup.channel.{number}"`, matching Lineup's XMLTV outputs, plus
  `tvg-chno`, `tvg-name`, the channel group and its `http(s)` logo. Because the
  playlist is unauthenticated, logo URLs with a query string or embedded
  credentials, which may carry provider tokens, are omitted.
- Streams use the same virtual output transcoding, connection limits and
  physical-device priority as other outputs. A dedicated worker reads its
  configuration at startup and restarts when the output is edited.
