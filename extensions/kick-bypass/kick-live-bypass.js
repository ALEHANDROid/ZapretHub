// ZapretHub Kick Live Bypass — open, readable, zero external proxy servers.
// Works as an optional fallback for LIVE geo-restricted Kick streams when Smart Split-PAC (Psiphon) is off.
// For geo-restricted VODs (/videos/<uuid>), use ZapretHub's built-in Smart Split-PAC (Psiphon) — it unblocks both live and VODs automatically.
(() => {
  'use strict';
  if (window.__zapretHubKickLive) return;
  window.__zapretHubKickLive = true;

  const origFetch = window.fetch;
  if (typeof origFetch !== 'function') return;

  const reLivestream = /^https:\/\/web\.kick\.com\/api\/v1\/channels\/([^/?#]+)\/livestream(?:[?#]|$)/i;
  const rePlayback = /^https:\/\/web\.kick\.com\/api\/v1\/stream\/([^/?#]+)\/playback(?:[?#]|$)/i;
  const reVodPath = /^\/?[^/?#]+\/videos\/[^/?#]+/i;
  const reSlug = /^[a-z0-9_-]{1,64}$/i;
  const reLiveVideoUrl = /^https:\/\/[a-z0-9.-]+\.live-video\.net\//i;

  const reserved = new Set([
    '', 'browse', 'categories', 'category', 'following', 'search', 'clips', 'video', 'videos',
    'drops', 'subscriptions', 'dashboard', 'settings', 'messages', 'wallet', 'help', 'about',
    'privacy', 'terms', 'login', 'signup', 'password', 'verify', 'transactions', 'user', 'og',
    'community-guidelines', 'contact', 'embed', 'popout', 'studio', 'moderator', 'creator'
  ]);

  const idToSlug = new Map();
  const blockedSlugs = new Set();
  const channelCache = new Map();

  const jsonOk = (body) => new Response(JSON.stringify(body), {
    status: 200,
    statusText: 'OK',
    headers: { 'content-type': 'application/json' }
  });

  const cleanSlug = (raw) => {
    const first = String(raw || '').replace(/^\/+/, '').split(/[/?#]/)[0].toLowerCase();
    return reSlug.test(first) && !reserved.has(first) ? first : '';
  };

  async function fetchChannelV2(slug, force) {
    const cached = channelCache.get(slug);
    if (cached && !force && Date.now() - cached.at < 30000) return cached.p;
    const p = origFetch.call(window, `https://kick.com/api/v2/channels/${encodeURIComponent(slug)}`, {
      headers: { Accept: 'application/json' }
    }).then((r) => (r.ok ? r.json() : null)).catch(() => null);
    channelCache.set(slug, { at: Date.now(), p });
    return p;
  }

  window.fetch = function (input, init) {
    const reqUrl = typeof input === 'string' ? input : String((input && input.url) || '');
    const p = origFetch.apply(this, arguments);

    const mLive = reLivestream.exec(reqUrl);
    if (mLive) {
      let slug = '';
      try { slug = cleanSlug(decodeURIComponent(mLive[1])); } catch {}
      if (!slug) return p;
      return p.then(async (resp) => {
        if (resp.status !== 451) return resp;
        blockedSlugs.add(slug);
        try {
          const j = await resp.clone().json();
          const ls = j && j.data && j.data.livestream;
          if (ls && typeof ls === 'object' && ls.id) {
            idToSlug.set(String(ls.id), slug);
            return jsonOk({ data: { livestream: ls }, message: 'Success' });
          }
        } catch {}
        return resp;
      }).catch(() => p);
    }

    const mPlay = rePlayback.exec(reqUrl);
    if (mPlay) {
      const bodyStr = init && typeof init.body === 'string' ? init.body : '';
      return p.then(async (resp) => {
        if (resp.status !== 403 && resp.status !== 451) return resp;
        let urlPath = '';
        try {
          const parsed = bodyStr ? JSON.parse(bodyStr) : null;
          urlPath = (parsed && parsed.video_session && parsed.video_session.url_path) || '';
        } catch {}
        if (reVodPath.test(location.pathname) || reVodPath.test(urlPath)) return resp;
        const slug = cleanSlug(urlPath) || cleanSlug(idToSlug.get(mPlay[1])) || cleanSlug(location.pathname);
        if (!slug) return resp;
        const ch = await fetchChannelV2(slug, true);
        const pb = ch && ch.playback_url;
        if (typeof pb === 'string' && reLiveVideoUrl.test(pb)) {
          return jsonOk({
            playback_url: { live: pb, dvr: '', thumbnail: '', video_aspect: '', vod: '', vod_session: '' }
          });
        }
        return resp;
      }).catch(() => p);
    }

    return p;
  };

  function hasQueryClient(v) {
    return !!v && typeof v === 'object' && typeof v.getQueryCache === 'function' && typeof v.setQueryData === 'function';
  }

  function findQueryClient() {
    for (const root of [document.querySelector('main'), document.body && document.body.firstElementChild, document.body]) {
      if (!root) continue;
      const key = Object.keys(root).find((k) => k.startsWith('__reactFiber$') || k.startsWith('__reactInternalInstance$'));
      if (!key) continue;
      for (let f = root[key], i = 0; f && i < 400; f = f.return, i++) {
        const props = f.memoizedProps;
        if (props && typeof props === 'object') {
          if (hasQueryClient(props.client)) return props.client;
          if (hasQueryClient(props.value)) return props.value;
          for (const k in props) {
            try { if (hasQueryClient(props[k])) return props[k]; } catch {}
          }
        }
        for (let dep = f.dependencies && f.dependencies.firstContext; dep; dep = dep.next) {
          if (hasQueryClient(dep.memoizedValue)) return dep.memoizedValue;
          if (dep.memoizedValue && hasQueryClient(dep.memoizedValue.client)) return dep.memoizedValue.client;
        }
      }
    }
    return null;
  }

  setInterval(() => {
    try {
      const slug = cleanSlug(location.pathname);
      if (!slug || reVodPath.test(location.pathname)) return;
      const hasGeoImg = !!document.querySelector('img[src*="geo-restricted"], img[src*="content-unavailable"]');
      if (hasGeoImg) blockedSlugs.add(slug);
      if (!blockedSlugs.has(slug)) return;
      const qc = findQueryClient();
      if (!qc) return;
      for (const q of qc.getQueryCache().getAll()) {
        const k = q && Array.isArray(q.queryKey) ? q.queryKey : null;
        if (!k || String(k[2] || '').toLowerCase() !== slug) continue;
        if (k[0] === 'WebLivestream' && k[1] === 'getChannelLivestream') {
          const d = q.state && q.state.data;
          if (d && d.isRestricted === true && d.livestream && d.livestream.id) {
            idToSlug.set(String(d.livestream.id), slug);
            qc.setQueryData(k, (old) => (old ? { ...old, isRestricted: false } : old));
          }
        }
        if (k[0] === 'Channel' && k[1] === 'info') {
          const d = q.state && q.state.data;
          if (d && d.livestream === null) {
            fetchChannelV2(slug, false).then((ch) => {
              if (!ch || !ch.livestream || !ch.livestream.is_live) return;
              qc.setQueryData(k, (old) => (old && old.livestream === null
                ? { ...old, livestream: ch.livestream, playback_url: ch.playback_url || old.playback_url }
                : old));
            });
          }
        }
      }
    } catch {}
  }, 500);
})();
