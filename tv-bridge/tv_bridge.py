#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
"""tv-bridge: opens a title in a streaming provider's app on a TV, for StreamHub (a Jellyfin plugin).

Usage: tv-bridge serve | pair <tv> | apps <tv> | launch <tv> <link-or-app> | discover
(settings: $TV_BRIDGE_SETTINGS, the shared key: $TV_BRIDGE_TOKEN)

- serve: the HTTP API StreamHub calls. POST /launch {tv, link, app} (with the header
  X-TV-Bridge-Token): wakes the TV and opens the link in the app that claims it, or the app alone
  (by its id) when there is no link or the TV refuses it; answers {"mode": "link" | "app"}. 409:
  the TV is not paired; 504: it does not answer (off the network); 502: it refused. GET /health.
- pair: pairs with a TV once, with the PIN it shows (Android TV's remote protocol, Apple TV's
  Companion protocol); the keys stay in the data directory.
- apps: an Apple TV's apps and their bundle ids (for StreamHub's providers). launch: a test.
  discover: the TVs found in the network now, and at which addresses.

The TVs are reached at their addresses: run tv-bridge where it reaches them (the home network,
or a host routed to it). In the home network, with "discover": true, it finds them itself
(mDNS: Apple TV's Companion service, Android TV's remote service) and keeps their addresses
(learned.json); a TV's address in the settings is then only its fallback. A second tv-bridge
elsewhere ("peer_url": the first's address) pulls the first's learned addresses and pairings
(GET /state) every sync_seconds, so it works without its own pairing while the first is away,
at the addresses in its settings (the ones routed to it), and reports where they differ from
the learned ones (GET /status, /metrics).
"""

from __future__ import annotations

import asyncio
import base64
import dataclasses
import hmac
import ipaddress
import json
import logging
import os
import sys
import time
import urllib.parse
import urllib.request
from pathlib import Path
from typing import Any, cast

import pyatv
from aiohttp import web
from androidtvremote2 import (
    AndroidTVRemote,
    CannotConnect,
    ConnectionClosed,
    InvalidAuth,
)
from pyatv import conf, exceptions
from pyatv.const import PowerState, Protocol
from zeroconf import ServiceStateChange
from zeroconf.asyncio import AsyncServiceBrowser, AsyncServiceInfo, AsyncZeroconf

LOG = logging.getLogger("tv-bridge")
# How long a TV may take to answer, and to wake before the app is launched.
CONNECT_SECONDS = 8
WAKE_SECONDS = 4
# How long a discovery listens, and how old a learned address may be before it is looked up again.
DISCOVER_SECONDS = 4
FRESH_SECONDS = 15 * 60
ANDROID_SERVICE = "_androidtvremote2._tcp.local."
# The pairing files a peer copies: the Android client's certificate and key, each Apple TV's state.
KEY_FILES = ("android-cert.pem", "android-key.pem")
# What an Apple TV answers a command it cannot carry out with (pyatv has no common base).
APPLE_REFUSALS = (
    exceptions.BlockedStateError,
    exceptions.CommandError,
    exceptions.ConnectionLostError,
    exceptions.NotSupportedError,
    exceptions.OperationTimeoutError,
    exceptions.ProtocolError,
)


class TvError(Exception):
    """The TV could not be reached or refused (status: the HTTP answer's)."""

    def __init__(self, message: str, status: int = 502) -> None:
        super().__init__(message)
        self.status = status


@dataclasses.dataclass(frozen=True)
class Tv:
    """A TV of the settings: its name, label, kind (android or apple) and address ('' to find it)."""

    name: str
    label: str
    kind: str
    address: str = ""
    # Apple TV's Companion port, when its unicast scan does not answer (another network).
    port: int = 49153
    # The name it announces in the network (mDNS), when it is not the label.
    mdns_name: str = ""

    @property
    def announced(self) -> str:
        """The name discovery looks for."""
        return self.mdns_name or self.label


@dataclasses.dataclass(frozen=True)
class Target:
    """What to open on a TV: a link (the title's page) or an app, with the app as the fallback."""

    mode: str  # link | app
    value: str
    app: str = ""


