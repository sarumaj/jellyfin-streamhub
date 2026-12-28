# SPDX-License-Identifier: GPL-3.0-or-later
"""Tests of the release's scripts: publish.sh against a stand-in of Forgejo's release API (a
release's files are kept, not silently replaced), manifest.py's entries, and manifest_pr.py's
pull request of the manifest against a stand-in of the contents and pull request API."""

import base64
import email.parser
import json
import os
import shutil
import subprocess
import sys
import tempfile
import threading
import unittest
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any
from urllib.parse import parse_qs, urlparse

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts"))

import manifest  # noqa: E402
import manifest_pr  # noqa: E402

META = json.loads((ROOT / "build" / "meta.json").read_text(encoding="utf-8"))
GUID = META["guid"]


class Releases:
    """Forgejo's release API of one repository, in memory: releases by tag, their files."""

    def __init__(self) -> None:
        self.releases: dict[str, int] = {}
        self.assets: dict[int, dict[str, Any]] = {}
        self.calls: list[str] = []
        self.lock = threading.Lock()


def serve(state: Releases) -> tuple[ThreadingHTTPServer, str]:
    """A server of the stand-in on a free port and its API URL."""

    class Handler(BaseHTTPRequestHandler):
        def log_message(self, *args: Any) -> None:
            pass

        def reply(self, code: int, body: Any = None, raw: bytes | None = None) -> None:
            data = raw if raw is not None else (json.dumps(body).encode() if body is not None else b"")
            self.send_response(code)
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def body(self) -> bytes:
            return self.rfile.read(int(self.headers.get("Content-Length", 0)))

        def handle_any(self) -> None:
            url = urlparse(self.path)
            parts = url.path.strip("/").split("/")
            with state.lock:
                state.calls.append(f"{self.command} {url.path}")
                if self.headers.get("Authorization") != "token secret":
                    return self.reply(401)
                if parts[0] == "download":
                    return self.reply(200, raw=state.assets[int(parts[1])]["data"])
                if parts[:2] != ["api", "releases"]:
                    return self.reply(404)
                rest = parts[2:]
                if self.command == "GET" and rest[:1] == ["tags"]:
                    rid = state.releases.get(rest[1])
                    return self.reply(200, {"id": rid}) if rid else self.reply(404, {})
                if self.command == "POST" and not rest:
                    tag = json.loads(self.body())["tag_name"]
                    state.releases[tag] = len(state.releases) + 1
                    return self.reply(201, {"id": state.releases[tag]})
                if self.command == "PATCH" and len(rest) == 1:
                    self.body()
                    return self.reply(200, {"id": int(rest[0])})
                rid = int(rest[0])
                if self.command == "GET" and rest[1:] == ["assets"]:
                    port = self.server.server_address[1]
                    return self.reply(200, [
                        {"id": aid, "name": a["name"], "browser_download_url": f"http://127.0.0.1:{port}/download/{aid}"}
                        for aid, a in sorted(state.assets.items()) if a["release"] == rid
                    ])
                if self.command == "DELETE" and rest[1:2] == ["assets"]:
                    del state.assets[int(rest[2])]
                    return self.reply(204)
                if self.command == "POST" and rest[1:] == ["assets"]:
                    name = parse_qs(url.query)["name"][0]
                    head = f"Content-Type: {self.headers['Content-Type']}\r\n\r\n".encode()
                    msg = email.parser.BytesParser().parsebytes(head + self.body())
                    data = next(p.get_payload(decode=True) for p in msg.get_payload())
                    aid = max(state.assets, default=0) + 1
                    state.assets[aid] = {"release": rid, "name": name, "data": data}
                    return self.reply(201, {"id": aid})
                return self.reply(404)

        do_GET = do_POST = do_PATCH = do_DELETE = handle_any

    server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    return server, f"http://127.0.0.1:{server.server_address[1]}/api"


