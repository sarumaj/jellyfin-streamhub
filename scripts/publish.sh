#!/bin/sh
# SPDX-License-Identifier: GPL-3.0-or-later
# Publishes dist/ as the release of $TAG through the Forgejo API ($API: the repository's API
# URL, $TOKEN: a token that may write releases). The notes are CHANGELOG.md's section of the
# version, else the commits since the previous tag.
#
# Run again, it keeps the release's files: a file already there with the same content is left as
# it is, one with other content stops the run, since deployments pin the files' checksums
# (package.sh builds the same files from the same tag, so a run again keeps them). REPLACE=true
# replaces such files.
set -eu
: "${TAG:?}" "${API:?}" "${TOKEN:?}"
version=${TAG#v}
notes=$(awk -v v="$version" '/^## / { if (found) exit; h = $2; gsub(/^\[|\]$/, "", h); sub(/^v/, "", h)
  if (h == v) { found = 1; next } } found' CHANGELOG.md 2>/dev/null || true)
if [ -z "$(printf '%s' "$notes" | tr -d '[:space:]')" ]; then
  previous=$(git describe --tags --abbrev=0 "$TAG^" 2>/dev/null || true)
  notes=$(git log --no-merges --format='- %s' ${previous:+"$previous.."}"$TAG")
fi
auth="Authorization: token $TOKEN"
body=$(python3 -c 'import json, sys; print(json.dumps({"tag_name": sys.argv[1], "name": sys.argv[1], "body": sys.argv[2]}))' "$TAG" "$notes")
tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT
code=$(curl -sS -H "$auth" -o "$tmp/release" -w '%{http_code}' "$API/releases/tags/$TAG")
case "$code" in
  200)
    id=$(python3 -c 'import json, sys; print(json.load(sys.stdin)["id"])' < "$tmp/release")
    curl -fsS -H "$auth" -o "$tmp/assets" "$API/releases/$id/assets"
    ;;
  404)
    id=""
    echo '[]' > "$tmp/assets"
    ;;
  *)
    echo "GET $API/releases/tags/$TAG returned HTTP $code" >&2
    cat "$tmp/release" >&2
    exit 1
    ;;
esac
# Each file's existing assets: "<id> <download URL>" per line.
existing() {
  python3 -c 'import json, sys
for a in json.load(open(sys.argv[1])):
    if a["name"] == sys.argv[2]:
        print(a["id"], a["browser_download_url"])' "$tmp/assets" "$1"
}
# First every file's check, then the release's notes and the uploads: a file that differs stops
# the run before anything of the release changed.
upload=""
for file in dist/*; do
  name=$(basename "$file")
  found=$(existing "$name")
  if [ -z "$found" ]; then
    upload="$upload $name"
    continue
  fi
  same=true
  for url in $(printf '%s\n' "$found" | cut -d' ' -f2); do
    curl -fsSL -H "$auth" -o "$tmp/old" "$url"
    cmp -s "$tmp/old" "$file" || same=false
  done
  if [ "$same" = true ]; then
    echo "kept $name: the release has it already, the same"
  elif [ "${REPLACE:-}" = true ]; then
    upload="$upload $name"
  else
    echo "::error::The release $TAG has $name already, with other content: a deployment may pin its checksum. Release a new version, or run the release workflow by hand with replace (then update the pinned checksums)." >&2
    exit 1
  fi
done
if [ -n "$id" ]; then
  curl -fsS -X PATCH -H "$auth" -H 'Content-Type: application/json' -d "$body" "$API/releases/$id" >/dev/null
else
  created=$(curl -fsS -H "$auth" -H 'Content-Type: application/json' -d "$body" "$API/releases")
  id=$(printf '%s' "$created" | python3 -c 'import json, sys; print(json.load(sys.stdin)["id"])')
fi
for name in $upload; do
  for asset in $(existing "$name" | cut -d' ' -f1); do
    curl -fsS -X DELETE -H "$auth" "$API/releases/$id/assets/$asset"
    echo "removed the old $name"
  done
  curl -fsS -H "$auth" -F "attachment=@dist/$name" "$API/releases/$id/assets?name=$name" >/dev/null
  echo "uploaded $name"
done
