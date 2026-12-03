# tv-bridge

StreamHub's sidecar for *Play on TV*: it opens a title in the streaming provider's app on an
Android TV, Google TV or Apple TV (tvOS 15 or later), waking the TV first. StreamHub (the
Jellyfin plugin) decides what to open; tv-bridge only talks to the TVs, as their remote apps do:

- **Android TV, Google TV:** Android TV's remote protocol (`androidtvremote2`, the Google TV
  app's): it hands the TV the title's link, which the provider's app claims, or the app's Play
  Store id. No developer options needed.
- **Apple TV:** the Companion protocol (`pyatv`, the iPhone's remote): it opens the link, or the
  app by its bundle id when tvOS refuses the link.

## Run

Run it where it reaches the TVs: in the home network, or on a host routed to it. Its port needs
to be reachable by Jellyfin only.

```yaml
services:
  tv-bridge:
    image: git.ciepiela.org/dawid/jellyfin-streamhub/tv-bridge:latest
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
asks for the PIN the TV shows. `tv-bridge apps box` lists an Apple TV's apps and their bundle
ids; `tv-bridge launch living https://www.netflix.com/title/80100172` tries one.

In StreamHub's settings: tv-bridge's address (`http://tv-bridge:8080`), the same key, and the
TVs (name, label, kind).

## API

`POST /launch` with the header `X-TV-Bridge-Token` and `{"tv": "living", "link": "https://…",
"app": "com.netflix.ninja"}` (a link, an app or both): `200 {"mode": "link" | "app"}` (what was
opened), `409` the TV is not paired, `504` it does not answer, `502` it refused. `GET /health`.

An Apple TV may not answer the scan (unicast mDNS) from another network: tv-bridge then uses its
Companion port (`port`, default 49153).
