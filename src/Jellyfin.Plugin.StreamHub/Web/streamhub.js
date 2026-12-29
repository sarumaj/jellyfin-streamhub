// SPDX-License-Identifier: GPL-3.0-or-later
/*
 * StreamHub's additions to Jellyfin's web client, which the plugin adds to its page (the phone
 * apps show the same web client):
 *
 * - The handoff: "play" on a catalog title (a placeholder the plugin's catalog sync made) opens
 *   the title in the provider's app or site instead. With TVs (tv-bridge), it first asks where:
 *   on a TV, the provider's app opens there; a TV that does not answer offers the device.
 * - On returning, the question whether it was watched; "Watched" marks it in Jellyfin.
 * - A Mediathek title (ARD, ZDF), where enabled: "Save" lists its videos there, and a chosen one
 *   is fetched into the library.
 * - A feed's video or a share link's program, where enabled: "Save to the library" downloads it
 *   into a library of saved videos, where it stays when the feed drops it or the link expires.
 * - HLS direct play: Jellyfin's StreamBuilder unconditionally marks manifest containers (hls)
 *   ineligible for direct play, so remote .m3u8 .strm streams return SupportsDirectPlay=false
 *   and fail with an undefined URL when server transcoding and remuxing are disabled; marking
 *   such PlaybackInfo responses SupportsDirectPlay=true lets htmlVideoPlayer play them directly
 *   via hls.js or native HLS.
 *
 * The providers, their links and the TVs come from /StreamHub/Settings. Only Jellyfin's API and
 * the plugin's endpoints are called, with the page's session.
 */
