#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
"""Proposes a release for manifest.json on main as a pull request, which the owner merges.

Usage: manifest_pr.py <version X.Y.Z> <sourceUrl> <md5> [changelog]
Environment: API (the repository's API URL), TOKEN (a token that may write branches and pull
requests).

main is protected, so the release workflow does not push to it: it writes the manifest to the
branch release-manifest and opens a pull request from it. While that pull request is open, a
further release adds its version there too; a branch left from a pull request that was merged or
closed starts again from main (the release workflow runs one release at a time). A version already in main's manifest with the same file and
checksum is left as it is, so a run that is repeated changes nothing.
"""

import base64
import datetime
import json
import os
import sys
import urllib.error
import urllib.parse
import urllib.request
from collections.abc import Callable
from pathlib import Path
from typing import Any

from manifest import update

BRANCH = "release-manifest"
FILE = "manifest.json"
AUTHOR = {"name": "Release workflow", "email": "release-workflow@noreply.invalid"}

# (method, path below the repository's API URL, JSON body or None) -> (HTTP status, JSON or None)
Request = Callable[[str, str, Any], tuple[int, Any]]


def http(api: str, token: str) -> Request:
    """Requests to the Forgejo API of a repository."""

    def request(method: str, path: str, body: Any = None) -> tuple[int, Any]:
        data = json.dumps(body).encode() if body is not None else None
        req = urllib.request.Request(api + path, data=data, method=method)
        req.add_header("Authorization", "token " + token)
        req.add_header("Accept", "application/json")
        if data is not None:
            req.add_header("Content-Type", "application/json")
        try:
            with urllib.request.urlopen(req, timeout=60) as resp:
                raw = resp.read()
                return resp.status, json.loads(raw) if raw else None
        except urllib.error.HTTPError as err:
            return err.code, None

    return request


def call(request: Request, method: str, path: str, body: Any = None) -> Any:
    """A request that must succeed."""
    status, data = request(method, path, body)
    if status >= 300:
        raise RuntimeError(f"{method} {path} returned HTTP {status}")
    return data


def read(request: Request, ref: str) -> tuple[list[dict], str] | None:
    """The manifest on a branch and its blob's SHA, None without the branch."""
    status, data = request("GET", f"/contents/{FILE}?ref={urllib.parse.quote(ref)}")
    if status == 404:
        return None
    if status >= 300:
        raise RuntimeError(f"GET /contents/{FILE}?ref={ref} returned HTTP {status}")
    return json.loads(base64.b64decode(data["content"])), data["sha"]


def open_pull(request: Request) -> dict | None:
    """The open pull request from the branch into main, of this repository (not a fork's)."""
    page = 1
    while True:
        pulls = call(request, "GET", f"/pulls?state=open&limit=50&page={page}")
        if not pulls:
            return None
        for pull in pulls:
            head, base = pull["head"], pull["base"]
            if head["ref"] == BRANCH and base["ref"] == "main" and head.get("repo_id") == base.get("repo_id"):
                return pull
        page += 1


def versions(manifest: list[dict], guid: str) -> list[dict]:
    """The plugin's versions in a manifest."""
    entry = next((p for p in manifest if p.get("guid") == guid), None)
    return entry["versions"] if entry else []


def released(manifest: list[dict], guid: str, version: str, url: str, md5: str) -> bool:
    """Whether the manifest names this version with this file and checksum."""
    return any(
        v.get("version") == version + ".0" and v.get("sourceUrl") == url and v.get("checksum") == md5
        for v in versions(manifest, guid)
    )


def encode(manifest: list[dict]) -> str:
    """The file's content, as the API takes it."""
    return base64.b64encode((json.dumps(manifest, indent=2) + "\n").encode()).decode()


def propose(request: Request, meta: dict, version: str, url: str, md5: str, changelog: str, now: str) -> str:
    """Puts the version into the branch's manifest and keeps a pull request of it open; says what it did."""
    guid = meta["guid"]
    main, main_sha = read(request, "main") or ([], None)
    pull = open_pull(request)
    branch = read(request, BRANCH)
    if branch is not None and pull is None:
        # Left from a pull request that was merged or closed: start again from main.
        call(request, "DELETE", f"/branches/{BRANCH}")
        branch = None
    if released(main, guid, version, url, md5):
        return f"main's {FILE} has {version} already"
    if branch is not None and released(branch[0], guid, version, url, md5):
        return f"pull request #{pull['number']} has {version} already"
    # The open pull request's manifest (main's and the versions still waiting there, as they are)
    # or main's, with this version.
    manifest = update(json.loads(json.dumps(branch[0] if branch is not None else main)), meta,
                      version, url, md5, changelog, now)
    entry = next(p for p in manifest if p.get("guid") == guid)
    entry["versions"].sort(key=lambda v: [int(n) for n in v["version"].split(".")], reverse=True)
    merged = {(v.get("version"), v.get("checksum")) for v in versions(main, guid)}
    waiting = ", ".join("v" + v["version"].removesuffix(".0") for v in entry["versions"]
                        if (v["version"], v["checksum"]) not in merged)
    title = f"chore(release): {waiting or 'v' + version} in the plugin manifest"
    body = {"content": encode(manifest), "message": f"chore(release): v{version} in the plugin manifest",
            "author": AUTHOR, "committer": AUTHOR}
    if branch is not None:
        call(request, "PUT", f"/contents/{FILE}", {**body, "branch": BRANCH, "sha": branch[1]})
        call(request, "PATCH", f"/pulls/{pull['number']}", {"title": title})
        return f"added {version} to pull request #{pull['number']}"
    # The branch first, then the file on it: Forgejo's contents API checks the protection of the
    # branch it starts from, so a commit "from main to a new branch" is refused (403) where main
    # takes pushes from its allowlist only, as here.
    call(request, "POST", "/branches", {"new_branch_name": BRANCH, "old_ref_name": "main"})
    if main_sha is None:
        call(request, "POST", f"/contents/{FILE}", {**body, "branch": BRANCH})
    else:
        call(request, "PUT", f"/contents/{FILE}", {**body, "branch": BRANCH, "sha": main_sha})
    created = call(request, "POST", "/pulls", {
        "base": "main",
        "head": BRANCH,
        "title": title,
        "body": f"The release workflow's {FILE} with v{version}, the plugin repository Jellyfin "
                f"reads (README, Install): merge it to offer the version in Jellyfin's catalog.",
    })
    return f"opened pull request #{created['number']} with {version}"


def main(argv: list[str]) -> int:
    """The command line (see the module's docstring)."""
    if len(argv) < 4 or not os.environ.get("API") or not os.environ.get("TOKEN"):
        print(__doc__, file=sys.stderr)
        return 2
    meta = json.loads(Path("build/meta.json").read_text(encoding="utf-8"))
    now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    changelog = argv[4] if len(argv) > 4 else ""
    request = http(os.environ["API"], os.environ["TOKEN"])
    print(propose(request, meta, argv[1], argv[2], argv[3], changelog, now))
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
