# syntax=docker/dockerfile:1@sha256:572cebbc2b15e6f84c077742952674889cb63cd5e9b80abdffcbe587b6f19183
# SPDX-License-Identifier: GPL-3.0-or-later
# tv-bridge (tv_bridge.py): Android TV's remote protocol (androidtvremote2) and Apple TV's
# Companion protocol (pyatv), with aiohttp for its API. Every package from wheels, checked
# against its hashes. Runs as an unprivileged user; /data keeps the pairings' keys.
FROM docker.io/library/python:3.15.3-slim-trixie@sha256:b70a7fb3e60ceaf202ec9643be7d05cfddd334840ec58c54cda64242d743e41d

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
