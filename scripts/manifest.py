#!/usr/bin/env python3
# SPDX-License-Identifier: GPL-3.0-or-later
"""Adds a release to manifest.json, the plugin repository Jellyfin installs StreamHub from.

Usage: manifest.py <manifest.json> <version X.Y.Z> <sourceUrl> <md5> [changelog]

The plugin's entry comes from build/meta.json (of the current directory: the released tag's);
its versions are kept newest first, a version released again replaces its entry.
"""

import datetime
import json
import sys
from pathlib import Path


def update(manifest: list[dict], meta: dict, version: str, url: str, md5: str, changelog: str, now: str) -> list[dict]:
    """The manifest with the version's entry first."""
    entry = next((p for p in manifest if p.get("guid") == meta["guid"]), None)
    if entry is None:
        entry = {k: meta[k] for k in ("guid", "name", "description", "overview", "owner", "category")}
        entry["imageUrl"] = ""
        entry["versions"] = []
        manifest.append(entry)
    full = version + ".0"
    versions = [v for v in entry["versions"] if v.get("version") != full]
    versions.insert(0, {
        "version": full,
        "changelog": changelog,
        "targetAbi": meta["targetAbi"],
        "sourceUrl": url,
        "checksum": md5,
        "timestamp": now,
    })
    entry["versions"] = versions
    return manifest


def main(argv: list[str]) -> int:
    """The command line (see the module's docstring)."""
    if len(argv) < 5:
        print(__doc__, file=sys.stderr)
        return 2
    path = Path(argv[1])
    manifest = json.loads(path.read_text(encoding="utf-8")) if path.exists() else []
    meta = json.loads(Path("build/meta.json").read_text(encoding="utf-8"))
    now = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
    changelog = argv[5] if len(argv) > 5 else ""
    path.write_text(json.dumps(update(manifest, meta, argv[2], argv[3], argv[4], changelog, now), indent=2) + "\n", encoding="utf-8")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
