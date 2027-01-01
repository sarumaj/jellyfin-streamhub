# SPDX-License-Identifier: GPL-3.0-or-later
"""Tests of tv_bridge.py: the launch API's checks (the shared key, a known TV, a link or an app),
what it answers for a TV that opens, is not paired or does not answer, and the settings' checks;
the watch after a launch (its rules, its API, and how it is fed from stand-ins of androidtvremote2's
remote and pyatv's interfaces, whose methods are checked against the real ones). The TVs' own
protocols need a real TV: tv-bridge pair and launch."""

import asyncio
import base64
import binascii
import gc
import hashlib
import inspect
import json
import sys
import tempfile
import unittest
from pathlib import Path
from typing import Any

from aiohttp import web
from aiohttp.test_utils import make_mocked_request
from androidtvremote2 import AndroidTVRemote
from androidtvremote2.polo_pb2 import OuterMessage
from androidtvremote2.remotemessage_pb2 import RemoteDirection, RemoteKeyCode, RemoteMessage
from cryptography import x509
from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric.ed25519 import Ed25519PrivateKey
from cryptography.hazmat.primitives.asymmetric.x25519 import X25519PrivateKey, X25519PublicKey
from pyatv import interface
from pyatv.auth.hap_pairing import parse_credentials
from pyatv.const import DeviceState, FeatureName, FeatureState, PowerState
from pyatv.auth.hap_srp import SRPAuthHandler, hkdf_expand
from pyatv.auth.hap_tlv8 import TlvValue, read_tlv, write_tlv
from pyatv.protocols.companion.auth import (
    PAIRING_DATA_KEY,
    CompanionPairSetupProcedure,
    CompanionPairVerifyProcedure,
)
from pyatv.support import chacha20
from srptools import SRPContext, SRPServerSession, constants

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


async def get(app: web.Application, path: str, token: str = TOKEN) -> web.StreamResponse:
    match = await app.router.resolve(make_mocked_request("GET", path, app=app))
    request = make_mocked_request("GET", path, headers={"X-TV-Bridge-Token": token}, app=app, match_info=dict(match))
    try:
        return await match.handler(request)
    except web.HTTPException as error:
        return error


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


