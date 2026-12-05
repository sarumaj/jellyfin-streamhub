# SPDX-License-Identifier: GPL-3.0-or-later
"""Tests of tv_bridge.py: the launch API's checks (the shared key, a known TV, a link or an app),
what it answers for a TV that opens, is not paired or does not answer, and the settings' checks.
The TVs' own protocols need a real TV: tv-bridge pair and launch."""

import base64
import json
import sys
import tempfile
import unittest
from pathlib import Path
from typing import Any

from aiohttp import web
from aiohttp.test_utils import make_mocked_request

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import tv_bridge as tb  # noqa: E402  # pylint: disable=wrong-import-position

TOKEN = "a-shared-key-of-enough-length"


def settings(tmp: str) -> tb.Settings:
    return tb.Settings(
        data_dir=Path(tmp),
        tvs={
            "living": tb.Tv("living", "Living room", "android", "192.0.2.10"),
            "box": tb.Tv("box", "Apple TV", "apple", "192.0.2.11"),
        },
    )


async def call(app: web.Application, body: Any, token: str = TOKEN) -> web.Response:
    data = json.dumps(body).encode()
    request = make_mocked_request(
        "POST", "/launch", headers={"X-TV-Bridge-Token": token, "Content-Type": "application/json"}, app=app
    )

    async def read() -> Any:
        return json.loads(data)

    request.json = read  # type: ignore[method-assign]
    match = await app.router.resolve(request)
    try:
        return await match.handler(request)
    except web.HTTPException as error:
        return error


