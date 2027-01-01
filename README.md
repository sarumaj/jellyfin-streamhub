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
  the phone, to cast from. The TV chosen last comes first next time, preselected
  ([Play on TV](#play-on-tv)).
- **The phone as the remote:** where tv-bridge sees the TV's app, the question *Did you watch
  …?* comes when the provider's app left the TV or the TV went to standby: on the phone's open
  Jellyfin page, else the next time Jellyfin opens.
- **Mediathek** (Germany, optional): an ARD or ZDF title of the catalog gets *Save from the
  Mediathek*, which lists its videos there now (MediathekViewWeb's index; clips, audio
  description and sign language left out). A chosen one is downloaded in the background with its
  subtitles into two libraries the plugin makes, *Mediathek films* and *Mediathek series* (an
  episode named by its broadcast date), and stays when the Mediathek takes it down. A provider
  is a Mediathek by its setting `Mediathek` (`ARD`, `ZDF`). Saving for private use is allowed in
  Germany.
- **Feeds** (optional): videos that play as they are (MP4 at addresses anyone may fetch), from a
  feed in StreamHub's format ([Feeds](#feeds)), each feed in a library of its own. Jellyfin plays
  them itself, with their subtitles. Where enabled, *Save to the library* downloads one into a
  library of saved videos, where it stays when the feed drops it.
- **Share links** (optional): the programs a share link with an access code opens (supported: JW
  Stream's), in a library while the link works ([Share links](#share-links)); a program can be
  saved into a library of its own, where it stays after the link expires.

Nothing of the providers' streams passes through Jellyfin: their copy protection lets only their
own players play them. StreamHub never touches a stream.

## Screenshots

In Jellyfin 12.4's web client, with invented titles: the catalog came from a stand-in for TMDB,
the posters were drawn for the demo, and the TVs have no tv-bridge behind them.

The catalog's two libraries on Jellyfin's home page, beside any of your own.

![Jellyfin's home page with the Streaming films and Streaming series libraries](docs/screenshots/catalog.png)

A catalog title: under its buttons, the provider it streams on.

![A catalog series' page, marked Netflix, with its play button](docs/screenshots/title.png)

**Play** with TVs set up: this device, or one of the TVs.

![The question where to watch a film: on this device, the living room TV or the bedroom TV](docs/screenshots/play-where.png)

The plugin's settings page opens with the sync's status and its last runs.

![The settings page: the last sync, titles per provider, Sync now and the last runs](docs/screenshots/settings.png)

## Install

Requires Jellyfin 12.4 or later.

1. In Jellyfin's dashboard, *Plugins*, *Repositories*, add the repository
   `https://git.ciepiela.org/dawid/jellyfin-streamhub/raw/branch/main/manifest.json`
   (a release appears there once its manifest pull request is merged, see Releases).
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

## Play on TV

With tv-bridge and TVs in the settings, **Play** on a catalog title asks where: *On this device*
or one of the TVs. The TV chosen last on this device (the browser, or the app) comes first,
preselected, for one tap; *On this device* and the other TVs stay one tap away, and *Stop
suggesting …* forgets the choice. It is kept per user, in the web client's storage.

After *Play on TV*, tv-bridge watches the TV where it can, and the plugin keeps the question *Did
you watch …?* for the user who pressed Play (only theirs: each question is looked up with the
user's own session):

| The TV                                       | The question comes                                                         |
| -------------------------------------------- | -------------------------------------------------------------------------- |
| Android TV, Google TV                        | once the provider's app left the screen for 20 seconds, or the TV slept    |
| Apple TV, AirPlay paired too (optional)      | once the app stopped playing for 20 seconds, or the Apple TV slept         |
| Apple TV, Companion only                     | on returning to Jellyfin (20 seconds or later), or once the Apple TV slept |
| A TV that reports no app, an older tv-bridge | on returning to Jellyfin (20 seconds or later), as before the watch        |

- While the Jellyfin page is open (the phone unlocked), it asks the plugin every 15 seconds and
  shows the question there. A locked phone, or a closed app: the question waits, and comes the
  next time Jellyfin opens, on any of the user's devices.
- *Watched* marks the title (for a series, the next episode), *Not yet* dismisses it; either way
  the plugin forgets it (after *Watched* only once the mark is saved). A new *Play on TV*
  replaces the user's last question, a new launch on the same TV ends that TV's watch, and a
  question is forgotten after a day.
- A watch lasts 4 hours at most (tv-bridge's `watch_minutes`), and the plugin waits 6 hours at
  most for tv-bridge to say it ended: after that, or when tv-bridge no longer knows the watch
  (restarted), the question is asked anyway. tv-bridge's setting `"watch_minutes": 0` turns the
  watch off.
- The plugin asks tv-bridge about a watch at most every 10 seconds, whoever asks it. The sessions
  are kept in `tv-sessions.json` in the plugin's data folder. The endpoints (signed in, the
  caller's own sessions only): `GET /StreamHub/Tv/Pending`, `DELETE /StreamHub/Tv/Sessions/{id}`.

## Settings

| Setting              | What                                                                                  |
| -------------------- | ------------------------------------------------------------------------------------- |
| TMDB API key         | TMDB's v3 key or v4 read access token; without it, no catalog                         |
| Region, language     | whose offers count (e.g. US, GB, DE), and the metadata's language                     |
| Popular films/series | how many of each provider's most popular titles the catalog holds                     |
| Grace days           | how long a title no provider offers any more stays, marked                            |
| Providers            | in order of preference (presets: Netflix, Disney+, Prime Video, Apple TV, Paramount+) |
| tv-bridge, TVs       | the sidecar's address (and a second one as its fallback), its key and your TVs        |
| Mediathek            | whether ARD and ZDF videos can be saved, and into which folder                        |
| Feeds                | each feed's key, library and source (a file or an http(s) address)                    |
| Feed saving          | whether a feed's video can be saved, into which folder and library                    |
| Share links          | the links (label, best quality), their library, saving and its folder and library     |

A provider names its TMDB ids, the kinds of offer that count (subscription, free, with ads), its
title pages (`{id}`: its own id, which Wikidata's property gives) and its search (`{title}`),
and its TV apps.

## Feeds

A feed lists videos that play as they are: MP4 (or another format Jellyfin plays) at an address
anyone may fetch, without copy protection. StreamHub knows no source of its own: something else
writes the feed, from wherever the videos come from and as far as that source allows it, and
StreamHub reads it from its file or address (setting *Source*). The task *Sync the feeds* (daily
at 5:00, or at once in the dashboard's Scheduled Tasks) keeps each feed's library: a home videos
library of the feed's *Library* name, made by the plugin, below the catalog's folder in
`feeds/<key>`, its collections as folders. Per video a folder `Title [id]` with a `.strm` file
holding the address, an NFO (title, description, date), its picture (`folder.jpg`) and
subtitles. A video the feed no longer lists goes; a renamed or moved one keeps its folder. A feed
that cannot be read keeps its library as it was, and the task reports the failure.

```json
{
  "items": [
    {
      "id": "lesson-11",
      "title": "A lesson",
      "overview": "What it is about.",
      "collection": "Children/Lessons",
      "published": "2026-10-19",
      "image": "https://cdn.example.org/lesson-11.jpg",
      "video": "https://cdn.example.org/lesson-11_720p.mp4",
      "subtitles": {"en": "https://cdn.example.org/lesson-11.vtt"}
    }
  ]
}
```

- `id`: unique and lasting within the feed; `title` and `video` (http or https) are required.
- `collection`: the folders it is in, `/` between them; empty: the library's top.
- `published`: a date (`YYYY-MM-DD`; a longer ISO time is cut); `duration`: its length in
  seconds (optional).
- `image`: a JPEG or PNG; `subtitles`: WebVTT, SubRip or TTML/EBU-TT-D (converted to SubRip) by
  language code. Both are fetched once.

**Saving** (setting *Feed saving*, off by default): a feed video's page then has *Save to the
library*, for everyone who sees it. The video is downloaded once, in the background (the
Mediathek's queue: one at a time, three tries), to the saved videos' folder in the feed's folders
(`<folder>/<feed's library>/<collection>/Title [id]/Title.mp4`), with its NFO, picture and
subtitles, in a home videos library of its own (*Saved videos*, made by the plugin). It stays
when the feed drops the video; the page then says *Saved in the library*.

Check the source's terms before writing a feed for it: StreamHub only plays what the feed lists,
and saves what someone chooses.

## Share links

A share link opens a set of programs with an access code; the one kind StreamHub knows is JW
Stream's (enter the share link you were given). Off until an administrator adds a link.

- **Settings** (*Share links*): any number of links, added, edited and removed at any time, each
  with a label (its folder in the library) and the best quality to play and save (default 720p).
  A new link is checked on save: its form, and whether its code logs in. The page never shows a
  code again; a row keeps its code until it is removed or a new link is entered in it. A save
  syncs the links at once.
- **The library** (*Shared programs*, home videos, made by the plugin): a folder per link, a
  video per program with its title (built from the program's metadata), date, length and
  chapters (in the description), subtitles where the site has any. The task *Sync the share
  links* keeps it: at Jellyfin's start, every six hours, and when the links change.
- **Playing:** each play gets a freshly signed MP4 address from the site (byte ranges, so seeking
  works). A program's `.strm` file holds the plugin's own address on the server
  (`/StreamHub/Shared/Play/…`, signed with the plugin's key), which redirects to it; the
  PlaybackInfo the apps read gets the signed address in its place, and Jellyfin's own *Download*
  redirects to one where saving is allowed (else 404), never handing out the `.strm` file.
- **Expiry:** a link whose code no longer logs in is marked on the settings page with the time it
  started failing, and its programs leave the library. A link that fails otherwise (the site
  down, an unexpected answer) keeps its programs and is marked too.
- **Saving** (setting *Let people save a program*, on by default): *Save to the library* on a
  program the site allows downloading, for people Jellyfin allows downloads, while its link
  works, downloads it in the background (the Mediathek's queue) into *Saved shared programs*
  (`<folder>/<label>/<program>/…`), where it stays.

**Seeding:** a deployment may name a JSON file in the environment variable
`STREAMHUB_SHARE_LINKS_FILE` (`[{"url": …, "label": …, "maxHeight": …}]`); at each sync, a link of
it the settings have not seeded before is added to them once, so later edits and removals on the
settings page stay.

**Privacy:** the codes are credentials. They are kept in the plugin's settings file (and a seed
file, if one is used), sent only to the site, and never logged, shown again or given to the web
client; the links are named by their label and an id derived from the code with the plugin's own
key (`share-links.key` in its data folder). Requests go to the site one at a time under the
plugin's own user agent, with a pause between them and growing waits after errors; the listings
are kept between syncs, a signed address is reused while it holds. No telemetry.

Use a share link only as its owner allows.

## Releases

The release bot tags a version (`vX.Y.Z`) from the Conventional Commits since the last one and
writes its section of [CHANGELOG.md](CHANGELOG.md) (Commitizen, `.cz.toml`). The tag's workflow
(`.forgejo/workflows/release.yml`) tests and builds the plugin with that version, publishes
`jellyfin-streamhub_X.Y.Z.zip` (the assembly and its `meta.json`) and `tv-bridge_X.Y.Z.tar.gz`
as the release's files, and pushes tv-bridge's image
(`git.ciepiela.org/dawid/streamhub-tv-bridge:X.Y.Z` and `:latest`; it needs the repository's
secret `PACKAGES_TOKEN`, a token that may write packages).

main is protected, so the workflow does not push to it: it adds the version with the zip's MD5
to `manifest.json` in a pull request from the branch `release-manifest`
(*chore(release): vX.Y.Z in the plugin manifest*), which a further release joins while it is
open. The workflow pushes that branch with git and its own token; it needs no other secret.
Jellyfin's plugin catalog offers a new version once that pull request is merged.

The release's files are reproducible: the same tag builds the same bytes (a deterministic build
with mapped paths, the tag's commit time in `meta.json` and the zip). A release's files and
image are never replaced silently, since deployments pin their checksums. Run again (by hand:
*Run workflow* with the tag), the workflow keeps the files that are the same and the image that
is there, and stops at a file with other content. *replace* replaces them; then update the
pinned checksums.

## Data and responsibility

The catalog's data comes from TMDB (themoviedb.org; this product uses the TMDB API but is not
endorsed or certified by TMDB), its availability from JustWatch through TMDB, the providers'
own ids from Wikidata. Check the providers' and TMDB's terms where you use it.

## License

GPL-3.0-or-later ([LICENSE](LICENSE)), as Jellyfin's.
