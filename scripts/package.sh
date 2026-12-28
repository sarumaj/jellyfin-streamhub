#!/bin/sh
# SPDX-License-Identifier: GPL-3.0-or-later
# Builds the plugin of $TAG (vX.Y.Z) into dist/jellyfin-streamhub_X.Y.Z.zip: the assembly and the
# meta.json Jellyfin reads from a plugin's folder, and dist/tv-bridge_X.Y.Z.tar.gz. Prints the
# zip's MD5 (last), which the manifest names.
#
# Reproducible: the same commit gives the same files, byte for byte, wherever it is built, since
# deployments pin their checksums and a release that runs again keeps its files only if they are
# the same. The time in them is the commit's ($SOURCE_DATE_EPOCH, else the checked-out commit's
# time), the build's paths are mapped to /_/, the zip has fixed times and modes and no extra
# fields.
set -eu
: "${TAG:?}"
version=${TAG#v}
epoch=${SOURCE_DATE_EPOCH:-$(git log -1 --format=%ct HEAD)}
export SOURCE_DATE_EPOCH="$epoch" TZ=UTC
out=$(mktemp -d)
trap 'rm -rf "$out"' EXIT
dotnet publish src/Jellyfin.Plugin.StreamHub -c Release -o "$out/publish" -p:Version="$version" \
  -p:Deterministic=true -p:ContinuousIntegrationBuild=true -p:PathMap="$PWD=/_/" --nologo -v q
mkdir -p "$out/plugin" dist
cp "$out/publish/Jellyfin.Plugin.StreamHub.dll" "$out/plugin/"
python3 - "$version" "$epoch" "$out/plugin/meta.json" <<'PY'
import datetime, json, sys
version, epoch, path = sys.argv[1], int(sys.argv[2]), sys.argv[3]
meta = json.load(open("build/meta.json"))
timestamp = datetime.datetime.fromtimestamp(epoch, datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
meta.update(version=version + ".0", timestamp=timestamp)
json.dump(meta, open(path, "w"), indent=2)
PY
chmod 644 "$out/plugin/Jellyfin.Plugin.StreamHub.dll" "$out/plugin/meta.json"
touch -d "@$epoch" "$out/plugin/Jellyfin.Plugin.StreamHub.dll" "$out/plugin/meta.json"
rm -f "dist/jellyfin-streamhub_$version.zip"
(cd "$out/plugin" && zip -q -X -D "$OLDPWD/dist/jellyfin-streamhub_$version.zip" Jellyfin.Plugin.StreamHub.dll meta.json)
# tv-bridge for a host without Docker (a Raspberry Pi in the home network, which finds the TVs
# itself): the program and its pinned packages, for a virtual environment.
tar --sort=name --mtime=@0 --owner=0 --group=0 --numeric-owner -C tv-bridge -cf - tv_bridge.py requirements.txt \
  | gzip -n > "dist/tv-bridge_$version.tar.gz"
md5sum "dist/jellyfin-streamhub_$version.zip" | cut -d' ' -f1
