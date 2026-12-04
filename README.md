# StreamHub for Jellyfin

A Jellyfin plugin that makes Jellyfin the one place to browse what your streaming services
offer: a catalog of their titles, with posters, descriptions and your watched marks beside your
own library. A catalog title has no video: **Play** opens it in the provider's own app or site,
or on your TV, and back in Jellyfin you are asked whether you watched it.

**Status:** the plugin, its settings, the web script, the catalog, *Play on TV* and saving
from the German Mediathek work; releases come from the release bot ([Releases](#releases)).

## What it does

- **The catalog:** for each provider you subscribe to, its most popular films and series in
  your region (TMDB's discover, which uses JustWatch's availability data), and titles you name,
  as placeholders in two libraries the plugin makes (*Streaming films*, *Streaming series*).
  Jellyfin fetches their metadata and artwork as for any title. A scheduled task (*Sync the
  streaming catalog*, daily at 4:30) keeps it: a title the provider no longer offers is marked,
  then goes after the grace days. Each title carries its provider (tags `streamhub`,
  `provider:<key>`, provider ids `StreamHub` and `StreamHubId`, the provider's own id from
  Wikidata), set again by the plugin's metadata provider whenever Jellyfin refreshes it.
- **The handoff:** the plugin adds a small script to Jellyfin's web client (and so to the
  Android and iOS apps, which show it): **Play** on a catalog title opens the provider's page of
  it, or its search where no id is known. On a phone, the page opens in the provider's app.
- **Watched:** back in Jellyfin, the question *Did you watch …?* marks the title (for a series,
  the next episode) as watched.
- **Play on TV** (with [tv-bridge](tv-bridge/README.md), a small container in the home network):
  Play asks where; on an Android TV, Google TV or Apple TV the provider's app opens with the
  title (its page where the provider has a link, else the app). A TV that does not answer offers
  the phone, to cast from.
- **Mediathek** (Germany, optional): an ARD or ZDF title of the catalog gets *Save from the
  Mediathek*, which lists its videos there now (MediathekViewWeb's index; clips, audio
  description and sign language left out). A chosen one is downloaded in the background with its
  subtitles into two libraries the plugin makes, *Mediathek films* and *Mediathek series* (an
  episode named by its broadcast date), and stays when the Mediathek takes it down. A provider
  is a Mediathek by its setting `Mediathek` (`ARD`, `ZDF`). Saving for private use is allowed in
  Germany.

Nothing of the providers' streams passes through Jellyfin: their copy protection lets only their
own players play them. StreamHub never touches a stream.

## Install

Requires Jellyfin 12.4 or later.

1. In Jellyfin's dashboard, *Plugins*, *Repositories*, add the repository
   `https://git.ciepiela.org/dawid/jellyfin-streamhub/raw/branch/main/manifest.json`.
2. Install *StreamHub* from the catalog and restart Jellyfin.
3. In *Plugins*, *StreamHub*: your TMDB API key (themoviedb.org, *Settings*, *API*, free for
   personal use), your region, and the providers you subscribe to.

The script reaches the web client without any other plugin and without changing Jellyfin's
files: the plugin adds it to the page as Jellyfin serves it.

## Status and syncing now

The settings page opens with the sync's **Status**: whether it runs (with its progress), how many
titles the catalog holds per provider and how many are ending, the last 20 runs (when, how long,
how they ended, what they wrote, ended, removed and marked, with their notes and errors), and
**Sync now**, which starts the sync at once unless it runs already. The same is in the API for
administrators: `GET /StreamHub/Catalog/Status` and `POST /StreamHub/Catalog/Sync`. The runs are
kept in `catalog-runs.json` in the plugin's data folder; an error is kept without the TMDB key.

## Settings

| Setting              | What                                                                                  |
| -------------------- | ------------------------------------------------------------------------------------- |
| TMDB API key         | TMDB's v3 key or v4 read access token; without it, no catalog                         |
| Region, language     | whose offers count (e.g. US, GB, DE), and the metadata's language                     |
| Popular films/series | how many of each provider's most popular titles the catalog holds                     |
| Grace days           | how long a title no provider offers any more stays, marked                            |
| Providers            | in order of preference (presets: Netflix, Disney+, Prime Video, Apple TV, Paramount+) |
| tv-bridge, TVs       | the sidecar's address, its key and your TVs (name, label, kind), for *Play on TV*     |
| Mediathek            | whether ARD and ZDF videos can be saved, and into which folder                        |

A provider names its TMDB ids, the kinds of offer that count (subscription, free, with ads), its
title pages (`{id}`: its own id, which Wikidata's property gives) and its search (`{title}`),
and its TV apps.

## Releases

The release bot tags a version (`vX.Y.Z`) from the Conventional Commits since the last one and
writes its section of [CHANGELOG.md](CHANGELOG.md) (Commitizen, `.cz.toml`). The tag's workflow
(`.forgejo/workflows/release.yml`) tests and builds the plugin with that version, publishes
`jellyfin-streamhub_X.Y.Z.zip` (the assembly and its `meta.json`) as the release's file, adds the
version with the zip's MD5 to `manifest.json` on main, and pushes tv-bridge's image
(`git.ciepiela.org/dawid/streamhub-tv-bridge:X.Y.Z` and `:latest`; it needs the repository's
secret `PACKAGES_TOKEN`, a token that may write packages). Jellyfin's plugin catalog offers a
new version from the manifest.

## Data and responsibility

The catalog's data comes from TMDB (themoviedb.org; this product uses the TMDB API but is not
endorsed or certified by TMDB), its availability from JustWatch through TMDB, the providers'
own ids from Wikidata. Check the providers' and TMDB's terms where you use it.

## License

GPL-3.0-or-later ([LICENSE](LICENSE)), as Jellyfin's.
