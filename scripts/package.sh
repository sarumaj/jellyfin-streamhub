#!/bin/sh
# SPDX-License-Identifier: GPL-3.0-or-later
# Builds the plugin of $TAG (vX.Y.Z) into dist/jellyfin-streamhub_X.Y.Z.zip: the assembly and the
# meta.json Jellyfin reads from a plugin's folder, and dist/tv-bridge_X.Y.Z.tar.gz. Prints the
# zip's MD5 (last), which the manifest names.
set -eu
: "${TAG:?}"
version=${TAG#v}
out=$(mktemp -d)
dotnet publish src/Jellyfin.Plugin.StreamHub -c Release -o "$out/publish" -p:Version="$version" --nologo -v q
mkdir -p "$out/plugin" dist
cp "$out/publish/Jellyfin.Plugin.StreamHub.dll" "$out/plugin/"
python3 - "$version" "$out/plugin/meta.json" <<'PY'
import datetime, json, sys
version, path = sys.argv[1], sys.argv[2]
meta = json.load(open("build/meta.json"))
meta.update(version=version + ".0", timestamp=datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"))
json.dump(meta, open(path, "w"), indent=2)
PY
(cd "$out/plugin" && zip -q -X "$OLDPWD/dist/jellyfin-streamhub_$version.zip" Jellyfin.Plugin.StreamHub.dll meta.json)
# tv-bridge for a host without Docker (a Raspberry Pi in the home network, which finds the TVs
# itself): the program and its pinned packages, for a virtual environment. Reproducible: the same
# files give the same archive, whose SHA-256 a deployment pins.
tar --sort=name --mtime=@0 --owner=0 --group=0 --numeric-owner -C tv-bridge -cf - tv_bridge.py requirements.txt \
  | gzip -n > "dist/tv-bridge_$version.tar.gz"
md5sum "dist/jellyfin-streamhub_$version.zip" | cut -d' ' -f1
