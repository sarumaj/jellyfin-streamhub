# Changelog

All notable changes to this project are documented in this file. The release bot writes each
version's section from the commits (Conventional Commits) and the hand-written Unreleased
section.

<!-- markdownlint-disable MD013 -->

## Unreleased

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