@dataclasses.dataclass
class Settings:
    """settings.json: the data directory (the pairings' keys), the TVs, whether this tv-bridge
    finds them itself (discover), and the tv-bridge it copies from (peer_url, every sync_seconds)."""

    data_dir: Path
    tvs: dict[str, Tv]
    discover: bool = False
    peer_url: str = ""
    sync_seconds: int = 300

    @classmethod
    def load(cls, path: Path) -> Settings:
        """Reads the settings file."""
        raw = cast(dict[str, Any], json.loads(path.read_text(encoding="utf-8")))
        tvs = [Tv(**cast(dict[str, Any], tv)) for tv in cast(list[Any], raw.get("tvs", []))]
        discover = bool(raw.get("discover", False))
        for tv in tvs:
            if tv.kind not in ("android", "apple"):
                raise ValueError(f"{tv.name}: kind must be android or apple")
            if tv.address:
                ipaddress.ip_address(tv.address)
            elif not discover:
                raise ValueError(f"{tv.name}: an address, or discover: true")
        peer = str(raw.get("peer_url") or "")
        if peer and urllib.parse.urlparse(peer).scheme not in ("http", "https"):
            raise ValueError("peer_url must be an http(s) address")
        return cls(
            data_dir=Path(str(raw.get("data_dir") or "/data")),
            tvs={tv.name: tv for tv in tvs},
            discover=discover,
            peer_url=peer,
            sync_seconds=max(30, int(raw.get("sync_seconds") or 300)),
        )


def target_of(link: str, app: str) -> Target | None:
    """What a launch request opens: the link (the app as its fallback), else the app."""
    if link:
        if urllib.parse.urlparse(link).scheme not in ("http", "https"):
            raise ValueError("link must be an http(s) address")
        return Target("link", link, app)
    if app:
        return Target("app", app)
    return None


# --- Where the TVs are -------------------------------------------------------------------------


def _learned_path(settings: Settings) -> Path:
    return settings.data_dir / "learned.json"


def learned(settings: Settings) -> dict[str, dict[str, Any]]:
    """The TVs' addresses found in the network: {tv: {address, seen (epoch), by}}."""
    try:
        return cast(dict[str, dict[str, Any]], json.loads(_learned_path(settings).read_text(encoding="utf-8")))
    except (OSError, ValueError):
        return {}


def remember(settings: Settings, found: dict[str, str], by: str = "discovery", now: float | None = None) -> None:
    """Keeps the addresses found (by name), with when; a TV not found keeps its last one."""
    known = learned(settings)
    stamp = time.time() if now is None else now
    for name, address in found.items():
        known[name] = {"address": address, "seen": stamp, "by": by}
    settings.data_dir.mkdir(parents=True, exist_ok=True)
    _learned_path(settings).write_text(json.dumps(known, indent=1) + "\n", encoding="utf-8")


def _apple_identifier(settings: Settings, tv: Tv) -> str:
    try:
        return str(json.loads(_apple_state(settings, tv).read_text(encoding="utf-8")).get("identifier") or "")
    except (OSError, ValueError):
        return ""


async def discover_apple(settings: Settings) -> dict[str, str]:
    """The Apple TVs of the settings found by mDNS: by their paired identifier, else by name."""
    apple = [tv for tv in settings.tvs.values() if tv.kind == "apple"]
    if not apple:
        return {}
    devices = await pyatv.scan(asyncio.get_running_loop(), protocol=Protocol.Companion, timeout=DISCOVER_SECONDS)
    found: dict[str, str] = {}
    for tv in apple:
        identifier = _apple_identifier(settings, tv)
        for device in devices:
            if (identifier and identifier in device.all_identifiers) or (not identifier and device.name == tv.announced):
                found[tv.name] = str(device.address)
                break
    return found


async def discover_android(settings: Settings) -> dict[str, str]:
    """The Android TVs of the settings found by mDNS (their remote service), by name."""
    android = {tv.announced: tv.name for tv in settings.tvs.values() if tv.kind == "android"}
    if not android:
        return {}
    names: set[str] = set()

    def seen(zeroconf: Any, service_type: str, name: str, state_change: ServiceStateChange) -> None:
        del zeroconf, service_type
        if state_change is ServiceStateChange.Added:
            names.add(name)

    found: dict[str, str] = {}
    async with AsyncZeroconf() as zc:
        browser = AsyncServiceBrowser(zc.zeroconf, ANDROID_SERVICE, handlers=[seen])
        await asyncio.sleep(DISCOVER_SECONDS)
        await browser.async_cancel()
        for name in names:
            label = name.removesuffix("." + ANDROID_SERVICE)
            if label not in android:
                continue
            info = AsyncServiceInfo(ANDROID_SERVICE, name)
            if await info.async_request(zc.zeroconf, 2000):
                addresses = info.parsed_scoped_addresses()
                if addresses:
                    found[android[label]] = addresses[0]
    return found


