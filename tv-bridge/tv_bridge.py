#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
"""tv-bridge: opens a title in a streaming provider's app on a TV, for StreamHub (a Jellyfin plugin).

Usage: tv-bridge serve | pair <tv> | apps <tv> | launch <tv> <link-or-app>
(settings: $TV_BRIDGE_SETTINGS, the shared key: $TV_BRIDGE_TOKEN)

- serve: the HTTP API StreamHub calls. POST /launch {tv, link, app} (with the header
  X-TV-Bridge-Token): wakes the TV and opens the link in the app that claims it, or the app alone
  (by its id) when there is no link or the TV refuses it; answers {"mode": "link" | "app"}. 409:
  the TV is not paired; 504: it does not answer (off the network); 502: it refused. GET /health.
- pair: pairs with a TV once, with the PIN it shows (Android TV's remote protocol, Apple TV's
  Companion protocol); the keys stay in the data directory.
- apps: an Apple TV's apps and their bundle ids (for StreamHub's providers). launch: a test.

The TVs are reached at their addresses: run tv-bridge where it reaches them (the home network,
or a host routed to it).
"""

from __future__ import annotations

import asyncio
import dataclasses
import hmac
import ipaddress
import json
import logging
import os
import sys
import urllib.parse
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

LOG = logging.getLogger("tv-bridge")
# How long a TV may take to answer, and to wake before the app is launched.
CONNECT_SECONDS = 8
WAKE_SECONDS = 4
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
    """A TV of the settings: its name, label, kind (android or apple) and address."""

    name: str
    label: str
    kind: str
    address: str
    # Apple TV's Companion port, when its unicast scan does not answer (another network).
    port: int = 49153


@dataclasses.dataclass(frozen=True)
class Target:
    """What to open on a TV: a link (the title's page) or an app, with the app as the fallback."""

    mode: str  # link | app
    value: str
    app: str = ""


@dataclasses.dataclass
class Settings:
    """settings.json: the data directory (the pairings' keys) and the TVs."""

    data_dir: Path
    tvs: dict[str, Tv]

    @classmethod
    def load(cls, path: Path) -> Settings:
        """Reads the settings file."""
        raw = cast(dict[str, Any], json.loads(path.read_text(encoding="utf-8")))
        tvs = [Tv(**cast(dict[str, Any], tv)) for tv in cast(list[Any], raw.get("tvs", []))]
        for tv in tvs:
            if tv.kind not in ("android", "apple"):
                raise ValueError(f"{tv.name}: kind must be android or apple")
            ipaddress.ip_address(tv.address)
        return cls(data_dir=Path(str(raw.get("data_dir") or "/data")), tvs={tv.name: tv for tv in tvs})


def target_of(link: str, app: str) -> Target | None:
    """What a launch request opens: the link (the app as its fallback), else the app."""
    if link:
        if urllib.parse.urlparse(link).scheme not in ("http", "https"):
            raise ValueError("link must be an http(s) address")
        return Target("link", link, app)
    if app:
        return Target("app", app)
    return None


# --- The TVs ----------------------------------------------------------------------------------

# --- The TVs ----------------------------------------------------------------------------------


def _android_files(settings: Settings) -> tuple[str, str]:
    return str(settings.data_dir / "android-cert.pem"), str(settings.data_dir / "android-key.pem")


async def _android_remote(settings: Settings, tv: Tv) -> Any:

    cert, key = _android_files(settings)
    remote = AndroidTVRemote("Homelab", cert, key, tv.address)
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
    found = await pyatv.scan(loop, hosts=[tv.address], protocol=Protocol.Companion, timeout=5)
    if found:
        config = found[0]
    else:
        config = conf.AppleTV(ipaddress.IPv4Address(tv.address), tv.label)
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


# --- The Mediathek ----------------------------------------------------------------------------

# --- The HTTP API -----------------------------------------------------------------------------


def authorized(request: web.Request, token: str) -> bool:
    """Whether the request carries the shared key (compared in constant time)."""
    given = request.headers.get("X-TV-Bridge-Token", "")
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

    app = web.Application(client_max_size=16 * 1024)
    app.add_routes([web.get("/health", health), web.post("/launch", launch_request)])
    return app


async def serve(settings: Settings, token: str, port: int) -> None:
    """Runs the HTTP API until stopped."""
    runner = web.AppRunner(make_app(settings, token), access_log=None)
    await runner.setup()
    await web.TCPSite(runner, "0.0.0.0", port).start()  # nosec B104  # in its container
    LOG.info("listening on %d, TVs: %s", port, ", ".join(settings.tvs) or "none")
    await asyncio.Event().wait()


def main(argv: list[str]) -> int:
    """The command line (see the module's docstring)."""
    logging.basicConfig(level=logging.INFO, format="%(levelname)s %(message)s")
    settings = Settings.load(Path(os.environ.get("TV_BRIDGE_SETTINGS", "/etc/tv-bridge/settings.json")))
    if argv[:1] == ["serve"]:
        token = os.environ.get("TV_BRIDGE_TOKEN", "")
        if len(token) < 16:
            print("TV_BRIDGE_TOKEN: set a shared key of at least 16 characters", file=sys.stderr)
            return 2
        asyncio.run(serve(settings, token, int(os.environ.get("TV_BRIDGE_PORT", "8080"))))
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
