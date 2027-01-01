// SPDX-License-Identifier: GPL-3.0-or-later
/*
 * Unit tests for streamhub.js: HLS direct-play hook, locale parity, catalog handoff,
 * TV chooser dialog (the TV chosen last first), return-to-Jellyfin "Did you watch?" prompts, and
 * the questions the plugin keeps for a watched TV (asked on the open page and on returning).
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
  // setTimeout's callbacks, run by the tests themselves (none runs on its own).
  const timers = [];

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
    setTimeout: (fn, ms) => timers.push({ fn, ms }),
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
  return { fakeWindow, fakeDocument, FakeXHR, storage, opened, winListeners, docListeners, body, timers };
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

describe('streamhub.js TVs: the TV chosen last, and the questions of a watched TV', () => {
  const FILM = {
    Id: 'm-1',
    Type: 'Movie',
    Name: 'A Film',
    ProviderIds: { StreamHub: 'netflix', StreamHubId: '80100172' },
    Tags: [],
  };
  const SETTINGS = {
    Providers: {
      netflix: {
        Name: 'Netflix',
        MovieUrl: 'https://www.netflix.com/title/{id}',
        SeriesUrl: 'https://www.netflix.com/title/{id}',
        SearchUrl: 'https://www.netflix.com/search?q={title}',
        Mediathek: false,
      },
    },
    Tvs: [
      { Name: 'living', Label: 'Living room' },
      { Name: 'box', Label: 'Apple TV' },
    ],
  };

  // A page with the film's card; pending: what GET /StreamHub/Tv/Pending answers.
  function page({ initialStorage = {}, pending = { Questions: [], Watching: false } } = {}) {
    const calls = [];
    const env = loadStreamHub({
      readyState: 'complete',
      session: { token: 'tok', userId: 'u-1' },
      initialStorage,
      fetchHandler: async (url, init) => {
        const method = (init && init.method) || 'GET';
        calls.push({ url, method, body: init && init.body });
        if (url.includes('/StreamHub/Settings')) return new Response(JSON.stringify(SETTINGS), { status: 200 });
        if (url.includes('/Items?')) return new Response(JSON.stringify({ Items: [FILM] }), { status: 200 });
        if (url.includes('/StreamHub/Tv/Play')) {
          return new Response(JSON.stringify({ Mode: 'link', Session: 's-1', Watching: true }), { status: 200 });
        }
        if (url.includes('/StreamHub/Tv/Pending')) return new Response(JSON.stringify(pending), { status: 200 });
        if (method === 'DELETE') return new Response(null, { status: 204 });
        return new Response('{}', { status: 200 });
      },
    });
    const card = new FakeElement('div');
    card.setAttribute('class', 'card');
    card.setAttribute('data-id', FILM.Id);
    const play = new FakeElement('button');
    play.setAttribute('data-action', 'play');
    card.appendChild(play);
    env.body.appendChild(card);
    for (const fn of env.winListeners.get('hashchange') || []) fn();
    const clickPlay = () => {
      for (const fn of env.winListeners.get('click') || []) {
        fn({ target: play, preventDefault: () => {}, stopImmediatePropagation: () => {} });
      }
    };
    const buttons = () => env.body.querySelector('#streamhub-dialog').children[1].children;
    return { env, calls, clickPlay, buttons };
  }

  it('offers the TV chosen last first and preselected, the others one tap away, and forgets it', async () => {
    const { env, calls, clickPlay, buttons } = page({ initialStorage: { 'streamhub-tv:u-1': 'box' } });
    await flush();
    clickPlay();
    let row = buttons();
    assert.deepEqual(
      row.map((b) => b.textContent),
      ['Apple TV', 'On this device', 'Living room', 'Stop suggesting Apple TV'],
    );
    assert.equal(row[0].className, 'streamhub-primary');
    assert.equal(row[3].className, 'streamhub-quiet');

    // Forget: asked again as before, nothing preselected but the last button.
    row[3].click();
    assert.equal(env.storage.has('streamhub-tv:u-1'), false);
    row = buttons();
    assert.deepEqual(
      row.map((b) => b.textContent),
      ['On this device', 'Living room', 'Apple TV'],
    );

    // Choosing a TV remembers it, and the plugin keeps the question (no handoff on this device).
    row[1].click();
    await flush();
    assert.equal(env.storage.get('streamhub-tv:u-1'), 'living');
    const launch = calls.find((c) => c.url.includes('/StreamHub/Tv/Play'));
    assert.deepEqual(JSON.parse(launch.body), { tv: 'living', item: 'm-1' });
    assert.equal(env.storage.has('streamhub-handoff'), false);
    assert.ok(env.timers.some((timer) => timer.ms === 15000), 'the page asks about the TV again');
  });

  it('remembers the TV per user: another user on the device is asked as before', async () => {
    const { clickPlay, buttons } = page({ initialStorage: { 'streamhub-tv:u-2': 'box' } });
    await flush();
    clickPlay();
    assert.deepEqual(
      buttons().map((b) => b.textContent),
      ['On this device', 'Living room', 'Apple TV'],
    );
  });

  it('asks on the open page once the TV says the app closed, and forgets the question when answered', async () => {
    const pending = {
      Questions: [{ Session: 's-1', Id: 'm-1', Type: 'Movie', Name: 'A Film', SeriesId: null, Ended: true, Tv: 'Apple TV' }],
      Watching: false,
    };
    const { env, calls } = page({ pending });
    await flush();
    // The watch of a TV Play started: the poll's turn.
    const poll = env.timers.filter((timer) => timer.ms === 15000);
    assert.equal(poll.length, 0, 'no poll without a TV played');
    const start = env.timers.find((timer) => timer.ms === 3000);
    await start.fn();
    await flush();
    const dlg = env.body.querySelector('#streamhub-dialog');
    assert.ok(dlg.children[0].textContent.includes('A Film'));
    dlg.children[1].children[1].click();
    await flush();
    assert.ok(calls.some((c) => c.method === 'POST' && c.url.includes('/UserPlayedItems/m-1?userId=u-1')));
    assert.ok(calls.some((c) => c.method === 'DELETE' && c.url.endsWith('/StreamHub/Tv/Sessions/s-1')));
  });

  it('asks a question without an app seen only on returning, and keeps polling while a TV is watched', async () => {
    const pending = {
      Questions: [{ Session: 's-2', Id: 'm-1', Type: 'Movie', Name: 'A Film', SeriesId: null, Ended: false, Tv: 'Apple TV' }],
      Watching: true,
    };
    const { env, calls } = page({ pending });
    await flush();
    const before = env.timers.length;
    // Back on the page (no handoff of this device): asked, and polled while the TV is watched.
    for (const fn of env.docListeners.get('visibilitychange') || []) fn();
    await flush();
    let dlg = env.body.querySelector('#streamhub-dialog');
    assert.ok(dlg, 'asked on returning');
    assert.ok(env.timers.length > before, 'polls while a TV is watched');
    // Not yet: dismissed in the plugin.
    dlg.children[1].children[0].click();
    await flush();
    assert.ok(calls.some((c) => c.method === 'DELETE' && c.url.endsWith('/StreamHub/Tv/Sessions/s-2')));
    // The poll does not ask it again on this page.
    await env.timers[env.timers.length - 1].fn();
    await flush();
    dlg = env.body.querySelector('#streamhub-dialog');
    assert.equal(dlg, null);
  });

  it('keeps the question when marking it failed, and polls on through a failed ask', async () => {
    let pendingFails = false;
    const calls = [];
    const env = loadStreamHub({
      readyState: 'complete',
      session: { token: 'tok', userId: 'u-1' },
      fetchHandler: async (url, init) => {
        const method = (init && init.method) || 'GET';
        calls.push({ url, method });
        if (url.includes('/StreamHub/Settings')) return new Response(JSON.stringify(SETTINGS), { status: 200 });
        if (url.includes('/StreamHub/Tv/Pending')) {
          if (pendingFails) return new Response('', { status: 503 });
          return new Response(
            JSON.stringify({
              Questions: [{ Session: 's-4', Id: 'm-1', Type: 'Movie', Name: 'A Film', Ended: true }],
              Watching: true,
            }),
            { status: 200 },
          );
        }
        if (url.includes('/UserPlayedItems/')) return new Response('', { status: 500 });
        return new Response('{}', { status: 200 });
      },
    });
    await flush();
    for (const fn of env.docListeners.get('visibilitychange') || []) fn();
    await flush();
    env.body.querySelector('#streamhub-dialog').children[1].children[1].click();
    await flush();
    assert.equal(calls.some((c) => c.method === 'DELETE'), false, 'not marked: not forgotten');

    pendingFails = true;
    const polls = () => env.timers.filter((timer) => timer.ms === 15000);
    const count = polls().length;
    await polls().pop().fn();
    await flush();
    assert.equal(polls().length, count + 1, 'asked again after the plugin did not answer');
  });

  it('leaves a handoff of another user on this device for them', async () => {
    const env = loadStreamHub({
      readyState: 'complete',
      session: { token: 'tok', userId: 'u-2' },
      initialStorage: {
        'streamhub-handoff': JSON.stringify({ id: 'm-1', type: 'Movie', name: 'A Film', seriesId: '', at: Date.now() - 60_000, user: 'u-1' }),
      },
      fetchHandler: async () => new Response('{}', { status: 200 }),
    });
    for (const fn of env.docListeners.get('visibilitychange') || []) fn();
    await flush();
    assert.equal(env.body.querySelector('#streamhub-dialog'), null);
    assert.equal(env.storage.has('streamhub-handoff'), true);
  });

  it('a poll leaves a question without an app seen for the return', async () => {
    const pending = {
      Questions: [{ Session: 's-3', Id: 'm-1', Type: 'Movie', Name: 'A Film', SeriesId: null, Ended: false, Tv: 'Apple TV' }],
      Watching: true,
    };
    const { env, clickPlay, buttons } = page({ pending });
    await flush();
    clickPlay();
    buttons()[2].click(); // Apple TV
    await flush();
    const poll = env.timers.filter((timer) => timer.ms === 15000).pop();
    await poll.fn();
    await flush();
    assert.equal(env.body.querySelector('#streamhub-dialog'), null, 'not asked by the poll');
    assert.ok(env.timers.filter((timer) => timer.ms === 15000).length >= 2, 'polled again: still watched');
  });
});
