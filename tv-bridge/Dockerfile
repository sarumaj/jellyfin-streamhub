# syntax=docker/dockerfile:1@sha256:572cebbc2b15e6f84c077742952674889cb63cd5e9b80abdffcbe587b6f19183
# SPDX-License-Identifier: GPL-3.0-or-later
# tv-bridge (tv_bridge.py): Android TV's remote protocol (androidtvremote2) and Apple TV's
# Companion protocol (pyatv), with aiohttp for its API. Every package from wheels, checked
# against its hashes. Runs as an unprivileged user; /data keeps the pairings' keys.
FROM docker.io/library/python:3.13.11-slim-trixie@sha256:2b9c9803c6a287cafa0a8c917211dddd23dcd2016f049690ee5219f5d3f1636e

COPY requirements.txt /tmp/requirements.txt
RUN pip install --no-cache-dir --only-binary :all: --require-hashes --no-deps -r /tmp/requirements.txt \
 && rm /tmp/requirements.txt \
 && useradd --system --uid 10071 --home-dir /data tv-bridge \
 && mkdir -p /data && chown tv-bridge /data
COPY --chmod=0755 tv_bridge.py /usr/local/bin/tv-bridge

USER tv-bridge
VOLUME /data
EXPOSE 8080
HEALTHCHECK CMD ["python", "-c", "import urllib.request; urllib.request.urlopen('http://localhost:8080/health')"]
ENTRYPOINT ["tv-bridge"]
CMD ["serve"]