async def discover(settings: Settings) -> dict[str, str]:
    """The TVs found in the network now (Apple's and Android's searched at once), kept."""
    results = await asyncio.gather(discover_apple(settings), discover_android(settings), return_exceptions=True)
    found: dict[str, str] = {}
    for result in results:
        if isinstance(result, BaseException):
            LOG.warning("discovery: %s", result)
        else:
            found.update(result)
    if found:
        remember(settings, found)
    return found


async def address_of(settings: Settings, tv: Tv) -> str:
    """Where to reach a TV: a recently found address (looked up now when stale, with discover),
    else the settings' address."""
    entry = learned(settings).get(tv.name, {})
    fresh = time.time() - float(entry.get("seen", 0)) < FRESH_SECONDS
    if settings.discover and (not fresh or entry.get("by") != "discovery"):
        found = await discover(settings)
        if tv.name in found:
            return found[tv.name]
    if settings.discover and fresh and entry.get("address"):
        return str(entry["address"])
    if tv.address:
        return tv.address
    if entry.get("address"):
        return str(entry["address"])
    raise TvError(f"{tv.name}: not found in the network", 504)


# --- The TVs ----------------------------------------------------------------------------------


def _android_files(settings: Settings) -> tuple[str, str]:
    return str(settings.data_dir / "android-cert.pem"), str(settings.data_dir / "android-key.pem")


async def _android_remote(settings: Settings, tv: Tv) -> Any:

    cert, key = _android_files(settings)
    remote = AndroidTVRemote("Homelab", cert, key, await address_of(settings, tv))
    await remote.async_generate_cert_if_missing()
    return remote


async def android_launch(settings: Settings, tv: Tv, target: Target) -> str:
    """Wakes an Android TV and opens the link (or app); returns the mode used."""
    if not Path(_android_files(settings)[0]).exists():
        raise TvError(f"{tv.name}: not paired (tv-bridge pair {tv.name})", 409)

    remote = await _android_remote(settings, tv)
    try:
        await asyncio.wait_for(remote.async_connect(), CONNECT_SECONDS)
    except InvalidAuth as error:
        raise TvError(f"{tv.name}: not paired (tv-bridge pair {tv.name})", 409) from error
    except (CannotConnect, ConnectionClosed, OSError, TimeoutError) as error:
        raise TvError(f"{tv.name}: not reachable ({error})", 504) from error
    try:
        if remote.is_on is False:
            remote.send_key_command("KEYCODE_WAKEUP")
            await asyncio.sleep(WAKE_SECONDS)
        # An app link is handed to the app that claims it; the remote protocol says nothing back.
        remote.send_launch_app_command(target.value)
        # The command is buffered: give it time to leave before disconnecting.
        await asyncio.sleep(1)
    finally:
        remote.disconnect()
    return target.mode


def _apple_state(settings: Settings, tv: Tv) -> Path:
    return settings.data_dir / f"apple-{tv.name}.json"


async def _apple_config(settings: Settings, tv: Tv, loop: asyncio.AbstractEventLoop) -> Any:

    stored: dict[str, Any] = {}
    if _apple_state(settings, tv).exists():
        stored = json.loads(_apple_state(settings, tv).read_text(encoding="utf-8"))
    # A unicast mDNS query to the TV: an Apple TV may not answer one from another network
    # (the tunnel), so without an answer the Companion service is configured by hand.
    address = await address_of(settings, tv)
    found = await pyatv.scan(loop, hosts=[address], protocol=Protocol.Companion, timeout=5)
    if found:
        config = found[0]
    else:
        config = conf.AppleTV(ipaddress.IPv4Address(address), tv.label)
        identifier = str(stored.get("identifier") or f"homelab-{tv.name}")
        config.add_service(conf.ManualService(identifier, Protocol.Companion, tv.port, {}))
    if stored.get("credentials"):
        config.set_credentials(Protocol.Companion, str(stored["credentials"]))
    return config