(() => {
  'use strict';

  const PENDING = 'streamhub-handoff';
  // A handoff older than this is not asked about any more.
  const PENDING_MAX_MS = 24 * 3600 * 1000;
  // Back sooner than this: probably the app did not open; nothing to ask.
  const RETURN_MIN_MS = 20 * 1000;
  // The tag catalog sync gives a title no provider offers any more.
  const ENDED = 'streamhub:ended';
  const PLAY = '[data-action="resume"],[data-action="play"],.btnPlay,.btnResume';

  const TEXT = {
    en: {
      opening: 'Opening in {provider}',
      ended: 'No longer on {provider}',
      watched: 'Did you watch {title}?',
      yes: 'Watched',
      no: 'Not yet',
      marked: 'Marked as watched',
      source: 'Availability: JustWatch via TMDB',
      where: 'Where do you want to watch {title}?',
      here: 'On this device',
      cancel: 'Cancel',
      onTv: 'Opening {provider} on {tv}',
      onTvSearch: '{provider} is open on {tv}: search for {title} there',
      tvFailed: '{tv} did not answer. Open it on this device and cast it to the TV?',
      openHere: 'Open here',
      save: 'Save from the Mediathek',
      searching: 'Looking in the Mediathek…',
      nothing: 'The Mediathek has no video of it right now.',
      choose: 'Which one should be saved into the library?',
      saved: 'Saved: in the library within the hour',
      close: 'Close',
      saveFeed: 'Save to the library',
      feedQueued: 'Being saved into the library',
      feedSaved: 'Saved in the library',
    },
    de: {
      opening: 'Wird in {provider} geöffnet',
      ended: 'Nicht mehr bei {provider}',
      watched: 'Hast du {title} gesehen?',
      yes: 'Gesehen',
      no: 'Noch nicht',
      marked: 'Als gesehen markiert',
      source: 'Verfügbarkeit: JustWatch über TMDB',
      where: 'Wo möchtest du {title} sehen?',
      here: 'Auf diesem Gerät',
      cancel: 'Abbrechen',
      onTv: '{provider} wird auf {tv} geöffnet',
      onTvSearch: '{provider} ist auf {tv} offen: such dort nach {title}',
      tvFailed: '{tv} antwortet nicht. Auf diesem Gerät öffnen und zum Fernseher streamen?',
      openHere: 'Hier öffnen',
      save: 'Aus der Mediathek speichern',
      searching: 'Suche in der Mediathek…',
      nothing: 'Die Mediathek hat gerade kein Video davon.',
      choose: 'Welches soll in die Bibliothek?',
      saved: 'Gespeichert: innerhalb einer Stunde in der Bibliothek',
      close: 'Schließen',
      saveFeed: 'In die Bibliothek speichern',
      feedQueued: 'Wird in die Bibliothek gespeichert',
      feedSaved: 'In der Bibliothek gespeichert',
    },
    pl: {
      opening: 'Otwieranie w {provider}',
      ended: 'Już niedostępne w {provider}',
      watched: 'Czy obejrzałeś(-aś) {title}?',
      yes: 'Obejrzane',
      no: 'Jeszcze nie',
      marked: 'Oznaczono jako obejrzane',
      source: 'Dostępność: JustWatch przez TMDB',
      where: 'Gdzie chcesz obejrzeć {title}?',
      here: 'Na tym urządzeniu',
      cancel: 'Anuluj',
      onTv: 'Otwieranie {provider} na {tv}',
      onTvSearch: '{provider} jest otwarty na {tv}: wyszukaj tam {title}',
      tvFailed: '{tv} nie odpowiada. Otworzyć na tym urządzeniu i przesłać na telewizor?',
      openHere: 'Otwórz tutaj',
      save: 'Zapisz z Mediathek',
      searching: 'Szukanie w Mediathek…',
      nothing: 'Mediathek nie ma teraz tego wideo.',
      choose: 'Które zapisać w bibliotece?',
      saved: 'Zapisano: w bibliotece w ciągu godziny',
      close: 'Zamknij',
      saveFeed: 'Zapisz w bibliotece',
      feedQueued: 'Zapisywanie w bibliotece',
      feedSaved: 'Zapisano w bibliotece',
    },
  };
  const lang = (document.documentElement.lang || navigator.language || 'en').slice(0, 2);
  // Quotation marks as the language writes them.
  const quote = (text) => (lang === 'de' ? `„${text}“` : lang === 'pl' ? `„${text}”` : `“${text}”`);
  const t = (key, values = {}) =>
    (TEXT[lang] || TEXT.en)[key].replace(/\{(\w+)\}/g, (_, name) => values[name] ?? '');

  let settings = { Providers: {}, Tvs: [] };
  const placeholders = new Map();
  const checked = new Set();
  // A detail page's item: its feed saving state (null: no feed video), asked once per item.
  const feedStates = new Map();

  const store = (area, key, value) => {
    try {
      if (value === undefined) return window[area].getItem(key);
      if (value === null) window[area].removeItem(key);
      else window[area].setItem(key, value);
    } catch (_) {
      return null;
    }
    return null;
  };

  // The server's address as the page reaches it (a base URL included): the page is …/web/.
  const base = () => window.location.pathname.replace(/web\/.*$/, '');

  // --- The page's session ---------------------------------------------------------------

  function savedServers() {
    try {
      return JSON.parse(store('localStorage', 'jellyfin_credentials') || '{}').Servers || [];
    } catch (_) {
      return [];
    }
  }

  function session() {
    const client = window.ApiClient;
    if (client && typeof client.accessToken === 'function' && client.accessToken()) {
      return { token: client.accessToken(), userId: client.getCurrentUserId() };
    }
    const server = savedServers().find((s) => s.AccessToken && s.UserId);
    return server ? { token: server.AccessToken, userId: server.UserId } : null;
  }

  async function api(path, options = {}) {
    const current = session();
    if (!current) throw new Error('not signed in');
    const response = await fetch(`${base()}${path.replace(/^\//, '')}`, {
      ...options,
      headers: {
        Authorization: `MediaBrowser Client="Jellyfin Web", Token="${current.token}"`,
        ...(options.headers || {}),
      },
    });
    if (!response.ok) throw new Error(`${path}: HTTP ${response.status}`);
    return response.status === 204 ? null : response.json();
  }

  // --- The handoff --------------------------------------------------------------------------

  const providerOf = (item) => settings.Providers[(item.ProviderIds || {}).StreamHub];

  function linkOf(item, provider) {
    const id = (item.ProviderIds || {}).StreamHubId;
    const url = item.Type === 'Movie' ? provider.MovieUrl : provider.SeriesUrl;
    if (id && url) return url.replace('{id}', encodeURIComponent(id));
    const title = item.SeriesName || item.Name || '';
    return provider.SearchUrl.replace('{title}', encodeURIComponent(title));
  }

  function openUrl(url) {
    if (window.NativeShell && typeof window.NativeShell.openUrl === 'function') {
      window.NativeShell.openUrl(url, '_blank');
    } else {
      window.open(url, '_blank', 'noopener');
    }
  }

  function handoff(item) {
    const provider = providerOf(item);
    if (!provider) return;
    if ((item.Tags || []).includes(ENDED)) {
      toast(t('ended', { provider: provider.Name }));
      return;
    }
    remember(item);
    toast(`${t('opening', { provider: provider.Name })} · ${t('source')}`);
    openUrl(linkOf(item, provider));
  }

  // For the question on returning (askWatched).
  function remember(item) {
    const pending = {
      id: item.Id,
      type: item.Type,
      name: item.Name,
      seriesId: item.SeriesId || (item.Type === 'Series' ? item.Id : ''),
      at: Date.now(),
    };
    store('localStorage', PENDING, JSON.stringify(pending));
  }

  async function bridge(path, body) {
    const current = session();
    if (!current) throw new Error('not signed in');
    return fetch(`${base()}StreamHub/${path}`, {
      method: 'POST',
      credentials: 'same-origin',
      headers: {
        Authorization: `MediaBrowser Client="Jellyfin Web", Token="${current.token}"`,
        'Content-Type': 'application/json',
      },
      body: JSON.stringify(body),
    });
  }

  // With TVs: where to watch. The device stays the fallback.
  function choose(item) {
    const provider = providerOf(item);
    const tvs = settings.Tvs || [];
    if (!tvs.length || (item.Tags || []).includes(ENDED)) {
      handoff(item);
      return;
    }
    const title = quote(item.SeriesName || item.Name || '');
    dialog(t('where', { title }), [
      [t('here'), () => handoff(item)],
      ...tvs.map((tv) => [tv.Label, () => playOnTv(item, provider, tv)]),
    ]);
  }

  async function playOnTv(item, provider, tv) {
    const title = quote(item.SeriesName || item.Name || '');
    toast(t('onTv', { provider: provider.Name, tv: tv.Label }));
    let response = null;
    try {
      response = await bridge('Tv/Play', { tv: tv.Name, item: item.Id });
    } catch (_) {
      response = null;
    }
    if (response && response.ok) {
      const result = await response.json();
      if ((result.Mode || result.mode) === 'app') toast(t('onTvSearch', { provider: provider.Name, tv: tv.Label, title }));
      remember(item);
      return;
    }
    // Asked again, as a click: a browser opens a new window only from one.
    dialog(t('tvFailed', { tv: tv.Label }), [
      [t('cancel'), () => {}],
      [t('openHere'), () => handoff(item)],
    ]);
  }

  // --- The Mediathek: save a video into the family's libraries ---------------------------------

  async function saveFromMediathek(item) {
    toast(t('searching'));
    let results = [];
    try {
      const response = await bridge('Mediathek/Search', { item: item.Id });
      if (response.ok) results = (await response.json()).results || [];
    } catch (_) {
      results = [];
    }
    if (!results.length) {
      dialog(t('nothing'), [[t('close'), () => {}]]);
      return;
    }
    const date = (seconds) => new Date(seconds * 1000).toLocaleDateString(lang);
    const choices = results.map((result) => [
      `${result.title} · ${date(result.aired)} · ${result.minutes} min`,
      async () => {
        const response = await bridge('Mediathek/Save', { item: item.Id, id: result.id });
        toast(response.ok ? t('saved') : `HTTP ${response.status}`);
      },
    ]);
    dialog(t('choose'), [...choices, [t('close'), () => {}]], true);
  }

  // Which of the ids on the page are placeholders: asked in batches as cards appear.
  // The settings, once the page has a session (fetched again after a sign-in).
  let loaded = false;
  async function loadSettings() {
    if (loaded || !session()) return loaded;
    try {
      settings = await api('/StreamHub/Settings');
      loaded = true;
    } catch (_) {
      /* not yet: the next scan tries again */
    }
    return loaded;
  }

  async function check(ids) {
    if (!(await loadSettings())) return;
    const todo = [...new Set(ids)].filter((id) => id && !checked.has(id));
    if (!todo.length || !session()) return;
    todo.forEach((id) => checked.add(id));
    for (let i = 0; i < todo.length; i += 100) {
      const batch = todo.slice(i, i + 100);
      try {
        const query = new URLSearchParams({
          Ids: batch.join(','),
          Fields: 'ProviderIds,Tags',
          EnableImages: 'false',
          userId: session().userId,
        });
        const data = await api(`/Items?${query}`);
        for (const item of data.Items || []) {
          if (providerOf(item)) placeholders.set(item.Id, item);
        }
      } catch (_) {
        batch.forEach((id) => checked.delete(id));
      }
    }
    labelDetails();
    labelFeed();
  }

  const detailId = () => new URLSearchParams(window.location.hash.split('?')[1] || '').get('id');

  // --- A feed's video: save it into the library ---------------------------------------------------

  async function feedState(id) {
    if (!settings.FeedSaving || !id || placeholders.has(id)) return null;
    if (!feedStates.has(id)) {
      feedStates.set(id, null);
      try {
        const response = await bridge('Feeds/State', { item: id });
        feedStates.set(id, response.ok ? await response.json() : null);
      } catch (_) {
        feedStates.delete(id);
      }
    }
    return feedStates.get(id);
  }

  async function labelFeed() {
    const id = detailId();
    const state = await feedState(id);
    const buttons = document.querySelector('.detailPagePrimaryContainer .mainDetailButtons, .mainDetailButtons');
    if (!state || id !== detailId() || !buttons) return;
    let label = buttons.parentNode.querySelector('.streamhub-feed');
    if (!label) {
      label = document.createElement('div');
      label.className = 'streamhub-source streamhub-feed';
      buttons.after(label);
    }
    label.replaceChildren();
    if (state.Saved || state.Queued) {
      label.textContent = t(state.Saved ? 'feedSaved' : 'feedQueued');
      return;
    }
    const save = document.createElement('button');
    save.type = 'button';
    save.className = 'streamhub-save';
    save.textContent = t('saveFeed');
    save.addEventListener('click', async () => {
      save.disabled = true;
      try {
        const response = await bridge('Feeds/Save', { item: id });
        if (!response.ok) throw new Error(`HTTP ${response.status}`);
        feedStates.set(id, { Saved: response.status === 200, Queued: response.status === 202 });
        toast(t(response.status === 200 ? 'feedSaved' : 'saved'));
      } catch (error) {
        save.disabled = false;
        toast(String(error.message || error));
      }
      labelFeed();
    });
    label.append(save);
  }

  function scan() {
    const ids = [...document.querySelectorAll('.card[data-id], [data-id][data-type]')].map(
      (el) => el.getAttribute('data-id'),
    );
    const details = window.location.hash.includes('details');
    if (details) ids.push(detailId());
    check(ids);
    if (details) labelFeed();
  }

  // Under a placeholder's play button: where it streams, and the data's source.
  function labelDetails() {
    const item = placeholders.get(detailId());
    const buttons = document.querySelector('.detailPagePrimaryContainer .mainDetailButtons, .mainDetailButtons');
    if (!item || !buttons || buttons.parentNode.querySelector('.streamhub-source')) return;
    const provider = providerOf(item);
    const label = document.createElement('div');
    label.className = 'streamhub-source';
    const status = (item.Tags || []).includes(ENDED) ? t('ended', { provider: provider.Name }) : provider.Name;
    label.textContent = `${status} · ${t('source')}`;
    if (provider.Mediathek) {
      const save = document.createElement('button');
      save.type = 'button';
      save.className = 'streamhub-save';
      save.textContent = t('save');
      save.addEventListener('click', () => saveFromMediathek(item));
      label.append(' ', save);
    }
    buttons.after(label);
  }

  function onClick(event) {
    const button = event.target.closest && event.target.closest(PLAY);
    if (!button) return;
    const card = button.closest('[data-id]');
    const id = card ? card.getAttribute('data-id') : detailId();
    const item = placeholders.get(id);
    if (!item) return;
    event.preventDefault();
    event.stopImmediatePropagation();
    choose(item);
  }

  // --- Back from the provider: was it watched? -------------------------------------------------

  async function askWatched() {
    let pending;
    try {
      pending = JSON.parse(store('localStorage', PENDING) || 'null');
    } catch (_) {
      pending = null;
    }
    if (!pending || !session() || document.getElementById('streamhub-dialog')) return;
    const age = Date.now() - pending.at;
    if (age > PENDING_MAX_MS) {
      store('localStorage', PENDING, null);
      return;
    }
    if (age < RETURN_MIN_MS) return;
    let target = { id: pending.id, title: pending.name };
    if (pending.type === 'Series' || pending.type === 'Season') {
      // A series: the next episode not yet watched.
      try {
        const query = new URLSearchParams({ seriesId: pending.seriesId, userId: session().userId, limit: '1' });
        const next = ((await api(`/Shows/NextUp?${query}`)).Items || [])[0];
        if (!next) {
          store('localStorage', PENDING, null);
          return;
        }
        const code = `S${String(next.ParentIndexNumber).padStart(2, '0')}E${String(next.IndexNumber).padStart(2, '0')}`;
        target = { id: next.Id, title: `${next.SeriesName} ${code} ${quote(next.Name)}` };
      } catch (_) {
        return;
      }
    }
    dialog(t('watched', { title: target.title }), [
      [t('no'), () => store('localStorage', PENDING, null)],
      [
        t('yes'),
        async () => {
          store('localStorage', PENDING, null);
          try {
            await api(`/UserPlayedItems/${target.id}?userId=${session().userId}`, { method: 'POST' });
            toast(t('marked'));
          } catch (_) {
            /* the question comes back with the next handoff */
          }
        },
      ],
    ]);
  }

  // --- Small UI ---------------------------------------------------------------------------------

  function style() {
    const css = document.createElement('style');
    css.textContent = `
      .streamhub-toast, .streamhub-dialog { position: fixed; left: 50%; transform: translateX(-50%);
        z-index: 100000; background: #202020; color: #fff; border-radius: 8px;
        box-shadow: 0 4px 24px rgba(0,0,0,.5); font: inherit; max-width: min(92vw, 28em); }
      .streamhub-toast { bottom: calc(env(safe-area-inset-bottom, 0px) + 5em); padding: .8em 1.2em; }
      .streamhub-dialog { top: 30%; padding: 1.2em 1.4em; }
      .streamhub-dialog p { margin: 0 0 1em; font-size: 1.1em; }
      .streamhub-dialog div { display: flex; gap: .6em; justify-content: flex-end; flex-wrap: wrap; }
      .streamhub-dialog button { font: inherit; padding: .5em 1.1em; border-radius: 4px; border: 0;
        background: #333; color: #fff; cursor: pointer; }
      .streamhub-dialog button:last-child { background: #00a4dc; }
      .streamhub-source { opacity: .75; font-size: .9em; margin: .4em 0 0; }
      .streamhub-save { font: inherit; margin-left: .4em; padding: .2em .8em; border-radius: 4px;
        border: 1px solid currentColor; background: transparent; color: inherit; cursor: pointer; }
      .streamhub-list div { flex-direction: column; align-items: stretch; max-height: 50vh;
        overflow-y: auto; }
      .streamhub-list button { text-align: left; }
      .streamhub-list button:last-child { text-align: center; }`;
    document.head.appendChild(css);
  }

  function toast(text) {
    const el = document.createElement('div');
    el.className = 'streamhub-toast';
    el.setAttribute('role', 'status');
    el.textContent = text;
    document.body.appendChild(el);
    window.setTimeout(() => el.remove(), 4000);
  }

  function dialog(text, actions, list = false) {
    const el = document.createElement('div');
    el.id = 'streamhub-dialog';
    el.className = list ? 'streamhub-dialog streamhub-list' : 'streamhub-dialog';
    el.setAttribute('role', 'dialog');
    const p = document.createElement('p');
    p.textContent = text;
    const row = document.createElement('div');
    for (const [label, action] of actions) {
      const button = document.createElement('button');
      button.type = 'button';
      button.textContent = label;
      button.addEventListener('click', () => {
        if (!list || button === row.lastChild) el.remove();
        else {
          button.disabled = true;
          button.textContent = `✓ ${button.textContent}`;
        }
        action();
      });
      row.appendChild(button);
    }
    el.append(p, row);
    document.body.appendChild(el);
    row.lastChild.focus();
  }

  // --- HLS direct play --------------------------------------------------------------------------

  const PLAYBACK_INFO = /\/Items\/[^/]+\/PlaybackInfo(?:\?|$)/i;

  function canPlayHls() {
    if (typeof window.MediaSource !== 'undefined') return true;
    try {
      const video = document.createElement('video');
      return Boolean(video && video.canPlayType && video.canPlayType('application/vnd.apple.mpegurl'));
    } catch (_) {
      return false;
    }
  }

  function allowRemoteHlsDirectPlay(data) {
    const sources = data && data.MediaSources;
    if (!Array.isArray(sources)) return false;
    let changed = false;
    for (const ms of sources) {
      if (
        ms &&
        ms.Protocol === 'Http' &&
        ms.IsRemote &&
        typeof ms.Path === 'string' &&
        /^https?:\/\//i.test(ms.Path) &&
        /^(hls|m3u8)$/i.test(ms.Container || '') &&
        !ms.SupportsDirectPlay &&
        !ms.SupportsDirectStream &&
        !ms.SupportsTranscoding
      ) {
        ms.SupportsDirectPlay = true;
        changed = true;
      }
    }
    return changed;
  }

  function patchPlaybackInfoText(text) {
    if (typeof text !== 'string' || !text.includes('MediaSources')) return text;
    let data;
    try {
      data = JSON.parse(text);
    } catch (_) {
      return text;
    }
    return allowRemoteHlsDirectPlay(data) ? JSON.stringify(data) : text;
  }

  function enableHlsDirectPlay() {
    if (!canPlayHls()) return;
    if (typeof window.XMLHttpRequest === 'function') {
      const proto = window.XMLHttpRequest.prototype;
      const origOpen = proto.open;
      const origResponseText = Object.getOwnPropertyDescriptor(proto, 'responseText');
      const origResponse = Object.getOwnPropertyDescriptor(proto, 'response');
      proto.open = function open(method, url, ...rest) {
        this._streamhubPlaybackInfo =
          String(method || '').toUpperCase() === 'POST' && PLAYBACK_INFO.test(String(url || ''));
        return origOpen.call(this, method, url, ...rest);
      };
      if (origResponseText && origResponseText.get) {
        Object.defineProperty(proto, 'responseText', {
          configurable: true,
          get() {
            const raw = origResponseText.get.call(this);
            return this._streamhubPlaybackInfo ? patchPlaybackInfoText(raw) : raw;
          },
        });
      }
      if (origResponse && origResponse.get) {
        Object.defineProperty(proto, 'response', {
          configurable: true,
          get() {
            const raw = origResponse.get.call(this);
            if (!this._streamhubPlaybackInfo) return raw;
            if (typeof raw === 'string') return patchPlaybackInfoText(raw);
            if (raw && typeof raw === 'object') allowRemoteHlsDirectPlay(raw);
            return raw;
          },
        });
      }
    }
    if (typeof window.fetch === 'function') {
      const origFetch = window.fetch;
      window.fetch = async function wrappedFetch(input, init) {
        const url = typeof input === 'string' ? input : (input && input.url) || String(input || '');
        const method = ((init && init.method) || (input && input.method) || 'GET').toUpperCase();
        const res = await origFetch.call(this, input, init);
        if (method === 'POST' && PLAYBACK_INFO.test(url)) {
          try {
            const raw = await res.clone().text();
            const patched = patchPlaybackInfoText(raw);
            if (patched !== raw) {
              return new Response(patched, {
                status: res.status,
                statusText: res.statusText,
                headers: res.headers,
              });
            }
          } catch (_) {
            // Fall through with the untouched response.
          }
        }
        return res;
      };
    }
  }

  // --- Start ------------------------------------------------------------------------------------

  enableHlsDirectPlay();

  async function start() {
    style();
    window.addEventListener('click', onClick, true);
    let timer = 0;
    new MutationObserver(() => {
      window.clearTimeout(timer);
      timer = window.setTimeout(scan, 150);
    }).observe(document.body, { childList: true, subtree: true });
    window.addEventListener('hashchange', scan);
    document.addEventListener('visibilitychange', () => {
      if (document.visibilityState === 'visible') askWatched();
    });
    window.setTimeout(askWatched, 3000);
    scan();
  }

  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', start);
  else start();
})();
