// SPDX-License-Identifier: GPL-3.0-or-later
/*
 * Unit tests for streamhub.js: HLS direct-play hook, locale parity, catalog handoff,
 * TV chooser dialog, and return-to-Jellyfin "Did you watch?" prompts.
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

// Minimal DOM node supporting the subset of DOM APIs streamhub.js uses.
class FakeElement {
  constructor(tag) {
    this.tagName = tag.toUpperCase();
    this.id = '';
    this.className = '';
    this.textContent = '';
    this.type = '';
    this.disabled = false;
    this.attrs = new Map();
    this.children = [];
    this.listeners = new Map();
    this.parentNode = null;
  }

  setAttribute(k, v) {
    this.attrs.set(k, String(v));
    if (k === 'id') this.id = String(v);
    if (k === 'class') this.className = String(v);
  }

  getAttribute(k) {
    if (k === 'id') return this.id || null;
    if (k === 'class') return this.className || null;
    return this.attrs.has(k) ? this.attrs.get(k) : null;
  }

  appendChild(child) {
    child.parentNode = this;
    this.children.push(child);
    return child;
  }

  append(...nodes) {
    for (const node of nodes) {
      if (typeof node === 'string') {
        this.textContent += node;
      } else {
        this.appendChild(node);
      }
    }
  }

  replaceChildren(...nodes) {
    this.children = [];
    this.textContent = '';
    this.append(...nodes);
  }

  after(node) {
    if (!this.parentNode) return;
    const idx = this.parentNode.children.indexOf(this);
    node.parentNode = this.parentNode;
    this.parentNode.children.splice(idx + 1, 0, node);
  }

  remove() {
    if (!this.parentNode) return;
    const idx = this.parentNode.children.indexOf(this);
    if (idx >= 0) this.parentNode.children.splice(idx, 1);
    this.parentNode = null;
  }

  get lastChild() {
    return this.children[this.children.length - 1] || null;
  }

  focus() {}

  addEventListener(type, fn) {
    if (!this.listeners.has(type)) this.listeners.set(type, []);
    this.listeners.get(type).push(fn);
  }

  click() {
    for (const fn of this.listeners.get('click') || []) fn({ target: this });
  }

  matches(selector) {
    return selector.split(',').some((part) => {
      const s = part.trim();
      if (s === '.card[data-id]') {
        return this.className.split(/\s+/).includes('card') && this.getAttribute('data-id') !== null;
      }
      if (s === '[data-id][data-type]') {
        return this.getAttribute('data-id') !== null && this.getAttribute('data-type') !== null;
      }
      if (s.startsWith('.')) return this.className.split(/\s+/).includes(s.slice(1));
      if (s.startsWith('#')) return this.id === s.slice(1);
      const attrMatch = s.match(/^\[([^=\]]+)(?:="([^"]*)")?\]$/);
      if (attrMatch) {
        const val = this.getAttribute(attrMatch[1]);
        return attrMatch[2] === undefined ? val !== null : val === attrMatch[2];
      }
      return false;
    });
  }

  closest(selector) {
    let cur = this;
    while (cur) {
      if (cur.matches(selector)) return cur;
      cur = cur.parentNode;
    }
    return null;
  }

  querySelectorAll(selector) {
    const out = [];
    const walk = (node) => {
      for (const child of node.children) {
        if (child.matches(selector)) out.push(child);
        walk(child);
      }
    };
    walk(this);
    return out;
  }

  querySelector(selector) {
    return this.querySelectorAll(selector)[0] || null;
  }
}

function loadStreamHub({
  hasMediaSource = true,
  canPlayHls = '',
  lang = 'en',
  hash = '',
  readyState = 'loading',
  session = null,
  initialStorage = {},
  fetchHandler,
} = {}) {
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

  const storage = new Map(Object.entries(initialStorage));
  const localStorage = {
    getItem: (k) => (storage.has(k) ? storage.get(k) : null),
    setItem: (k, v) => storage.set(k, String(v)),
    removeItem: (k) => storage.delete(k),
  };

  const head = new FakeElement('head');
  const body = new FakeElement('body');
  const winListeners = new Map();
  const docListeners = new Map();
  const opened = [];

  const fakeFetch =
    fetchHandler ||
    (async () =>
      new Response(JSON.stringify({ MediaSources: [remoteHlsSource()] }), {
        status: 200,
        headers: { 'content-type': 'application/json' },
      }));

  const fakeWindow = {
    location: { pathname: '/web/index.html', hash },
    MediaSource: hasMediaSource ? function MediaSource() {} : undefined,
    XMLHttpRequest: FakeXHR,
    fetch: fakeFetch,
    localStorage,
    ApiClient: session
      ? { accessToken: () => session.token, getCurrentUserId: () => session.userId }
      : undefined,
    open: (url) => opened.push(url),
    addEventListener: (type, fn) => {
      if (!winListeners.has(type)) winListeners.set(type, []);
      winListeners.get(type).push(fn);
    },
    setTimeout: () => 0,
    clearTimeout: () => {},
  };

  const fakeDocument = {
    documentElement: { lang },
    head,
    body,
    readyState,
    visibilityState: 'visible',
    addEventListener: (type, fn) => {
      if (!docListeners.has(type)) docListeners.set(type, []);
      docListeners.get(type).push(fn);
    },
    createElement: (tag) => {
      const el = new FakeElement(tag);
      if (tag === 'video') el.canPlayType = () => canPlayHls;
      return el;
    },
    getElementById: (id) => body.querySelector(`#${id}`),
    querySelector: (sel) => body.querySelector(sel),
    querySelectorAll: (sel) => body.querySelectorAll(sel),
  };

  const ctx = vm.createContext({
    window: fakeWindow,
    document: fakeDocument,
    navigator: { language: lang },
    MutationObserver: class {
      observe() {}
    },
    fetch: (...args) => fakeWindow.fetch(...args),
    Response,
    URL,
    URLSearchParams,
    Date,
  });

  vm.runInContext(SCRIPT, ctx);
  return { fakeWindow, fakeDocument, FakeXHR, storage, opened, winListeners, docListeners, body };
}

const flush = () => new Promise((resolve) => setTimeout(resolve, 20));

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

    const rawHls = JSON.stringify({ MediaSources: [remoteHlsSource()] });
    const other = new FakeXHR(rawHls);
    other.open('POST', '/Sessions/Playing');
    assert.equal(other.responseText, rawHls);

    const getReq = new FakeXHR(rawHls);
    getReq.open('GET', '/Items/81a98f3a/PlaybackInfo');
    assert.equal(getReq.responseText, rawHls);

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

describe('streamhub.js translations', () => {
  it('defines matching keys and placeholders across en, de, and pl', () => {
    const match = SCRIPT.match(/const TEXT = (\{[\s\S]*?\n {2}\});/);
    assert.ok(match, 'TEXT table found in streamhub.js');
    const text = vm.runInNewContext(`(${match[1]})`);
    const enKeys = Object.keys(text.en).sort();
    for (const locale of ['de', 'pl']) {
      assert.deepEqual(Object.keys(text[locale]).sort(), enKeys, `${locale} key parity`);
      for (const key of enKeys) {
        assert.ok(text[locale][key].trim().length > 0, `${locale}.${key} non-empty`);
        const enVars = [...text.en[key].matchAll(/\{(\w+)\}/g)].map((m) => m[1]).sort();
        const locVars = [...text[locale][key].matchAll(/\{(\w+)\}/g)].map((m) => m[1]).sort();
        assert.deepEqual(locVars, enVars, `${locale}.${key} placeholders`);
      }
    }
  });
});

describe('streamhub.js catalog handoff and watched prompt', () => {
  it('opens provider URL with id or search fallback, remembers handoff, and blocks ended items', async () => {
    const itemsById = {
      'm-1': {
        Id: 'm-1',
        Type: 'Movie',
        Name: 'A Film',
        ProviderIds: { StreamHub: 'arte', StreamHubId: '094414-013-A' },
        Tags: [],
      },
      's-1': {
        Id: 's-1',
        Type: 'Series',
        Name: 'A Show',
        ProviderIds: { StreamHub: 'arte' },
        Tags: [],
      },
      'e-1': {
        Id: 'e-1',
        Type: 'Movie',
        Name: 'Gone Film',
        ProviderIds: { StreamHub: 'arte', StreamHubId: '999' },
        Tags: ['streamhub:ended'],
      },
    };

    const env = loadStreamHub({
      readyState: 'complete',
      session: { token: 'tok', userId: 'u-1' },
      fetchHandler: async (url) => {
        if (url.includes('/StreamHub/Settings')) {
          return new Response(
            JSON.stringify({
              Providers: {
                arte: {
                  Name: 'ARTE',
                  MovieUrl: 'https://www.arte.tv/en/videos/{id}/',
                  SeriesUrl: 'https://www.arte.tv/en/videos/{id}/',
                  SearchUrl: 'https://www.arte.tv/en/search/?q={title}',
                  Mediathek: false,
                },
              },
              Tvs: [],
            }),
            { status: 200 },
          );
        }
        if (url.includes('/Items?')) {
          return new Response(JSON.stringify({ Items: Object.values(itemsById) }), { status: 200 });
        }
        return new Response('{}', { status: 200 });
      },
    });

    // Render cards for all three items and trigger hashchange scan.
    for (const id of Object.keys(itemsById)) {
      const card = new FakeElement('div');
      card.setAttribute('class', 'card');
      card.setAttribute('data-id', id);
      const btn = new FakeElement('button');
      btn.setAttribute('data-action', 'play');
      card.appendChild(btn);
      env.body.appendChild(card);
    }
    for (const fn of env.winListeners.get('hashchange') || []) fn();
    await flush();

    const clickCard = (id) => {
      const btn = env.body.querySelectorAll('.card[data-id]').find((c) => c.getAttribute('data-id') === id).children[0];
      let prevented = false;
      for (const fn of env.winListeners.get('click') || []) {
        fn({
          target: btn,
          preventDefault: () => {
            prevented = true;
          },
          stopImmediatePropagation: () => {},
        });
      }
      return prevented;
    };

    // Movie with StreamHubId -> direct MovieUrl + pending handoff stored
    assert.equal(clickCard('m-1'), true);
    assert.equal(env.opened[0], 'https://www.arte.tv/en/videos/094414-013-A/');
    const pending = JSON.parse(env.storage.get('streamhub-handoff'));
    assert.equal(pending.id, 'm-1');

    // Series without StreamHubId -> SearchUrl fallback
    assert.equal(clickCard('s-1'), true);
    assert.equal(env.opened[1], 'https://www.arte.tv/en/search/?q=A%20Show');

    // Ended item -> shows toast, does not open window
    assert.equal(clickCard('e-1'), true);
    assert.equal(env.opened.length, 2);
    const toasts = env.body.querySelectorAll('.streamhub-toast').map((el) => el.textContent);
    assert.ok(toasts.some((t) => t.includes('No longer on ARTE')));
  });

  it('asks whether a movie was watched after RETURN_MIN_MS and marks it played on confirmation', async () => {
    const calls = [];
    const env = loadStreamHub({
      readyState: 'complete',
      session: { token: 'tok', userId: 'u-1' },
      initialStorage: {
        'streamhub-handoff': JSON.stringify({
          id: 'm-42',
          type: 'Movie',
          name: 'Test Movie',
          seriesId: '',
          at: Date.now() - 60_000,
        }),
      },
      fetchHandler: async (url, init) => {
        calls.push({ url, method: (init && init.method) || 'GET' });
        return new Response('{}', { status: 200 });
      },
    });

    for (const fn of env.docListeners.get('visibilitychange') || []) fn();
    await flush();

    const dlg = env.body.querySelector('#streamhub-dialog');
    assert.ok(dlg, 'watched dialog shown');
    assert.ok(dlg.children[0].textContent.includes('Test Movie'));

    // Click "Watched" (the second button in the row)
    const watchedBtn = dlg.children[1].children[1];
    watchedBtn.click();
    await flush();

    assert.equal(env.storage.has('streamhub-handoff'), false);
    assert.ok(calls.some((c) => c.method === 'POST' && c.url.includes('/UserPlayedItems/m-42?userId=u-1')));
  });

  it('ignores too-recent handoffs and discards expired ones', async () => {
    // 1. Younger than 20s -> kept in storage, no dialog
    const recent = loadStreamHub({
      readyState: 'complete',
      session: { token: 'tok', userId: 'u-1' },
      initialStorage: {
        'streamhub-handoff': JSON.stringify({
          id: 'm-1',
          type: 'Movie',
          name: 'Too Soon',
          seriesId: '',
          at: Date.now() - 5_000,
        }),
      },
    });
    for (const fn of recent.docListeners.get('visibilitychange') || []) fn();
    await flush();
    assert.equal(recent.body.querySelector('#streamhub-dialog'), null);
    assert.equal(recent.storage.has('streamhub-handoff'), true);

    // 2. Older than 24h -> cleared from storage, no dialog
    const stale = loadStreamHub({
      readyState: 'complete',
      session: { token: 'tok', userId: 'u-1' },
      initialStorage: {
        'streamhub-handoff': JSON.stringify({
          id: 'm-1',
          type: 'Movie',
          name: 'Too Old',
          seriesId: '',
          at: Date.now() - 25 * 3600 * 1000,
        }),
      },
    });
    for (const fn of stale.docListeners.get('visibilitychange') || []) fn();
    await flush();
    assert.equal(stale.body.querySelector('#streamhub-dialog'), null);
    assert.equal(stale.storage.has('streamhub-handoff'), false);
  });
});