async def apple_launch(settings: Settings, tv: Tv, target: Target) -> str:
    """Wakes an Apple TV and opens the link (or app); returns the mode used."""
    if not _apple_state(settings, tv).exists():
        raise TvError(f"{tv.name}: not paired (tv-bridge pair {tv.name})", 409)

    loop = asyncio.get_running_loop()
    try:
        config = await _apple_config(settings, tv, loop)
        atv = await asyncio.wait_for(pyatv.connect(config, loop), CONNECT_SECONDS)
    except (exceptions.AuthenticationError, exceptions.NoCredentialsError, exceptions.InvalidCredentialsError) as error:
        raise TvError(f"{tv.name}: not paired (tv-bridge pair {tv.name})", 409) from error
    except (exceptions.ConnectionFailedError, exceptions.NoServiceError, OSError, TimeoutError) as error:
        raise TvError(f"{tv.name}: not reachable ({error})", 504) from error
    try:
        if atv.power.power_state == PowerState.Off:
            await atv.power.turn_on(await_new_state=True)
        try:
            await atv.apps.launch_app(target.value)
            return target.mode
        except APPLE_REFUSALS:
            # tvOS refuses a link no app claims: the app alone, then.
            if target.mode != "link" or not target.app:
                raise
            await atv.apps.launch_app(target.app)
            return "app"
    except APPLE_REFUSALS as error:
        raise TvError(f"{tv.name}: {error}") from error
    finally:
        await _close(atv)


async def _close(atv: Any) -> None:
    tasks = cast(set[asyncio.Task[None]], atv.close())
    await asyncio.gather(*tasks)


async def launch(settings: Settings, tv: Tv, target: Target) -> str:
    """Opens the target on the TV; returns "link" or "app" (what was opened)."""
    if tv.kind == "android":
        return await android_launch(settings, tv, target)
    return await apple_launch(settings, tv, target)


async def pair(settings: Settings, tv: Tv) -> None:
    """Pairs with the TV, asking for the PIN it shows."""
    settings.data_dir.mkdir(parents=True, exist_ok=True)
    if tv.kind == "android":
        remote = await _android_remote(settings, tv)
        await remote.async_start_pairing()
        pin = input(f"The PIN {tv.label} shows: ").strip()
        await remote.async_finish_pairing(pin)
        print(f"{tv.name}: paired")
        return

    loop = asyncio.get_running_loop()
    config = await _apple_config(settings, tv, loop)
    # pyatv.pair's keyword arguments are untyped.
    pairing: Any = await getattr(pyatv, "pair")(config, Protocol.Companion, loop)
    try:
        await pairing.begin()
        pairing.pin(int(input(f"The PIN {tv.label} shows: ").strip()))
        await pairing.finish()
        if not pairing.has_paired:
            raise TvError(f"{tv.name}: the pairing failed")
        state = {"identifier": config.identifier, "credentials": pairing.service.credentials}
        path = _apple_state(settings, tv)
        path.write_text(json.dumps(state), encoding="utf-8")
        path.chmod(0o600)
        print(f"{tv.name}: paired")
    finally:
        await pairing.close()


async def apple_apps(settings: Settings, tv: Tv) -> list[tuple[str, str]]:
    """An Apple TV's apps: (name, bundle ID)."""

    loop = asyncio.get_running_loop()
    atv = await pyatv.connect(await _apple_config(settings, tv, loop), loop)
    try:
        return sorted((str(app.name or ""), app.identifier) for app in await atv.apps.app_list())
    finally:
        await _close(atv)


# --- The peer: what one tv-bridge hands another -------------------------------------------------


def _key_names(settings: Settings) -> list[str]:
    """The pairing files a peer may have: Android's client pair, each Apple TV's state."""
    return [*KEY_FILES, *(f"apple-{tv.name}.json" for tv in settings.tvs.values() if tv.kind == "apple")]


def state_of(settings: Settings) -> dict[str, Any]:
    """What a peer copies: the addresses found in the network, and the pairing files."""
    files = {}
    for name in _key_names(settings):
        path = settings.data_dir / name
        if path.exists():
            files[name] = base64.b64encode(path.read_bytes()).decode()
    found = {tv: entry for tv, entry in learned(settings).items() if entry.get("by") == "discovery"}
    return {"tvs": found, "files": files}


def apply_state(settings: Settings, state: dict[str, Any]) -> list[str]:
    """Takes a peer's state: its pairing files (known names only), its addresses as the peer's.
    Returns the files that changed."""
    changed = []
    allowed = set(_key_names(settings))
    settings.data_dir.mkdir(parents=True, exist_ok=True)
    for name, encoded in cast(dict[str, str], state.get("files") or {}).items():
        if name not in allowed:
            continue
        data = base64.b64decode(encoded)
        path = settings.data_dir / name
        if not path.exists() or path.read_bytes() != data:
            path.write_bytes(data)
            path.chmod(0o600)
            changed.append(name)
    peers = cast(dict[str, dict[str, Any]], state.get("tvs") or {})
    known = learned(settings)
    for tv, entry in peers.items():
        if tv in settings.tvs and entry.get("address"):
            known[tv] = {"address": str(entry["address"]), "seen": float(entry.get("seen", 0)), "by": "peer"}
    _learned_path(settings).write_text(json.dumps(known, indent=1) + "\n", encoding="utf-8")
    return changed


