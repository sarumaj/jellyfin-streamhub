// SPDX-License-Identifier: GPL-3.0-or-later
/*
 * Unit tests for streamhub.js's browser HLS direct-play hook on POST /Items/{id}/PlaybackInfo.
 * Runs with Node's built-in test runner (node --test) with no external packages.
 */
'use strict';

const assert = require('node:assert/strict');
const fs = require('node:fs');
const path = require('node:path');
const { describe, it } = require('node:test');
const vm = require('node:vm');

const SCRIPT = fs.readFileSync(
  path.resolve(__dirname, '../../src/Jellyfin.Plugin.StreamHub/Web/streamhub.js'),
  'utf8',
);

function remoteHlsSource(overrides = {}) {
  return {
    Id: '81a98f3a085e0b4ed50b738d0048203b',
    Protocol: 'Http',
    IsRemote: true,
    Container: 'hls',
    Path: 'https://manifest-arte.akamaized.net/api/manifest/v1/Generate/demo/110201-001-A.m3u8',
    SupportsDirectPlay: false,
    SupportsDirectStream: false,
    SupportsTranscoding: false,
    TranscodingUrl: null,
    RequiredHttpHeaders: {},
    ...overrides,
  };
}

function loadStreamHub({ hasMediaSource = true, canPlayHls = '', fetchHandler } = {}) {
  class FakeXHR {
    constructor(rawResponse = '') {
      this._raw = rawResponse;
    }

    open(method, url) {
      this._method = method;
      this._url = url;
    }

    get responseText() {
      return typeof this._raw === 'string' ? this._raw : JSON.stringify(this._raw);
    }

    get response() {
      return this._raw;
    }
  }

  const fakeFetch =
    fetchHandler ||
    (async () =>
      new Response(JSON.stringify({ MediaSources: [remoteHlsSource()] }), {
        status: 200,
        headers: { 'content-type': 'application/json' },
      }));

  const fakeWindow = {
    location: { pathname: '/web/index.html', hash: '' },
    MediaSource: hasMediaSource ? function MediaSource() {} : undefined,
    XMLHttpRequest: FakeXHR,
    fetch: fakeFetch,
    addEventListener: () => {},
    setTimeout: () => 0,
    clearTimeout: () => {},
  };

  const fakeDocument = {
    documentElement: { lang: 'en' },
    readyState: 'loading',
    addEventListener: () => {},
    createElement: () => ({ canPlayType: () => canPlayHls }),
  };

  const ctx = vm.createContext({
    window: fakeWindow,
    document: fakeDocument,
    navigator: { language: 'en' },
    MutationObserver: class {
      observe() {}
    },
    Response,
    URL,
  });

  vm.runInContext(SCRIPT, ctx);
  return { fakeWindow, FakeXHR };
}