class ProtocolCompatibilityTest(unittest.IsolatedAsyncioTestCase):
    """Exercises pyatv and androidtvremote2 crypto/protocol routines without a TV on the network,
    catching dependency incompatibilities (such as srptools 2.x breaking pyatv's HAP SRP pairing
    or protobuf/cryptography breaking androidtvremote2)."""

    async def test_apple_companion_pairing_and_verification(self) -> None:
        pin = "0593"
        atv_id = b"apple-tv-test-id"
        atv_signing_key = Ed25519PrivateKey.generate()
        atv_ltpk = atv_signing_key.public_key().public_bytes(serialization.Encoding.Raw, serialization.PublicFormat.Raw)

        ctx = SRPContext("Pair-Setup", pin, prime=constants.PRIME_3072, generator=constants.PRIME_3072_GEN, hash_func=hashlib.sha512)
        _, verifier, salt_hex = ctx.get_user_data_triplet()
        server_srp = SRPServerSession(ctx, verifier)
        server_pub = binascii.unhexlify(server_srp.public)
        server_salt = binascii.unhexlify(salt_hex)

        class FakePairSetupProtocol:
            async def start(self) -> None:
                pass

            async def exchange_auth(self, _frame_type: Any, data: dict[str, Any]) -> dict[str, bytes]:
                tlv = read_tlv(data[PAIRING_DATA_KEY])
                seq = tlv[TlvValue.SeqNo]
                if seq == b"\x01":
                    return {PAIRING_DATA_KEY: write_tlv({TlvValue.SeqNo: b"\x02", TlvValue.Salt: server_salt, TlvValue.PublicKey: server_pub})}
                if seq == b"\x03":
                    server_srp.process(binascii.hexlify(tlv[TlvValue.PublicKey]).decode(), salt_hex)
                    if not server_srp.verify_proof(binascii.hexlify(tlv[TlvValue.Proof])):
                        raise AssertionError("client SRP proof rejected")
                    return {PAIRING_DATA_KEY: write_tlv({TlvValue.SeqNo: b"\x04", TlvValue.Proof: binascii.unhexlify(server_srp.key_proof_hash)})}
                if seq == b"\x05":
                    shared = binascii.unhexlify(server_srp.key)
                    session_key = hkdf_expand("Pair-Setup-Encrypt-Salt", "Pair-Setup-Encrypt-Info", shared)
                    cipher = chacha20.Chacha20Cipher8byteNonce(session_key, session_key)
                    decrypted = read_tlv(cipher.decrypt(tlv[TlvValue.EncryptedData], nonce=b"PS-Msg05"))
                    if TlvValue.Identifier not in decrypted or TlvValue.PublicKey not in decrypted:
                        raise AssertionError("missing client pairing fields in PS-Msg05")
                    atv_x = hkdf_expand("Pair-Setup-Accessory-Sign-Salt", "Pair-Setup-Accessory-Sign-Info", shared)
                    sig = atv_signing_key.sign(atv_x + atv_id + atv_ltpk)
                    resp_tlv = write_tlv({TlvValue.Identifier: atv_id, TlvValue.PublicKey: atv_ltpk, TlvValue.Signature: sig})
                    return {PAIRING_DATA_KEY: write_tlv({TlvValue.SeqNo: b"\x06", TlvValue.EncryptedData: cipher.encrypt(resp_tlv, nonce=b"PS-Msg06")})}
                raise AssertionError(f"unexpected pair-setup sequence {seq!r}")

        setup = CompanionPairSetupProcedure(FakePairSetupProtocol(), SRPAuthHandler())
        await setup.start_pairing()
        credentials = await setup.finish_pairing("", pin, "tv-bridge")  # type: ignore[arg-type]
        parsed = parse_credentials(str(credentials))
        self.assertEqual(parsed.atv_id, atv_id)
        self.assertEqual(parsed.ltpk, atv_ltpk)

        class FakePairVerifyProtocol:
            def __init__(self) -> None:
                self.session_key = b""

            async def exchange_auth(self, _frame_type: Any, data: dict[str, Any]) -> dict[str, bytes]:
                tlv = read_tlv(data[PAIRING_DATA_KEY])
                seq = tlv[TlvValue.SeqNo]
                if seq == b"\x01":
                    client_ephem = tlv[TlvValue.PublicKey]
                    srv_priv = X25519PrivateKey.generate()
                    srv_pub = srv_priv.public_key().public_bytes(serialization.Encoding.Raw, serialization.PublicFormat.Raw)
                    shared = srv_priv.exchange(X25519PublicKey.from_public_bytes(client_ephem))
                    self.session_key = hkdf_expand("Pair-Verify-Encrypt-Salt", "Pair-Verify-Encrypt-Info", shared)
                    sig = atv_signing_key.sign(srv_pub + atv_id + client_ephem)
                    cipher = chacha20.Chacha20Cipher8byteNonce(self.session_key, self.session_key)
                    enc = cipher.encrypt(write_tlv({TlvValue.Identifier: atv_id, TlvValue.Signature: sig}), nonce=b"PV-Msg02")
                    return {PAIRING_DATA_KEY: write_tlv({TlvValue.SeqNo: b"\x02", TlvValue.PublicKey: srv_pub, TlvValue.EncryptedData: enc})}
                if seq == b"\x03":
                    cipher = chacha20.Chacha20Cipher8byteNonce(self.session_key, self.session_key)
                    decrypted = read_tlv(cipher.decrypt(tlv[TlvValue.EncryptedData], nonce=b"PV-Msg03"))
                    if decrypted[TlvValue.Identifier] != parsed.client_id:
                        raise AssertionError("client identifier mismatch in PV-Msg03")
                    return {PAIRING_DATA_KEY: write_tlv({TlvValue.SeqNo: b"\x04"})}
                raise AssertionError(f"unexpected pair-verify sequence {seq!r}")

        verifier = CompanionPairVerifyProcedure(FakePairVerifyProtocol(), SRPAuthHandler(), parsed)
        self.assertTrue(await verifier.verify_credentials())
        out_key, in_key = verifier.encryption_keys("Companion-SRTP-Salt", "Companion-SRTP-Read", "Companion-SRTP-Write")
        self.assertEqual((len(out_key), len(in_key)), (32, 32))

    async def test_android_remote_cert_and_protobuf_messages(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            cert = Path(tmp) / "android-cert.pem"
            key = Path(tmp) / "android-key.pem"
            remote = AndroidTVRemote("Homelab", str(cert), str(key), "192.0.2.10")
            await remote.async_generate_cert_if_missing()
            self.assertTrue(cert.exists() and key.exists())
            self.assertTrue(x509.load_pem_x509_certificate(cert.read_bytes()).subject)

        wake = RemoteMessage()
        wake.remote_key_inject.key_code = RemoteKeyCode.KEYCODE_WAKEUP
        wake.remote_key_inject.direction = RemoteDirection.SHORT
        decoded_wake = RemoteMessage()
        decoded_wake.ParseFromString(wake.SerializeToString())
        self.assertEqual(decoded_wake.remote_key_inject.key_code, RemoteKeyCode.KEYCODE_WAKEUP)

        launch = RemoteMessage()
        launch.remote_app_link_launch_request.app_link = "https://example.org/title/1"
        decoded_launch = RemoteMessage()
        decoded_launch.ParseFromString(launch.SerializeToString())
        self.assertEqual(decoded_launch.remote_app_link_launch_request.app_link, "https://example.org/title/1")

        pair_msg = OuterMessage()
        pair_msg.protocol_version = 2
        pair_msg.status = OuterMessage.Status.STATUS_OK
        decoded_pair = OuterMessage()
        decoded_pair.ParseFromString(pair_msg.SerializeToString())
        self.assertEqual(decoded_pair.status, OuterMessage.Status.STATUS_OK)


# --- The watch -----------------------------------------------------------------------------------


class FakeAndroidRemote:
    """androidtvremote2.AndroidTVRemote as the watch uses it (the same methods and properties,
    checked against the real class): its callbacks are called as the library calls them."""

    def __init__(self, current_app: str = "", is_on: bool = True) -> None:
        self._current_app = current_app
        self._is_on = is_on
        self.app_callbacks: list[Any] = []
        self.on_callbacks: list[Any] = []
        self.available_callbacks: list[Any] = []
        self.reconnecting = False
        self.disconnected = False
        self.sent: list[str] = []

    @property
    def current_app(self) -> str | None:
        return self._current_app

    @property
    def is_on(self) -> bool | None:
        return self._is_on

    def add_current_app_updated_callback(self, callback: Any) -> None:
        self.app_callbacks.append(callback)

    def add_is_on_updated_callback(self, callback: Any) -> None:
        self.on_callbacks.append(callback)

    def add_is_available_updated_callback(self, callback: Any) -> None:
        self.available_callbacks.append(callback)

    def keep_reconnecting(self, invalid_auth_callback: Any = None) -> None:
        del invalid_auth_callback
        self.reconnecting = True

    def disconnect(self) -> None:
        self.disconnected = True

    async def async_generate_cert_if_missing(self) -> bool:
        return False

    async def async_connect(self) -> None:
        pass

    def send_key_command(self, key_code: int | str, direction: int | str = 0) -> None:
        self.sent.append(str(key_code))
        del direction

    def send_launch_app_command(self, app_link_or_app_id: str) -> None:
        self.sent.append(app_link_or_app_id)

    # What the TV does (the library's RemoteProtocol calls these callbacks).
    def app_is(self, app: str) -> None:
        self._current_app = app
        for callback in self.app_callbacks:
            callback(app)

    def power_is(self, on: bool) -> None:
        self._is_on = on
        for callback in self.on_callbacks:
            callback(on)


class FakePower(interface.Power):
    """pyatv's Power (its listener held by weak reference, as pyatv does)."""

    def __init__(self) -> None:
        super().__init__()
        self.state = PowerState.On

    @property
    def power_state(self) -> PowerState:
        return self.state

    def sleeps(self) -> None:
        old, self.state = self.state, PowerState.Off
        self.listener.powerstate_update(old, self.state)


class FakePlaying(interface.Playing):
    def __init__(self, state: DeviceState) -> None:
        super().__init__()
        self._state = state

    @property
    def device_state(self) -> DeviceState:
        return self._state


class FakePushUpdater(interface.PushUpdater):
    def __init__(self) -> None:
        super().__init__()
        self.started = False

    @property
    def active(self) -> bool:
        return self.started

    def start(self, initial_delay: int = 0) -> None:
        del initial_delay
        self.started = True

    def stop(self) -> None:
        self.started = False

    def plays(self, state: DeviceState) -> None:
        self.listener.playstatus_update(self, FakePlaying(state))


class FakeMetadata(interface.Metadata):
    def __init__(self) -> None:
        super().__init__()
        self.playing_app: interface.App | None = None

    @property
    def app(self) -> interface.App | None:
        return self.playing_app


class FakeFeatures(interface.Features):
    def __init__(self, app: FeatureState) -> None:
        super().__init__()
        self.app_state = app

    def get_feature(self, feature_name: FeatureName) -> interface.FeatureInfo:
        return interface.FeatureInfo(self.app_state if feature_name == FeatureName.App else FeatureState.Unsupported)


class FakeAppleTV(interface.StateProducer[interface.DeviceListener]):
    """pyatv's AppleTV as the watch uses it: power, push_updater, metadata, features, close; its
    listener held by weak reference too."""

    def __init__(self, mrp: bool = False) -> None:
        super().__init__()
        self.power = FakePower()
        self.push_updater = FakePushUpdater()
        self.metadata = FakeMetadata()
        self.features = FakeFeatures(FeatureState.Unavailable if mrp else FeatureState.Unsupported)
        self.closed = False

    def close(self) -> set[asyncio.Task[None]]:
        self.closed = True
        return set()


class FakesMirrorTheLibrariesTest(unittest.TestCase):
    def test_the_android_stand_in_has_the_real_remotes_methods(self) -> None:
        for name, member in vars(FakeAndroidRemote).items():
            if name.startswith("_") or name in ("app_is", "power_is", "sent"):
                continue
            real = getattr(AndroidTVRemote, name)
            self.assertEqual(isinstance(member, property), isinstance(real, property), name)
            if callable(member):
                self.assertEqual(list(inspect.signature(member).parameters), list(inspect.signature(real).parameters), name)

    def test_the_apple_stand_ins_override_pyatvs_interfaces(self) -> None:
        for fake, real in ((FakePower, interface.Power), (FakePushUpdater, interface.PushUpdater), (FakeMetadata, interface.Metadata), (FakeFeatures, interface.Features), (FakePlaying, interface.Playing)):
            for name in vars(fake):
                if not name.startswith("_") and name not in ("sleeps", "plays"):
                    self.assertTrue(hasattr(real, name), f"{real.__name__}.{name}")
        self.assertTrue(hasattr(interface.AppleTV, "close") and hasattr(interface.AppleTV, "push_updater"))


class WatchRulesTest(unittest.TestCase):
    def watch(self, kind: str = "android", app: str = "com.netflix.ninja", sees_app: bool = True) -> tb.Watch:
        return tb.Watch(id="w", tv="living", app=app, started=0.0, limit=3600.0, window=float(tb.APP_WINDOW_SECONDS[kind]), sees_app=sees_app)

    def test_the_app_away_longer_than_a_moment_ends_it(self) -> None:
        watch = self.watch()
        watch.observe_app("com.netflix.ninja", 5)
        watch.observe_app("com.google.android.tvlauncher", 100)
        watch.tick(110)
        self.assertTrue(watch.watching, "a moment away is not the end")
        watch.observe_app("com.netflix.ninja", 112)
        watch.tick(200)
        self.assertTrue(watch.watching, "back in the app: still watching")
        watch.observe_app("com.google.android.tvlauncher", 300)
        watch.tick(300 + tb.AWAY_SECONDS)
        self.assertEqual((watch.state, watch.reason), ("ended", "app"))
        self.assertEqual(watch.as_json(), {"state": "ended", "reason": "app", "app": True})

    def test_other_apps_before_the_title_opened_do_not_end_it(self) -> None:
        watch = self.watch()
        watch.observe_app("com.google.android.tvlauncher", 1)
        watch.tick(50)
        self.assertTrue(watch.watching)

    def test_standby_a_lost_tv_or_the_limit_end_it(self) -> None:
        standby = self.watch()
        standby.observe_power(False, 10)
        self.assertEqual(standby.reason, "standby")
        lost = self.watch()
        lost.observe_connection(False, 10)
        lost.tick(15)
        lost.observe_connection(True, 16)
        lost.tick(100)
        self.assertTrue(lost.watching, "back before it counts")
        lost.observe_connection(False, 200)
        lost.tick(200 + tb.AWAY_SECONDS)
        self.assertEqual(lost.reason, "lost")
        limit = self.watch()
        limit.observe_app("com.netflix.ninja", 1)
        limit.tick(3600)
        self.assertEqual(limit.reason, "timeout")

    def test_an_app_never_reported_leaves_it_seeing_none(self) -> None:
        watch = self.watch("apple", "com.netflix.Netflix")
        watch.tick(tb.APP_WINDOW_SECONDS["apple"] - 1)
        self.assertTrue(watch.sees_app)
        watch.tick(tb.APP_WINDOW_SECONDS["apple"])
        self.assertEqual(watch.as_json(), {"state": "watching", "reason": "", "app": False})

    def test_a_link_without_an_app_watches_the_first_app_reported(self) -> None:
        watch = self.watch(app="")
        watch.observe_app("com.disney.disneyplus", 3)
        watch.observe_app("com.google.android.tvlauncher", 50)
        watch.tick(50 + tb.AWAY_SECONDS)
        self.assertEqual(watch.reason, "app")

    def test_a_new_launch_on_the_tv_replaces_its_watch_and_old_ones_are_forgotten(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            config = settings(tmp)
            watches = tb.Watches()
            first = watches.start(config, config.tvs["living"], "com.netflix.ninja", now=0)
            other = watches.start(config, config.tvs["box"], "com.netflix.Netflix", now=1)
            second = watches.start(config, config.tvs["living"], "com.disney.disneyplus", now=2)
            self.assertTrue(first.watching, "until the new launch opened something")
            watches.commit(second, now=2)
            self.assertEqual((first.state, first.reason), ("ended", "replaced"))
            self.assertTrue(other.watching and second.watching)
            self.assertFalse(other.sees_app, "an Apple TV without AirPlay paired: standby only")
            self.assertTrue(second.sees_app)
            self.assertNotEqual(first.id, second.id)
            self.assertIs(watches.get(first.id, now=3), first, "an ended watch is still answered")
            self.assertIsNone(watches.get(first.id, now=2 + tb.KEEP_SECONDS))
            self.assertIs(watches.get(second.id, now=2 + tb.KEEP_SECONDS), second)

    def test_the_settings_limit_the_watch_or_turn_it_off(self) -> None:
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "settings.json"
            path.write_text(json.dumps({"tvs": []}))
            self.assertEqual(tb.Settings.load(path).watch_minutes, 240)
            path.write_text(json.dumps({"tvs": [], "watch_minutes": 0}))
            self.assertEqual(tb.Settings.load(path).watch_minutes, 0)


class WatchApiTest(unittest.IsolatedAsyncioTestCase):
    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.settings = settings(self.tmp.name)
        self.app = tb.make_app(self.settings, TOKEN)
        self.real = tb.launch
        self.watched: list[tb.Watch | None] = []
        tb.WATCHES.by_id.clear()

        async def launch(_settings: tb.Settings, _tv: tb.Tv, _target: tb.Target, watch: tb.Watch | None = None) -> str:
            self.watched.append(watch)
            return "link"

        tb.launch = launch

    def tearDown(self) -> None:
        tb.launch = self.real
        tb.WATCHES.by_id.clear()
        self.tmp.cleanup()

    async def test_a_launch_with_watch_answers_its_id_and_the_watch_its_state(self) -> None:
        response = await call(self.app, {"tv": "living", "link": "https://www.netflix.com/title/1", "app": "com.netflix.ninja", "watch": True})
        answer = json.loads(response.body)
        self.assertEqual(answer["mode"], "link")
        watch = self.watched[0]
        assert watch is not None
        self.assertEqual((answer["watch"], watch.app, watch.tv), (watch.id, "com.netflix.ninja", "living"))
        state = await get(self.app, f"/watch/{watch.id}")
        self.assertEqual(json.loads(cast_body(state)), {"state": "watching", "reason": "", "app": True})
        watch.observe_power(False, tb.time.time())
        self.assertEqual(json.loads(cast_body(await get(self.app, f"/watch/{watch.id}")))["reason"], "standby")
        self.assertEqual((await get(self.app, f"/watch/{watch.id}", token="wrong")).status, 401)
        self.assertEqual((await get(self.app, "/watch/someone-elses")).status, 404)

    async def test_no_watch_unless_asked_for_and_allowed(self) -> None:
        response = await call(self.app, {"tv": "living", "app": "com.netflix.ninja"})
        self.assertEqual(json.loads(response.body), {"mode": "link"})
        self.settings.watch_minutes = 0
        response = await call(self.app, {"tv": "living", "app": "com.netflix.ninja", "watch": True})
        self.assertEqual(json.loads(response.body), {"mode": "link"})
        self.assertEqual(self.watched, [None, None])

    async def test_a_failed_launch_drops_its_watch(self) -> None:
        async def fails(_settings: tb.Settings, tv: tb.Tv, _target: tb.Target, watch: tb.Watch | None = None) -> str:
            del watch
            raise tb.TvError(f"{tv.name}: not reachable", 504)

        tb.launch = fails
        response = await call(self.app, {"tv": "box", "app": "com.netflix.Netflix", "watch": True})
        self.assertEqual(response.status, 504)
        self.assertEqual(tb.WATCHES.by_id, {})


def cast_body(response: web.StreamResponse) -> bytes:
    assert isinstance(response, web.Response) and response.body is not None
    return bytes(response.body)  # type: ignore[arg-type]


class WatchFeedTest(unittest.IsolatedAsyncioTestCase):
    """The watch fed by the TVs' libraries (stand-ins), with short times."""

    def setUp(self) -> None:
        self.tmp = tempfile.TemporaryDirectory()
        self.settings = settings(self.tmp.name)
        self.saved = (tb.AWAY_SECONDS, tb.TICK_SECONDS, tb._apple_media)
        tb.AWAY_SECONDS, tb.TICK_SECONDS = 0.05, 0.01

    def tearDown(self) -> None:
        tb.AWAY_SECONDS, tb.TICK_SECONDS, tb._apple_media = self.saved
        self.tmp.cleanup()

    def watch(self, tv: str, app: str, sees_app: bool = True) -> tb.Watch:
        return tb.Watch(id="w", tv=tv, app=app, started=tb.time.time(), limit=60.0, window=30.0, sees_app=sees_app)

    async def test_android_the_app_leaving_ends_it_and_the_connection_closes(self) -> None:
        remote = FakeAndroidRemote(current_app="com.netflix.ninja")
        watch = self.watch("living", "com.netflix.ninja")
        remote.add_current_app_updated_callback(lambda app: watch.observe_app(app, tb.time.time()))
        task = asyncio.create_task(tb.android_watch(remote, watch))
        await asyncio.sleep(0.03)
        self.assertTrue(remote.reconnecting and watch.seen)
        remote.app_is("com.google.android.tvlauncher")
        await asyncio.wait_for(task, 2)
        self.assertEqual(watch.reason, "app")
        self.assertTrue(remote.disconnected)

    async def test_android_a_launch_with_a_watch_sees_the_links_app_from_the_start(self) -> None:
        (self.settings.data_dir / "android-cert.pem").write_text("cert")
        remote = FakeAndroidRemote(current_app="com.google.android.tvlauncher")
        real = tb._android_remote

        async def fake_remote(_settings: tb.Settings, _tv: tb.Tv) -> Any:
            return remote

        tb._android_remote = fake_remote
        try:
            watch = self.watch("living", "")
            launching = asyncio.create_task(tb.android_launch(self.settings, self.settings.tvs["living"], tb.Target("link", "https://www.disneyplus.com/video/1"), watch))
            await asyncio.sleep(0.02)
            # The TV reports the link's app while the launch still waits for its command to leave.
            remote.app_is("com.disney.disneyplus")
            self.assertEqual(await launching, "link")
            self.assertEqual(remote.sent, ["https://www.disneyplus.com/video/1"])
            self.assertFalse(remote.disconnected, "the connection stays for the watch")
            self.assertEqual((watch.app, watch.seen), ("com.disney.disneyplus", True))
            remote.app_is("com.google.android.tvlauncher")
            await asyncio.wait_for(asyncio.gather(*tb.WATCHES._tasks), 2)
            self.assertEqual(watch.reason, "app")
            self.assertTrue(remote.disconnected)
        finally:
            tb._android_remote = real

    async def test_android_standby_ends_it(self) -> None:
        remote = FakeAndroidRemote(current_app="com.netflix.ninja")
        watch = self.watch("living", "com.netflix.ninja")
        task = asyncio.create_task(tb.android_watch(remote, watch))
        await asyncio.sleep(0.02)
        remote.power_is(False)
        await asyncio.wait_for(task, 2)
        self.assertEqual(watch.reason, "standby")

    async def test_apple_without_airplay_standby_ends_it_though_pyatv_holds_listeners_weakly(self) -> None:
        atv = FakeAppleTV()
        watch = self.watch("box", "com.netflix.Netflix", sees_app=False)
        task = asyncio.create_task(tb.apple_watch(self.settings, self.settings.tvs["box"], atv, watch))
        await asyncio.sleep(0.03)
        gc.collect()
        atv.power.sleeps()
        await asyncio.wait_for(task, 2)
        self.assertEqual(watch.reason, "standby")
        self.assertTrue(atv.closed)
        self.assertFalse(atv.push_updater.started)

    async def test_apple_with_airplay_what_plays_ends_it(self) -> None:
        (self.settings.data_dir / "apple-box.json").write_text('{"identifier": "id", "credentials": "c", "airplay_credentials": "a"}')
        launch, media = FakeAppleTV(), FakeAppleTV(mrp=True)

        async def connect(_settings: tb.Settings, _tv: tb.Tv, credentials: str) -> Any:
            self.assertEqual(credentials, "a")
            return media

        tb._apple_media = connect
        watch = self.watch("box", "com.netflix.Netflix")
        task = asyncio.create_task(tb.apple_watch(self.settings, self.settings.tvs["box"], launch, watch))
        await asyncio.sleep(0.03)
        self.assertTrue(launch.closed, "the launch's connection is replaced")
        self.assertTrue(media.push_updater.started)
        gc.collect()
        media.metadata.playing_app = interface.App("Netflix", "com.netflix.Netflix")
        media.push_updater.plays(DeviceState.Playing)
        await asyncio.sleep(0.02)
        self.assertTrue(watch.seen)
        media.push_updater.plays(DeviceState.Paused)
        await asyncio.sleep(0.1)
        self.assertTrue(watch.watching, "paused is still watching")
        media.push_updater.plays(DeviceState.Idle)
        await asyncio.wait_for(task, 2)
        self.assertEqual(watch.reason, "app")
        self.assertTrue(media.closed)

    async def test_apple_when_the_airplay_connection_fails_standby_only(self) -> None:
        (self.settings.data_dir / "apple-box.json").write_text('{"identifier": "id", "credentials": "c", "airplay_credentials": "a"}')

        async def fails(_settings: tb.Settings, _tv: tb.Tv, _credentials: str) -> Any:
            raise tb.exceptions.ConnectionFailedError("refused")

        tb._apple_media = fails
        atv = FakeAppleTV()
        watch = self.watch("box", "com.netflix.Netflix")
        task = asyncio.create_task(tb.apple_watch(self.settings, self.settings.tvs["box"], atv, watch))
        await asyncio.sleep(0.03)
        self.assertFalse(watch.sees_app)
        atv.listener.connection_lost(ConnectionError("gone"))
        await asyncio.wait_for(task, 2)
        self.assertEqual(watch.reason, "lost")


if __name__ == "__main__":
    unittest.main()