def pull_from_peer(settings: Settings, token: str) -> list[str]:
    """The peer's state, applied (in a thread: urllib blocks)."""
    request = urllib.request.Request(  # nosec B310  # the peer's address, http(s) checked at load
        settings.peer_url.rstrip("/") + "/state", headers={"X-TV-Bridge-Token": token}
    )
    with urllib.request.urlopen(request, timeout=10) as answer:  # nosec B310
        return apply_state(settings, cast(dict[str, Any], json.loads(answer.read())))


def status_of(settings: Settings, now: float | None = None) -> dict[str, Any]:
    """Each TV: its address in the settings, the one found (by whom, when), whether they differ
    (then the settings' address, the one routed here, reaches it no longer), and whether paired."""
    stamp = time.time() if now is None else now
    known = learned(settings)
    tvs = {}
    for tv in settings.tvs.values():
        entry = known.get(tv.name, {})
        found = str(entry.get("address") or "")
        paired = (settings.data_dir / ("android-cert.pem" if tv.kind == "android" else f"apple-{tv.name}.json")).exists()
        tvs[tv.name] = {
            "configured": tv.address,
            "learned": found,
            "by": str(entry.get("by") or ""),
            "age": round(stamp - float(entry["seen"])) if entry.get("seen") else None,
            "mismatch": bool(tv.address and found and found != tv.address),
            "paired": paired,
        }
    return {"discover": settings.discover, "peer": bool(settings.peer_url), "tvs": tvs}


def metrics_of(status: dict[str, Any]) -> str:
    """The status for Prometheus (node_exporter's textfile collector)."""
    lines = [
        "# HELP tv_bridge_address_mismatch Whether the TV was found at another address than its configured one.",
        "# TYPE tv_bridge_address_mismatch gauge",
    ]
    for name, tv in status["tvs"].items():
        lines.append(f'tv_bridge_address_mismatch{{tv="{name}"}} {int(tv["mismatch"])}')
    lines += ["# HELP tv_bridge_paired Whether the TV is paired.", "# TYPE tv_bridge_paired gauge"]
    for name, tv in status["tvs"].items():
        lines.append(f'tv_bridge_paired{{tv="{name}"}} {int(tv["paired"])}')
    lines += [
        "# HELP tv_bridge_learned_age_seconds How long ago the TV's address was found (by discovery or the peer).",
        "# TYPE tv_bridge_learned_age_seconds gauge",
    ]
    for name, tv in status["tvs"].items():
        if tv["age"] is not None:
            lines.append(f'tv_bridge_learned_age_seconds{{tv="{name}"}} {tv["age"]}')
    return "\n".join(lines) + "\n"


async def keep_up(settings: Settings, token: str) -> None:
    """Every sync_seconds: the TVs looked up (discover), the peer's state taken (peer_url)."""
    while True:
        if settings.discover:
            await discover(settings)
        if settings.peer_url:
            try:
                changed = await asyncio.to_thread(pull_from_peer, settings, token)
                if changed:
                    LOG.info("from the peer: %s", ", ".join(changed))
            except (OSError, ValueError) as error:
                LOG.warning("the peer does not answer: %s", error)
        await asyncio.sleep(settings.sync_seconds)


# --- The HTTP API -----------------------------------------------------------------------------


def authorized(request: web.Request, token: str) -> bool:
    """Whether the request carries the shared key (compared in constant time): in X-TV-Bridge-Token,
    or as HTTP Basic's password, any user name (as Prometheus scrapes /metrics)."""
    given = request.headers.get("X-TV-Bridge-Token", "")
    basic = request.headers.get("Authorization", "")
    if not given and basic.startswith("Basic "):
        try:
            given = base64.b64decode(basic.removeprefix("Basic ")).decode().partition(":")[2]
        except ValueError:
            given = ""
    return bool(token) and hmac.compare_digest(given.encode(), token.encode())


