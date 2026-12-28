# jellyfin-streamhub

A Jellyfin plugin (C#, .NET 10, Jellyfin 12.4's packages): a catalog of streaming services'
titles in Jellyfin, a web script that hands a title to the provider's app or a TV, and a
sidecar for the TVs.

## Layout

- `src/Jellyfin.Plugin.StreamHub/`: the plugin.
  - `Plugin.cs`: the plugin, its settings page; `Configuration/`: the settings, the provider
    presets, `configPage.html`.
  - `Injection/`: the middleware that adds the web script to the web client's page.
  - `Api/`: the script's endpoints (`/StreamHub/…`).
  - `Catalog/`: the catalog: TMDB's and Wikidata's clients, the sync (`CatalogSync`, no Jellyfin
    types: tested with a stand-in), Jellyfin's side (`CatalogLibrary`: libraries, marks), the
    metadata provider that keeps the marks (`CatalogMarks`), the scheduled task.
  - `Mediathek/`: MediathekViewWeb's search, the subtitles' conversion (TTML to SubRip), the
    downloads (a background service with its queue in the plugin's data folder).
  - `Feeds/`: the feeds' format, the sync of a feed's folder (`FeedSync`, no Jellyfin types:
    tested with a stand-in), the scheduled task that also makes the feeds' libraries, and where a
    saved feed video goes (`FeedSaves`); the download is the Mediathek's queue.
  - `Web/streamhub.js`: the web client's script (embedded).
- `tests/Jellyfin.Plugin.StreamHub.Tests/`: xUnit v3 (Microsoft.Testing.Platform).
- `build/meta.json`: the plugin's metadata in its zip and the manifest; `scripts/`: the release's
  packaging (`package.sh`: reproducible, the same tag gives the same bytes), publishing
  (`publish.sh`: keeps a release's existing files, replaces them only with `REPLACE=true`),
  manifest (`manifest.py`) and the manifest's pull request (`manifest_pr.py`, pushes its branch
  with git); `manifest.json`: the plugin repository Jellyfin reads, changed only through the
  release workflow's pull requests (main is protected: CI never pushes to it).
- `tests/scripts/`: the release scripts' tests (unittest, stand-ins of Forgejo's API, a bare Git
  remote).
- `tv-bridge/`: the sidecar for *Play on TV* (Python: `tv_bridge.py`, its image, its packages
  in `requirements.in`, compiled by pip-compile to `requirements.txt` with hashes, unittest
  tests). It only talks to the TVs; the plugin (`Api/TvController.cs`) checks the session and
  decides what opens.

## Rules

- General: no names of one deployment (hosts, people, domains) in code, docs or examples;
  examples use `example.org` and the documentation addresses (`192.0.2.0/24`).
- No token, API key or password in logs, errors or the web client.
- Jellyfin's assemblies are referenced with `ExcludeAssets="runtime"`: never shipped.
- The settings are kept by Jellyfin's XmlSerializer: lists are settable, without defaults that
  a load would add to (`Initialized` puts the presets in once).
- SPDX header `GPL-3.0-or-later` on every source file.
- Commits are Conventional Commits, without co-author or attribution lines.
- CI's tools and images are pinned to releases (images also to digests).
- Markdown: lines of at most 100 characters (tables and code excepted), tables aligned.

## Checks

```sh
dotnet build -c Release
dotnet test
dotnet format --verify-no-changes
npx --yes markdownlint-cli2@0.24.2 "**/*.md"
go run github.com/rhysd/actionlint/cmd/actionlint@v1.7.9 .forgejo/workflows/*.yml  # Forgejo's own keys aside
python -m unittest discover -s tv-bridge/tests   # with tv-bridge/requirements.txt installed
python -m unittest discover -s tests/scripts     # needs curl
```
