#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
"""Proposes a release for manifest.json on main as a pull request, which the owner merges.

Usage: manifest_pr.py <version X.Y.Z> <sourceUrl> <md5> [changelog]
Environment: API (the repository's API URL), TOKEN (a token that may push branches and write pull
requests). Run in a Git repository whose remote origin is the repository.

main is protected, so the release workflow does not push to it: it pushes the manifest to the
branch release-manifest with Git and opens a pull request from it. While that pull request is
open, a further release adds its version there too; a branch left from a pull request that was
merged or closed is deleted and starts again from main (the release workflow runs one release at
a time). A version already in main's manifest with the same file and checksum is left as it is,
so a run that is repeated changes nothing.

The branch is written with git push, not with Forgejo's branch or contents API: those push on the
server on behalf of the Actions user without its permission (Forgejo 17's pre-receive hook gets
no GITEA_ACTION_PERM for them), so the hook refuses them and the API answers 500 (or 403 when the
commit starts from protected main). A git push over HTTP with the same token carries the
permission and is accepted for a branch without protection.
"""

import base64
import datetime
import json
import os
import subprocess
import sys
import urllib.error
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


# (git's arguments, its standard input or None) -> its standard output; raises on failure
Git = Callable[[list[str], str | None], str]


def git_runner(token: str, cwd: str | None = None) -> Git:
    """git in the directory (the current one by default), signed in to origin with the token (in
    its environment, not its arguments, which other processes can read)."""
    auth = base64.b64encode(f"ci:{token}".encode()).decode()
    env = {**os.environ, "GIT_CONFIG_COUNT": "1", "GIT_CONFIG_KEY_0": "http.extraHeader",
           "GIT_CONFIG_VALUE_0": f"Authorization: Basic {auth}", "GIT_TERMINAL_PROMPT": "0",
           "GIT_AUTHOR_NAME": AUTHOR["name"], "GIT_AUTHOR_EMAIL": AUTHOR["email"],
           "GIT_COMMITTER_NAME": AUTHOR["name"], "GIT_COMMITTER_EMAIL": AUTHOR["email"]}

    def git(args: list[str], stdin: str | None = None) -> str:
        run = subprocess.run(["git", *args], input=stdin, env=env, cwd=cwd, capture_output=True, text=True,
                             timeout=120)
        if run.returncode != 0:
            error = run.stderr.strip().replace(token, "***").replace(auth, "***")
            raise RuntimeError(f"git {args[0]} failed: {error}")
        return run.stdout

    return git


def fetch(git: Git, branch: str) -> str | None:
    """Fetches origin's branch to refs/remotes/origin/<branch>; its commit, None without it."""
    if not git(["ls-remote", "--heads", "origin", f"refs/heads/{branch}"], None).strip():
        return None
    git(["fetch", "-q", "--no-tags", "origin", f"+refs/heads/{branch}:refs/remotes/origin/{branch}"], None)
    return git(["rev-parse", f"refs/remotes/origin/{branch}"], None).strip()


def read(git: Git, commit: str) -> list[dict]:
    """The manifest of a commit, empty without one."""
    if not git(["ls-tree", "--name-only", commit, "--", FILE], None).strip():
        return []
    return json.loads(git(["show", f"{commit}:{FILE}"], None))


def commit(git: Git, parent: str, manifest: list[dict], message: str) -> str:
    """A commit on the parent with this manifest (the parent's tree with the file replaced: the
    checkout and its index stay as they are)."""
    blob = git(["hash-object", "-w", "--stdin"], json.dumps(manifest, indent=2) + "\n").strip()
    entries = [line for line in git(["ls-tree", "-z", parent], None).split("\0")
               if line and line.split("\t", 1)[1] != FILE]
    tree = git(["mktree", "-z"], "".join(e + "\0" for e in [*entries, f"100644 blob {blob}\t{FILE}"])).strip()
    return git(["commit-tree", tree, "-p", parent, "-m", message], None).strip()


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


def propose(request: Request, git: Git, meta: dict, version: str, url: str, md5: str, changelog: str,
            now: str) -> str:
    """Puts the version into the branch's manifest and keeps a pull request of it open; says what it did."""
    guid = meta["guid"]
    main_commit = fetch(git, "main")
    if main_commit is None:
        raise RuntimeError("origin has no branch main")
    main = read(git, main_commit)
    pull = open_pull(request)
    branch_commit = fetch(git, BRANCH)
    if branch_commit is not None and pull is None:
        # Left from a pull request that was merged or closed: start again from main.
        git(["push", "-q", f"--force-with-lease=refs/heads/{BRANCH}:{branch_commit}", "origin",
             f":refs/heads/{BRANCH}"], None)
        branch_commit = None
    if branch_commit is None and pull is not None:
        # The pull request's branch is gone, and with it the versions waiting there: a person
        # decides (close the pull request, and the next run opens a new one from main).
        raise RuntimeError(f"pull request #{pull['number']} is open, but its branch {BRANCH} is gone")
    if released(main, guid, version, url, md5):
        return f"main's {FILE} has {version} already"

    def title(manifest: list[dict]) -> str:
        """The pull request's title: the versions waiting in its manifest, newest first."""
        merged = {(v.get("version"), v.get("checksum")) for v in versions(main, guid)}
        waiting = ", ".join("v" + v["version"].removesuffix(".0") for v in versions(manifest, guid)
                            if (v.get("version"), v.get("checksum")) not in merged)
        return f"chore(release): {waiting or 'v' + version} in the plugin manifest"

    branch = read(git, branch_commit) if branch_commit is not None else None
    if branch is not None and released(branch, guid, version, url, md5):
        # A run again, maybe after its title update failed: the title as the branch is.
        if pull["title"] != title(branch):
            call(request, "PATCH", f"/pulls/{pull['number']}", {"title": title(branch)})
        return f"pull request #{pull['number']} has {version} already"
    # The open pull request's manifest (main's and the versions still waiting there, as they are)
    # or main's, with this version.
    manifest = update(json.loads(json.dumps(branch if branch is not None else main)), meta,
                      version, url, md5, changelog, now)
    entry = next(p for p in manifest if p.get("guid") == guid)
    entry["versions"].sort(key=lambda v: [int(n) for n in v["version"].split(".")], reverse=True)
    new = commit(git, branch_commit or main_commit, manifest, f"chore(release): v{version} in the plugin manifest")
    # A fast-forward of the branch as it was read (or its creation): a branch that changed in
    # the meantime stops the run instead of losing a commit.
    git(["push", "-q", f"--force-with-lease=refs/heads/{BRANCH}:{branch_commit or ''}", "origin",
         f"{new}:refs/heads/{BRANCH}"], None)
    if pull is not None:
        call(request, "PATCH", f"/pulls/{pull['number']}", {"title": title(manifest)})
        return f"added {version} to pull request #{pull['number']}"
    created = call(request, "POST", "/pulls", {
        "base": "main",
        "head": BRANCH,
        "title": title(manifest),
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
    print(propose(request, git_runner(os.environ["TOKEN"]), meta, argv[1], argv[2], argv[3], changelog, now))
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
