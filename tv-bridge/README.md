# tv-bridge

StreamHub's sidecar for *Play on TV*: it opens a title in the streaming provider's app on an
Android TV, Google TV or Apple TV (tvOS 15 or later), waking the TV first. StreamHub (the
Jellyfin plugin) decides what to open; tv-bridge only talks to the TVs, as their remote apps do:

- **Android TV, Google TV:** Android TV's remote protocol (`androidtvremote2`, the Google TV
  app's): it hands the TV the title's link, which the provider's app claims, or the app's Play
  Store id. No developer options needed.
- **Apple TV:** the Companion protocol (`pyatv`, the iPhone's remote): it opens the link, or the
  app by its bundle id when tvOS refuses the link.

After a launch, it can watch the TV until the title's app leaves it ([The watch](#the-watch)),
so StreamHub asks *Did you watch …?* at the right time.

## Run

Run it where it reaches the TVs: in the home network, or on a host routed to it. Its port needs
to be reachable by Jellyfin only.

```yaml
services:
  tv-bridge:
    image: git.ciepiela.org/dawid/streamhub-tv-bridge:latest
    environment:
      TV_BRIDGE_TOKEN: a-long-random-shared-key
    volumes:
      - ./settings.json:/etc/tv-bridge/settings.json:ro
      - tv-bridge:/data
    ports:
      - "8080:8080"
volumes:
  tv-bridge: {}
```

`settings.json` names the TVs (a fixed address each, in the router):

```json
{"tvs": [
  {"name": "living", "label": "Living room", "kind": "android", "address": "192.0.2.10"},
  {"name": "box", "label": "Apple TV", "kind": "apple", "address": "192.0.2.11"}
]}
```

Then pair each TV once, the TV on: `docker compose exec -it tv-bridge tv-bridge pair living`
asks for the PIN the TV shows (for an Apple TV also `tv-bridge pair box airplay`, optional: see
[The watch](#the-watch)). `tv-bridge apps box` lists an Apple TV's apps and their bundle
ids; `tv-bridge launch living https://www.netflix.com/title/80100172` tries one.

In StreamHub's settings: tv-bridge's address (`http://tv-bridge:8080`), the same key, and the
TVs (name, label, kind).

## Finding the TVs

In the TVs' own network, `"discover": true` in `settings.json` lets tv-bridge find them itself
(mDNS: an Apple TV's Companion service, an Android TV's remote service), so a TV needs no fixed
address. An Apple TV is recognised by its pairing, before that by its name; an Android TV by the
name it announces (`label`, or `mdns_name` where it differs). `tv-bridge discover` lists what it
finds. The addresses found are kept in `learned.json`; a TV's `address` becomes optional.

mDNS needs the host's network: in Docker `network_mode: host`, or without Docker in a virtual
environment (each release has `tv-bridge_X.Y.Z.tar.gz`: the program and its pinned packages,
`pip install --require-hashes --no-deps -r requirements.txt`; Python 3.11 or later, 64-bit).
`TV_BRIDGE_HOST` sets the address it listens on.

## The watch

StreamHub asks for a watch with each launch (`"watch": true`). tv-bridge keeps the TV's connection
open and follows what the TV itself pushes (no polling of the TV):

| TV                       | What it reports (library)                                                                   | The watch ends                                                           |
| ------------------------ | ------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------ |
| Android TV, Google TV    | the app in front and the power (androidtvremote2: current app, is on, available)            | the app away 20 s, standby, the TV unreachable 20 s                      |
| Apple TV, AirPlay paired | what plays, in which app (pyatv: MRP's push updates through AirPlay), the power (Companion) | the app playing or paused no more for 20 s, standby, the connection lost |
| Apple TV, Companion only | the power (pyatv: Companion's SystemStatus), the connection                                 | standby, the connection lost                                             |

- The app to watch is the launch's app (its Play Store id or bundle id), or, for a link alone, the
  first app the TV reports after it. Apps before the title's appears do not count.
- An app not reported within 60 seconds (Android TV) or 10 minutes (Apple TV: it reports an app
  only once it plays) leaves the watch seeing none (`"app": false`): StreamHub then asks on
  returning to Jellyfin, as without a watch.
- One watch per TV, and one launch per TV at a time: a new launch there ends the watch before
  once it opened something (`replaced`); a failed one leaves it. A watch lasts
  `watch_minutes` at most (240; `0`: no watches) and is answered for an hour after it ended.
  Watches are kept in memory only: after a restart StreamHub asks anyway.
- An Apple TV reports its app only with AirPlay paired too, once, beside Companion:
  `tv-bridge pair box airplay` (the PIN the TV shows). Without it, only standby ends the watch.
- On an Android TV that shows *Use keyboard on mobile device* the app is not reported (the
  protocol's keyboard messages carry it); standby still is.

## Two tv-bridges

A tv-bridge in the home network finds the TVs, but is down when the home is offline; one on a
server routed to the TVs stays up, but cannot find them. Both together: the home one first, the
server's as StreamHub's fallback (*A second tv-bridge*), the same key for both.

- The fallback sets `"peer_url"` to the home one's address. Every `sync_seconds` (300) it copies
  the home one's pairings and the addresses it found (`GET /state`), so the TVs are paired once,
  at home, for both.
- The fallback reaches the TVs at the addresses of its settings (the routed ones). Where the home
  one found a TV elsewhere, the fallback could not reach it: `GET /status` shows it
  (`mismatch`), and `GET /metrics` as `tv_bridge_address_mismatch`, for an alert.
- StreamHub asks the main one's `/health` first (2 seconds) and sends the launch to the fallback
  when it does not answer.

## Dependencies

`requirements.in` names the packages tv-bridge needs itself; `requirements.txt` is compiled from
it by [pip-tools](https://pip-tools.readthedocs.io/)' `pip-compile`, every package (theirs too)
at an exact version with its files' hashes, as the image and a release's archive install it. To
add or update one, edit `requirements.in` and compile again, with the image's Python (3.15) and
the pip-tools that CI pins (`.forgejo/workflows/test.yml`, job `tv-bridge`); CI fails when the
two files disagree:

```sh
cd tv-bridge && python3.15 -m venv /tmp/pip-tools
/tmp/pip-tools/bin/pip install pip==26.3 pip-tools==7.7.0
/tmp/pip-tools/bin/pip-compile --generate-hashes --strip-extras --allow-unsafe \
  --output-file=requirements.txt requirements.in
```

pip-compile keeps the versions already in `requirements.txt`; `--upgrade-package <name>` raises
one (with what it needs), `--upgrade` all. Renovate does the same in its pull requests.

## API

`POST /launch` with the header `X-TV-Bridge-Token` and `{"tv": "living", "link": "https://…",
"app": "com.netflix.ninja"}` (a link, an app or both): `200 {"mode": "link" | "app"}` (what was
opened), `409` the TV is not paired, `504` it does not answer, `502` it refused. With `"watch":
true` also `"watch": "<id>"`; `GET /watch/<id>` (with the key) then answers `{"state": "watching" |
"ended", "reason": "app" | "standby" | "lost" | "timeout" | "replaced", "app": true | false}`
(`app`: whether it sees the TV's app), `404` for a watch it does not know. `GET /health`.
With the key also: `GET /state` (the pairings and the addresses found, for the peer), `GET /status`
(each TV's configured and found address, whether they differ, whether paired), `GET /metrics`
(the same for Prometheus). The key also as HTTP Basic's password (any user name).

An Apple TV may not answer the scan (unicast mDNS) from another network: tv-bridge then uses its
Companion port (`port`, default 49153).