describe('streamhub.js HLS direct-play hook', () => {
  it('enables SupportsDirectPlay on XHR PlaybackInfo responseText for remote hls', () => {
    const { FakeXHR } = loadStreamHub();
    const xhr = new FakeXHR(JSON.stringify({ MediaSources: [remoteHlsSource()] }));
    xhr.open('POST', 'https://tv.ciepiela.org/Items/81a98f3a/PlaybackInfo?UserId=abc');

    const parsed = JSON.parse(xhr.responseText);
    assert.equal(parsed.MediaSources[0].SupportsDirectPlay, true);
    assert.equal(parsed.MediaSources[0].SupportsTranscoding, false);
  });

  it('enables SupportsDirectPlay on XHR response for both string and json responseType', () => {
    const { FakeXHR } = loadStreamHub();

    const xhrStr = new FakeXHR(JSON.stringify({ MediaSources: [remoteHlsSource({ Container: 'm3u8' })] }));
    xhrStr.open('POST', '/Items/81a98f3a/PlaybackInfo');
    assert.equal(JSON.parse(xhrStr.response).MediaSources[0].SupportsDirectPlay, true);

    const obj = { MediaSources: [remoteHlsSource()] };
    const xhrObj = new FakeXHR(obj);
    xhrObj.open('POST', '/Items/81a98f3a/PlaybackInfo');
    assert.equal(xhrObj.response.MediaSources[0].SupportsDirectPlay, true);
  });

  it('enables SupportsDirectPlay on fetch PlaybackInfo responses', async () => {
    const { fakeWindow } = loadStreamHub();
    const res = await fakeWindow.fetch('https://tv.ciepiela.org/Items/81a98f3a/PlaybackInfo?UserId=abc', {
      method: 'POST',
    });

    assert.equal(res.status, 200);
    const data = await res.json();
    assert.equal(data.MediaSources[0].SupportsDirectPlay, true);
  });

  it('does not touch non-HLS, local, already-playable, or non-PlaybackInfo responses', async () => {
    const { FakeXHR, fakeWindow } = loadStreamHub({
      fetchHandler: async () =>
        new Response(JSON.stringify({ MediaSources: [remoteHlsSource({ Container: 'mp4' })] }), { status: 200 }),
    });

    const untouchedCases = [
      remoteHlsSource({ Container: 'mp4' }),
      remoteHlsSource({ Protocol: 'File', IsRemote: false, Path: '/media/video.m3u8' }),
      remoteHlsSource({ Path: 'rtsp://example.org/live.m3u8' }),
      remoteHlsSource({ SupportsTranscoding: true }),
      remoteHlsSource({ SupportsDirectStream: true }),
    ];

    for (const source of untouchedCases) {
      const raw = JSON.stringify({ MediaSources: [source] });
      const xhr = new FakeXHR(raw);
      xhr.open('POST', '/Items/81a98f3a/PlaybackInfo');
      assert.equal(xhr.responseText, raw);
    }

    // Non-PlaybackInfo endpoint and GET request stay untouched.
    const rawHls = JSON.stringify({ MediaSources: [remoteHlsSource()] });
    const other = new FakeXHR(rawHls);
    other.open('POST', '/Sessions/Playing');
    assert.equal(other.responseText, rawHls);

    const getReq = new FakeXHR(rawHls);
    getReq.open('GET', '/Items/81a98f3a/PlaybackInfo');
    assert.equal(getReq.responseText, rawHls);

    // Non-HLS fetch stays untouched.
    const res = await fakeWindow.fetch('/Items/81a98f3a/PlaybackInfo', { method: 'POST' });
    const data = await res.json();
    assert.equal(data.MediaSources[0].SupportsDirectPlay, false);
  });

  it('passes malformed JSON responses through without throwing', () => {
    const { FakeXHR } = loadStreamHub();
    const broken = '{"MediaSources": [not-json';
    const xhr = new FakeXHR(broken);
    xhr.open('POST', '/Items/81a98f3a/PlaybackInfo');
    assert.equal(xhr.responseText, broken);
  });

  it('activates for native-HLS browsers without MediaSource (Safari/iOS)', () => {
    const { FakeXHR } = loadStreamHub({ hasMediaSource: false, canPlayHls: 'maybe' });
    const xhr = new FakeXHR(JSON.stringify({ MediaSources: [remoteHlsSource()] }));
    xhr.open('POST', '/Items/81a98f3a/PlaybackInfo');
    assert.equal(JSON.parse(xhr.responseText).MediaSources[0].SupportsDirectPlay, true);
  });

  it('stays inactive when browser supports neither MediaSource nor native HLS', () => {
    const { FakeXHR } = loadStreamHub({ hasMediaSource: false, canPlayHls: '' });
    const raw = JSON.stringify({ MediaSources: [remoteHlsSource()] });
    const xhr = new FakeXHR(raw);
    xhr.open('POST', '/Items/81a98f3a/PlaybackInfo');
    assert.equal(xhr.responseText, raw);
  });
});
