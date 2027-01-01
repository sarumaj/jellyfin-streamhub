# Changelog

All notable changes to this project are documented in this file. The release bot writes each
version's section from the commits (Conventional Commits) and the hand-written Unreleased
section.

<!-- markdownlint-disable MD013 -->

## Unreleased

## 0.9.0 - 2027-01-01

### Added

- **Play on TV:** the TV chosen last (per user, on the device) comes first next time,
  preselected; *Stop suggesting …* forgets it.
- **Play on TV:** the question *Did you watch …?* when the title's app left the TV or the TV went
  to standby, without reopening Jellyfin: tv-bridge watches the TV after the launch (Android TV:
  the app in front and the power; Apple TV: the power, and what plays with AirPlay paired too),
  the plugin keeps each user's question until answered (`GET /StreamHub/Tv/Pending`, `DELETE
  /StreamHub/Tv/Sessions/{id}`), and the open page asks every 15 seconds, else the next time
  Jellyfin opens. Where the TV reports no app, the question comes on returning, as before.
- **tv-bridge:** `"watch": true` on `/launch` and `GET /watch/<id>`; `watch_minutes` (240, `0`:
  off); `tv-bridge pair <apple tv> airplay` for the Apple TV's app.

### Fixed

- **tv-bridge:** waking a sleeping Apple TV no longer fails (Companion cannot wait for the new
  power state in pyatv): it wakes it, then waits a moment.

### Dependencies

- update docker.io/library/python:3.15.3-slim-trixie docker digest to 0f67aa5

## 0.8.0 - 2026-12-29

### Added

- **share links:** the programs of share links with an access code (JW Stream's) in a library
  while the link works: links entered in the settings (any number, a label and best quality
  each, checked on save, editable at any time, codes never shown again), optionally seeded once
  each from a file (`STREAMHUB_SHARE_LINKS_FILE`); signed MP4 addresses at each play; an expired link is marked and
  its programs leave the library; a program can be saved into a library of its own.
- **feeds:** an item's `duration` (seconds) goes into its NFO and gives its video a length.

## 0.7.5 - 2026-12-28

### Dependencies

- update all patch dependencies

## 0.7.4 - 2026-12-21

### Dependencies

- update dependency multidict to v7.3.0
- update dependency urllib3 to v2.8.1
- update dependency tinytag to v2.3.3
- update all non-major dependencies

## 0.7.3 - 2026-12-14

### Dependencies

- update all patch dependencies

## 0.7.2 - 2026-12-07

### Fixed

- **web:** mark remote HLS PlaybackInfo responses direct-playable

## 0.7.1 - 2026-12-07

### Fixed

- **web:** advertise HLS video DirectPlayProfile for browser playback of .m3u8 feeds

## 0.7.0 - 2026-12-07

### Added

- **catalog:** support per-provider TMDB watch region

## 0.6.0 - 2026-12-07

### Added

- **feeds:** save HLS and DASH feed streams via lossless ffmpeg remux
- **feeds:** convert TTML/EBU-TT-D feed subtitles to SubRip

### Fixed

- **feeds:** skip Save to the library for HLS and DASH playlists

### Dependencies

- pin docker/dockerfile docker tag to 572cebb

## 0.5.2 - 2026-12-05

### Fixed

- **release:** check HTTP status before parsing existing release JSON
- **tv-bridge:** add missing six==1.17.0 requirement

## 0.5.1 - 2026-12-05

### Fixed

- **tv-bridge:** fix invalid srptools version

## 0.5.0 - 2026-12-05

### Added

- **tv-bridge:** finds the TVs in the home network itself (mDNS), and a second tv-bridge copies
  its pairings and found addresses as StreamHub's fallback; `tv-bridge_X.Y.Z.tar.gz` for a host
  without Docker

## 0.4.0 - 2026-12-04

### Added

- **feeds:** save a feed's video into the library

## 0.3.0 - 2026-12-04

### Added

- **feeds:** libraries of videos that play as they are, from a feed

## 0.2.0 - 2026-12-04

### Added

- **catalog:** the sync's status, its last runs and Sync now on the settings page

## 0.1.0 - 2026-12-04

### Added

- **release:** releases with a plugin manifest and tv-bridge's image
- **mediathek:** save ARD and ZDF videos into the library
- **tv:** Play on TV through tv-bridge, a sidecar of this repository
- **catalog:** the streaming catalog as a scheduled task
- the plugin, its settings, and the web script's handoff