def make_app(settings: Settings, token: str) -> web.Application:
    """The API: /health, and /launch for StreamHub."""

    async def health(_: web.Request) -> web.Response:
        return web.Response(text="ok")

    async def launch_request(request: web.Request) -> web.Response:
        if not authorized(request, token):
            raise web.HTTPUnauthorized(text="no or a wrong X-TV-Bridge-Token")
        try:
            body = cast(dict[str, Any], await request.json())
        except ValueError as error:
            raise web.HTTPBadRequest(text="not JSON") from error
        tv = settings.tvs.get(str(body.get("tv") or ""))
        if tv is None:
            raise web.HTTPNotFound(text="no such TV")
        try:
            target = target_of(str(body.get("link") or ""), str(body.get("app") or ""))
        except ValueError as error:
            raise web.HTTPBadRequest(text=str(error)) from error
        if target is None:
            raise web.HTTPBadRequest(text="a link or an app")
        try:
            mode = await launch(settings, tv, target)
        except TvError as error:
            LOG.warning("%s: %s", tv.name, error)
            return web.json_response({"error": str(error)}, status=error.status)
        LOG.info("opened on %s (%s)", tv.name, mode)
        return web.json_response({"mode": mode})

    async def state(request: web.Request) -> web.Response:
        if not authorized(request, token):
            raise web.HTTPUnauthorized(text="no or a wrong X-TV-Bridge-Token")
        return web.json_response(state_of(settings))

    async def status(request: web.Request) -> web.Response:
        if not authorized(request, token):
            raise web.HTTPUnauthorized(text="no or a wrong X-TV-Bridge-Token")
        return web.json_response(status_of(settings))

    async def metrics(request: web.Request) -> web.Response:
        if not authorized(request, token):
            raise web.HTTPUnauthorized(text="no or a wrong X-TV-Bridge-Token")
        return web.Response(text=metrics_of(status_of(settings)))

    app = web.Application(client_max_size=16 * 1024)
    app.add_routes(
        [
            web.get("/health", health),
            web.post("/launch", launch_request),
            web.get("/state", state),
            web.get("/status", status),
            web.get("/metrics", metrics),
        ]
    )
    return app


async def serve(settings: Settings, token: str, port: int, host: str = "0.0.0.0") -> None:  # nosec B104
    """Runs the HTTP API until stopped, with discovery and the peer's copies in the background."""
    runner = web.AppRunner(make_app(settings, token), access_log=None)
    await runner.setup()
    await web.TCPSite(runner, host, port).start()
    LOG.info("listening on %s:%d, TVs: %s", host, port, ", ".join(settings.tvs) or "none")
    background = asyncio.create_task(keep_up(settings, token)) if settings.discover or settings.peer_url else None
    try:
        await asyncio.Event().wait()
    finally:
        if background:
            background.cancel()


def main(argv: list[str]) -> int:
    """The command line (see the module's docstring)."""
    logging.basicConfig(level=logging.INFO, format="%(levelname)s %(message)s")
    settings = Settings.load(Path(os.environ.get("TV_BRIDGE_SETTINGS", "/etc/tv-bridge/settings.json")))
    if argv[:1] == ["serve"]:
        token = os.environ.get("TV_BRIDGE_TOKEN", "")
        if len(token) < 16:
            print("TV_BRIDGE_TOKEN: set a shared key of at least 16 characters", file=sys.stderr)
            return 2
        port = int(os.environ.get("TV_BRIDGE_PORT", "8080"))
        # Outside a container (the home network's tv-bridge): its address there.
        asyncio.run(serve(settings, token, port, os.environ.get("TV_BRIDGE_HOST", "0.0.0.0")))  # nosec B104
        return 0
    if argv[:1] == ["discover"]:
        for name, address in sorted(asyncio.run(discover(settings)).items()):
            print(f"{name}\t{address}")
        return 0
    if len(argv) < 2 or argv[0] not in ("pair", "apps", "launch") or argv[1] not in settings.tvs:
        print((__doc__ or "").split("\n\n", 2)[1], file=sys.stderr)
        print(f"TVs: {', '.join(settings.tvs) or 'none'}", file=sys.stderr)
        return 2
    tv = settings.tvs[argv[1]]
    try:
        if argv[0] == "pair":
            asyncio.run(pair(settings, tv))
        elif argv[0] == "apps":
            if tv.kind != "apple":
                print("Android TV lists no apps: the ids are in the Play Store's addresses (id=...)")
                return 2
            for name, identifier in asyncio.run(apple_apps(settings, tv)):
                print(f"{identifier}\t{name}")
        else:
            value = argv[2] if len(argv) > 2 else ""
            mode = "link" if urllib.parse.urlparse(value).scheme else "app"
            print(asyncio.run(launch(settings, tv, Target(mode, value))))
    except TvError as error:
        print(error, file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
