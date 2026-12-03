# SPDX-License-Identifier: GPL-3.0-or-later
"""Tests of tv_bridge.py: the launch API's checks (the shared key, a known TV, a link or an app),
what it answers for a TV that opens, is not paired or does not answer, and the settings' checks.
The TVs' own protocols need a real TV: tv-bridge pair and launch."""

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