class PublishTest(unittest.TestCase):
    """scripts/publish.sh: a new release gets its files; run again, it keeps them."""

    def setUp(self) -> None:
        self.state = Releases()
        self.server, self.api = serve(self.state)
        self.addCleanup(self.server.server_close)
        self.addCleanup(self.server.shutdown)
        self.dir = Path(tempfile.mkdtemp())
        self.addCleanup(shutil.rmtree, self.dir)
        (self.dir / "dist").mkdir()
        (self.dir / "CHANGELOG.md").write_text("# Changelog\n\n## 1.2.3 - 2026-12-28\n\n- a fix\n")
        self.write(b"zip one", b"tar one")

    def write(self, zip_data: bytes, tar_data: bytes) -> None:
        (self.dir / "dist" / "jellyfin-streamhub_1.2.3.zip").write_bytes(zip_data)
        (self.dir / "dist" / "tv-bridge_1.2.3.tar.gz").write_bytes(tar_data)

    def publish(self, replace: str = "") -> subprocess.CompletedProcess:
        env = {**os.environ, "TAG": "v1.2.3", "API": self.api, "TOKEN": "secret", "REPLACE": replace}
        return subprocess.run(["sh", str(ROOT / "scripts" / "publish.sh")], cwd=self.dir, env=env,
                              capture_output=True, text=True, timeout=60)

    def files(self) -> dict[str, bytes]:
        return {a["name"]: a["data"] for a in self.state.assets.values()}

    def test_a_new_release_gets_its_files(self) -> None:
        run = self.publish()
        self.assertEqual(run.returncode, 0, run.stderr)
        self.assertEqual(self.files(), {"jellyfin-streamhub_1.2.3.zip": b"zip one", "tv-bridge_1.2.3.tar.gz": b"tar one"})

    def test_run_again_with_the_same_files_keeps_them(self) -> None:
        self.assertEqual(self.publish().returncode, 0)
        ids = set(self.state.assets)
        run = self.publish()
        self.assertEqual(run.returncode, 0, run.stderr)
        self.assertEqual(set(self.state.assets), ids)
        self.assertIn("kept jellyfin-streamhub_1.2.3.zip", run.stdout)
        self.assertNotIn("uploaded", run.stdout)

    def test_a_file_with_other_content_stops_the_run_before_any_change(self) -> None:
        self.assertEqual(self.publish().returncode, 0)
        self.write(b"zip two", b"tar one")
        before = dict(self.state.assets)
        start = len(self.state.calls)
        run = self.publish()
        self.assertNotEqual(run.returncode, 0)
        self.assertIn("jellyfin-streamhub_1.2.3.zip already, with other content", run.stderr)
        self.assertEqual(self.state.assets, before)
        self.assertFalse([c for c in self.state.calls[start:] if c.startswith(("DELETE", "PATCH", "POST"))])

    def test_a_differing_file_stops_the_run_before_a_missing_one_is_added(self) -> None:
        (self.dir / "dist" / "tv-bridge_1.2.3.tar.gz").unlink()
        self.assertEqual(self.publish().returncode, 0)
        self.write(b"zip two", b"tar one")
        self.assertNotEqual(self.publish().returncode, 0)
        self.assertEqual(self.files(), {"jellyfin-streamhub_1.2.3.zip": b"zip one"})

    def test_a_missing_file_is_added_to_an_existing_release(self) -> None:
        (self.dir / "dist" / "tv-bridge_1.2.3.tar.gz").unlink()
        self.assertEqual(self.publish().returncode, 0)
        self.write(b"zip one", b"tar one")
        run = self.publish()
        self.assertEqual(run.returncode, 0, run.stderr)
        self.assertEqual(self.files(), {"jellyfin-streamhub_1.2.3.zip": b"zip one", "tv-bridge_1.2.3.tar.gz": b"tar one"})

    def test_replace_replaces_a_file_with_other_content(self) -> None:
        self.assertEqual(self.publish().returncode, 0)
        self.write(b"zip two", b"tar one")
        run = self.publish(replace="true")
        self.assertEqual(run.returncode, 0, run.stderr)
        self.assertEqual(self.files(), {"jellyfin-streamhub_1.2.3.zip": b"zip two", "tv-bridge_1.2.3.tar.gz": b"tar one"})
        self.assertEqual(len(self.state.assets), 2)
        self.assertIn("kept tv-bridge_1.2.3.tar.gz", run.stdout)

    def test_replace_false_is_no_replace(self) -> None:
        self.assertEqual(self.publish().returncode, 0)
        self.write(b"zip two", b"tar one")
        self.assertNotEqual(self.publish(replace="false").returncode, 0)


def url(version: str) -> str:
    return f"https://example.org/releases/download/v{version}/jellyfin-streamhub_{version}.zip"


class ManifestTest(unittest.TestCase):
    """scripts/manifest.py: the plugin's versions, newest first."""

    def test_a_new_manifest_gets_the_plugin_and_its_version(self) -> None:
        m = manifest.update([], META, "1.0.0", url("1.0.0"), "a" * 32, "notes", "2026-12-28T00:00:00Z")
        self.assertEqual(m[0]["guid"], GUID)
        self.assertEqual(m[0]["versions"][0]["version"], "1.0.0.0")
        self.assertEqual(m[0]["versions"][0]["targetAbi"], META["targetAbi"])

    def test_a_version_released_again_replaces_its_entry(self) -> None:
        m = manifest.update([], META, "1.0.0", url("1.0.0"), "a" * 32, "", "t1")
        m = manifest.update(m, META, "1.1.0", url("1.1.0"), "b" * 32, "", "t2")
        m = manifest.update(m, META, "1.0.0", url("1.0.0"), "c" * 32, "", "t3")
        self.assertEqual([(v["version"], v["checksum"]) for v in m[0]["versions"]],
                         [("1.0.0.0", "c" * 32), ("1.1.0.0", "b" * 32)])