class LaunchTest(unittest.IsolatedAsyncioTestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.app = tb.make_app(settings(self.tmp.name), TOKEN)
        self.launched: list[tuple[str, tb.Target]] = []
        self.real = tb.launch

    def tearDown(self) -> None:
        tb.launch = self.real
        self.tmp.cleanup()

    async def test_a_wrong_or_missing_key_is_refused(self) -> None:
        self.assertEqual((await call(self.app, {"tv": "living", "app": "x"}, token="wrong")).status, 401)
        self.assertEqual((await call(self.app, {"tv": "living", "app": "x"}, token="")).status, 401)

    async def test_an_unknown_tv_or_nothing_to_open_is_refused(self) -> None:
        self.assertEqual((await call(self.app, {"tv": "kitchen", "app": "x"})).status, 404)
        self.assertEqual((await call(self.app, {"tv": "living"})).status, 400)
        self.assertEqual((await call(self.app, {"tv": "living", "link": "javascript:alert(1)"})).status, 400)

    async def test_a_link_opens_with_the_app_as_its_fallback(self) -> None:
        async def launch(_settings: tb.Settings, tv: tb.Tv, target: tb.Target) -> str:
            self.launched.append((tv.name, target))
            return "link"

        tb.launch = launch
        response = await call(self.app, {"tv": "living", "link": "https://www.netflix.com/title/1", "app": "com.netflix.ninja"})
        self.assertEqual(response.status, 200)
        self.assertEqual(json.loads(response.body), {"mode": "link"})
        self.assertEqual(self.launched, [("living", tb.Target("link", "https://www.netflix.com/title/1", "com.netflix.ninja"))])

    async def test_a_tv_that_does_not_answer_says_so(self) -> None:
        async def launch(_settings: tb.Settings, tv: tb.Tv, _target: tb.Target) -> str:
            raise tb.TvError(f"{tv.name}: not reachable", 504)

        tb.launch = launch
        response = await call(self.app, {"tv": "box", "app": "com.netflix.Netflix"})
        self.assertEqual(response.status, 504)

    async def test_an_unpaired_tv_is_refused_before_connecting(self) -> None:
        config = settings(self.tmp.name)
        for tv in config.tvs.values():
            with self.assertRaises(tb.TvError) as caught:
                await tb.launch(config, tv, tb.Target("app", "x"))
            self.assertEqual(caught.exception.status, 409)


class SettingsTest(unittest.TestCase):
    def test_a_tv_needs_a_kind_and_an_address(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "settings.json"
            path.write_text(json.dumps({"tvs": [{"name": "a", "label": "A", "kind": "samsung", "address": "192.0.2.1"}]}))
            with self.assertRaises(ValueError):
                tb.Settings.load(path)
            path.write_text(json.dumps({"tvs": [{"name": "a", "label": "A", "kind": "apple", "address": "tv.local"}]}))
            with self.assertRaises(ValueError):
                tb.Settings.load(path)
            path.write_text(json.dumps({"data_dir": tmp, "tvs": [{"name": "a", "label": "A", "kind": "apple", "address": "192.0.2.1"}]}))
            self.assertEqual(tb.Settings.load(path).tvs["a"].port, 49153)


if __name__ == "__main__":
    unittest.main()


class DiscoveryAndPeerTest(unittest.IsolatedAsyncioTestCase):
    """Where the TVs are (found, from the peer, or as configured) and what a peer copies."""

    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.real_discover = tb.discover

    def tearDown(self) -> None:
        tb.discover = self.real_discover
        self.tmp.cleanup()

    def test_a_tv_without_an_address_needs_discovery_and_the_peer_an_http_address(self) -> None:
        path = Path(self.tmp.name) / "settings.json"
        path.write_text(json.dumps({"tvs": [{"name": "box", "label": "Apple TV", "kind": "apple"}]}))
        with self.assertRaises(ValueError):
            tb.Settings.load(path)
        path.write_text(json.dumps({"discover": True, "tvs": [{"name": "box", "label": "Apple TV", "kind": "apple"}]}))
        self.assertTrue(tb.Settings.load(path).discover)
        path.write_text(json.dumps({"peer_url": "ftp://pi", "tvs": []}))
        with self.assertRaises(ValueError):
            tb.Settings.load(path)

    async def test_a_found_address_comes_first_where_this_bridge_discovers(self) -> None:
        found = settings(self.tmp.name)
        found.discover = True
        calls: list[str] = []

        async def fake_discover(s: tb.Settings) -> dict[str, str]:
            calls.append("discover")
            tb.remember(s, {"box": "192.0.2.99"})
            return {"box": "192.0.2.99"}

        tb.discover = fake_discover  # type: ignore[assignment]
        self.assertEqual(await tb.address_of(found, found.tvs["box"]), "192.0.2.99")
        self.assertEqual(await tb.address_of(found, found.tvs["box"]), "192.0.2.99")
        self.assertEqual(calls, ["discover"], "a fresh address is used without looking again")

    async def test_where_this_bridge_does_not_discover_the_configured_address_is_used(self) -> None:
        routed = settings(self.tmp.name)
        tb.remember(routed, {"box": "192.0.2.99"}, by="peer")
        self.assertEqual(await tb.address_of(routed, routed.tvs["box"]), "192.0.2.11")

    def test_the_peer_copies_the_pairings_and_addresses_and_nothing_else(self) -> None:
        home = settings(self.tmp.name)
        (home.data_dir / "android-cert.pem").write_text("cert")
        (home.data_dir / "apple-box.json").write_text('{"identifier": "id", "credentials": "c"}')
        tb.remember(home, {"box": "192.0.2.99"}, now=1000.0)
        state = tb.state_of(home)
        state["files"]["../escape"] = "eA=="
        with tempfile.TemporaryDirectory() as other:
            away = settings(other)
            changed = tb.apply_state(away, state)
            self.assertEqual(sorted(changed), ["android-cert.pem", "apple-box.json"])
            self.assertFalse((Path(other).parent / "escape").exists())
            self.assertEqual(tb.learned(away)["box"], {"address": "192.0.2.99", "seen": 1000.0, "by": "peer"})
            self.assertEqual(tb.apply_state(away, state), [], "unchanged files are not written again")
            status = tb.status_of(away, now=1060.0)["tvs"]
            self.assertEqual(status["box"]["mismatch"], True)
            self.assertEqual(status["box"]["age"], 60)
            self.assertEqual((status["box"]["paired"], status["living"]["paired"]), (True, True))
            metrics = tb.metrics_of(tb.status_of(away, now=1060.0))
            self.assertIn('tv_bridge_address_mismatch{tv="box"} 1', metrics)
            self.assertIn('tv_bridge_address_mismatch{tv="living"} 0', metrics)

    async def test_state_status_and_metrics_want_the_key(self) -> None:
        app = tb.make_app(settings(self.tmp.name), TOKEN)
        for path in ("/state", "/status", "/metrics"):
            request = make_mocked_request("GET", path, headers={"X-TV-Bridge-Token": "wrong"}, app=app)
            match = await app.router.resolve(request)
            with self.assertRaises(web.HTTPUnauthorized):
                await match.handler(request)
        request = make_mocked_request("GET", "/metrics", headers={"Authorization": "Basic " + base64.b64encode(b"prometheus:" + TOKEN.encode()).decode()}, app=app)
        answer = await (await app.router.resolve(request)).handler(request)
        self.assertIn("tv_bridge_paired", answer.text or "")