class Repository:
    """Forgejo's contents, branch and pull request API of one repository, in memory."""

    def __init__(self, main: list[dict] | None) -> None:
        self.files: dict[str, str] = {}
        if main is not None:
            self.files["main"] = json.dumps(main)
        self.pulls: list[dict] = []
        self.calls: list[str] = []
        self.branches: set[str] = {"main"}

    def request(self, method: str, path: str, body: Any = None) -> tuple[int, Any]:
        self.calls.append(f"{method} {path}")
        url = urlparse(path)
        if method == "GET" and url.path == "/contents/manifest.json":
            ref = parse_qs(url.query)["ref"][0]
            if ref not in self.files:
                return 404, None
            content = self.files[ref]
            return 200, {"content": base64.b64encode(content.encode()).decode(), "sha": f"sha-{hash(content)}"}
        if method == "POST" and url.path == "/branches":
            if body["new_branch_name"] in self.branches:
                return 409, None
            self.branches.add(body["new_branch_name"])
            if body["old_ref_name"] in self.files:
                self.files[body["new_branch_name"]] = self.files[body["old_ref_name"]]
            return 201, {}
        if method in ("PUT", "POST") and url.path == "/contents/manifest.json":
            # main is protected (a push allowlist): the API refuses any commit that starts from it.
            if body["branch"] == "main":
                return 403, None
            content = base64.b64decode(body["content"]).decode()
            if "new_branch" in body:
                if body["new_branch"] in self.files:
                    return 422, None
                target = body["new_branch"]
            else:
                target = body["branch"]
            if method == "PUT":
                old = self.files.get(body["branch"])
                if old is None or body.get("sha") != f"sha-{hash(old)}":
                    return 409, None
            self.files[target] = content
            return 201, {}
        if method == "DELETE" and url.path == f"/branches/{manifest_pr.BRANCH}":
            self.files.pop(manifest_pr.BRANCH, None)
            self.branches.discard(manifest_pr.BRANCH)
            return 204, None
        if method == "GET" and url.path == "/pulls":
            page = int(parse_qs(url.query)["page"][0])
            open_ = [p for p in self.pulls if p["state"] == "open"]
            return 200, open_[(page - 1) * 50:page * 50]
        if method == "POST" and url.path == "/pulls":
            if any(p["state"] == "open" and p["head"] == {"ref": body["head"], "repo_id": 1} for p in self.pulls):
                return 409, None
            pull = {"number": len(self.pulls) + 1, "state": "open", "title": body["title"],
                    "head": {"ref": body["head"], "repo_id": 1}, "base": {"ref": body["base"], "repo_id": 1}}
            self.pulls.append(pull)
            return 201, pull
        if method == "PATCH" and url.path.startswith("/pulls/"):
            pull = self.pulls[int(url.path.rsplit("/", 1)[1]) - 1]
            pull.update(body)
            return 200, pull
        return 404, None

    def manifest(self, ref: str) -> list[dict]:
        return json.loads(self.files[ref])

    def versions(self, ref: str) -> list[tuple[str, str]]:
        return [(v["version"], v["checksum"]) for v in manifest_pr.versions(self.manifest(ref), GUID)]

    def merge(self) -> None:
        """The owner merges the open pull request (the branch stays)."""
        pull = next(p for p in self.pulls if p["state"] == "open")
        self.files["main"] = self.files[pull["head"]["ref"]]
        pull["state"] = "closed"


def propose(repo: Repository, version: str, md5: str) -> str:
    return manifest_pr.propose(repo.request, META, version, url(version), md5, "notes", "2026-12-28T00:00:00Z")


class ManifestPullRequestTest(unittest.TestCase):
    """scripts/manifest_pr.py: a release's version for main's manifest, as a pull request."""

    def setUp(self) -> None:
        self.repo = Repository(manifest.update([], META, "0.1.0", url("0.1.0"), "0" * 32, "", "t0"))

    def test_a_release_opens_a_pull_request_and_never_writes_main(self) -> None:
        main = self.repo.files["main"]
        self.assertEqual(propose(self.repo, "0.2.0", "a" * 32), "opened pull request #1 with 0.2.0")
        self.assertEqual(self.repo.files["main"], main)
        self.assertEqual(self.repo.versions(manifest_pr.BRANCH), [("0.2.0.0", "a" * 32), ("0.1.0.0", "0" * 32)])
        self.assertEqual(self.repo.pulls[0]["title"], "chore(release): v0.2.0 in the plugin manifest")

    def test_run_again_changes_nothing(self) -> None:
        propose(self.repo, "0.2.0", "a" * 32)
        branch = self.repo.files[manifest_pr.BRANCH]
        self.assertEqual(propose(self.repo, "0.2.0", "a" * 32), "pull request #1 has 0.2.0 already")
        self.assertEqual(self.repo.files[manifest_pr.BRANCH], branch)
        self.assertEqual(len(self.repo.pulls), 1)

    def test_a_replaced_file_updates_the_open_pull_request(self) -> None:
        propose(self.repo, "0.2.0", "a" * 32)
        self.assertEqual(propose(self.repo, "0.2.0", "b" * 32), "added 0.2.0 to pull request #1")
        self.assertEqual(self.repo.versions(manifest_pr.BRANCH), [("0.2.0.0", "b" * 32), ("0.1.0.0", "0" * 32)])

    def test_a_further_release_joins_the_open_pull_request(self) -> None:
        propose(self.repo, "0.2.0", "a" * 32)
        self.assertEqual(propose(self.repo, "0.2.1", "b" * 32), "added 0.2.1 to pull request #1")
        self.assertEqual(self.repo.versions(manifest_pr.BRANCH),
                         [("0.2.1.0", "b" * 32), ("0.2.0.0", "a" * 32), ("0.1.0.0", "0" * 32)])
        self.assertEqual(self.repo.pulls[0]["title"], "chore(release): v0.2.1, v0.2.0 in the plugin manifest")

    def test_after_a_merge_the_next_release_starts_again_from_main(self) -> None:
        propose(self.repo, "0.2.0", "a" * 32)
        self.repo.merge()
        self.assertEqual(propose(self.repo, "0.2.0", "a" * 32), "main's manifest.json has 0.2.0 already")
        self.assertNotIn(manifest_pr.BRANCH, self.repo.files)
        self.assertEqual(propose(self.repo, "0.3.0", "c" * 32), "opened pull request #2 with 0.3.0")
        self.assertEqual(self.repo.versions(manifest_pr.BRANCH),
                         [("0.3.0.0", "c" * 32), ("0.2.0.0", "a" * 32), ("0.1.0.0", "0" * 32)])
        self.assertEqual(self.repo.pulls[1]["title"], "chore(release): v0.3.0 in the plugin manifest")

    def test_a_further_release_keeps_a_replaced_file_waiting_in_the_pull_request(self) -> None:
        propose(self.repo, "0.2.0", "a" * 32)
        self.repo.merge()
        self.assertEqual(propose(self.repo, "0.2.0", "b" * 32), "opened pull request #2 with 0.2.0")
        propose(self.repo, "0.2.1", "c" * 32)
        self.assertEqual(self.repo.versions(manifest_pr.BRANCH),
                         [("0.2.1.0", "c" * 32), ("0.2.0.0", "b" * 32), ("0.1.0.0", "0" * 32)])
        self.assertEqual(self.repo.pulls[1]["title"], "chore(release): v0.2.1, v0.2.0 in the plugin manifest")

    def test_a_waiting_version_keeps_its_own_entry(self) -> None:
        propose(self.repo, "0.2.0", "a" * 32)
        later = {**META, "targetAbi": "13.0.0.0"}
        manifest_pr.propose(self.repo.request, later, "0.3.0", url("0.3.0"), "c" * 32, "", "t")
        abis = [v["targetAbi"] for v in manifest_pr.versions(self.repo.manifest(manifest_pr.BRANCH), GUID)]
        self.assertEqual(abis, ["13.0.0.0", META["targetAbi"], META["targetAbi"]])

    def test_a_forks_pull_request_of_the_same_branch_name_is_not_ours(self) -> None:
        self.repo.pulls.append({"number": 1, "state": "open", "title": "a fork's",
                                "head": {"ref": manifest_pr.BRANCH, "repo_id": 2},
                                "base": {"ref": "main", "repo_id": 1}})
        self.assertEqual(propose(self.repo, "0.2.0", "a" * 32), "opened pull request #2 with 0.2.0")
        self.assertEqual(self.repo.pulls[0]["title"], "a fork's")

    def test_without_a_manifest_on_main_the_pull_request_adds_one(self) -> None:
        repo = Repository(None)
        self.assertEqual(propose(repo, "0.2.0", "a" * 32), "opened pull request #1 with 0.2.0")
        self.assertEqual(repo.versions(manifest_pr.BRANCH), [("0.2.0.0", "a" * 32)])

    def test_an_api_error_stops_the_run(self) -> None:
        def failing(method: str, path: str, body: Any = None) -> tuple[int, Any]:
            return (403, None) if method == "POST" and path == "/pulls" else self.repo.request(method, path, body)

        with self.assertRaisesRegex(RuntimeError, "POST /pulls returned HTTP 403"):
            manifest_pr.propose(failing, META, "0.2.0", url("0.2.0"), "a" * 32, "", "t")


if __name__ == "__main__":
    unittest.main()
