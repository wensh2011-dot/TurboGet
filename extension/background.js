// TurboGet browser integration - service worker (Manifest V3)
// Detects media requests, keeps a per-tab list, and talks to the desktop app on 127.0.0.1.

const DEFAULTS = { port: 19876, intercept: true };
const MEDIA_EXT = /\.(mp4|m4v|webm|mkv|mov|flv|avi|mp3|m4a|aac|ogg|opus|wav|flac|m3u8)(\?|#|$)/i;
const SEGMENT_EXT = /\.(ts|m4s|cmfv|cmfa|aac|vtt|webvtt|srt)(\?|#|$)/i;
const BLOCKED_HOSTS = /(^|\.)googlevideo\.com$/i; // YouTube adaptive streams are partial pieces and are not supported
const MIN_MEDIA_BYTES = 300 * 1024;

const mediaByTab = new Map(); // tabId -> Map(url -> entry)

async function settings() {
  const s = await chrome.storage.local.get(DEFAULTS);
  return { ...DEFAULTS, ...s };
}

async function api(path, options = {}) {
  const { port } = await settings();
  const res = await fetch(`http://127.0.0.1:${port}${path}`, {
    ...options,
    headers: { 'Content-Type': 'application/json', 'X-TurboGet': '1', ...(options.headers || {}) },
  });
  return res.json();
}

async function appAlive() {
  try {
    const r = await api('/ping');
    return r && r.ok === true;
  } catch {
    return false;
  }
}

async function cookieHeader(url) {
  try {
    const cookies = await chrome.cookies.getAll({ url });
    return cookies.map((c) => `${c.name}=${c.value}`).join('; ');
  } catch {
    return '';
  }
}

async function sendToApp({ url, referer, fileName, quality, prompt }) {
  const cookies = await cookieHeader(url);
  return api('/add', {
    method: 'POST',
    body: JSON.stringify({ url, referer, fileName, quality, cookies, userAgent: navigator.userAgent, prompt: !!prompt }),
  });
}

// ------------------------------------------------------------------ media detection

function header(headers, name) {
  const h = (headers || []).find((x) => x.name.toLowerCase() === name.toLowerCase());
  return h ? h.value : '';
}

function classify(details) {
  let host = '';
  try { host = new URL(details.url).hostname; } catch { return null; }
  if (BLOCKED_HOSTS.test(host)) return null;

  const type = header(details.responseHeaders, 'content-type').toLowerCase().split(';')[0].trim();
  const path = details.url.split('?')[0];
  const isHls = /mpegurl/.test(type) || /\.m3u8$/i.test(path);
  if (isHls) return { kind: 'hls', size: -1 };
  if (SEGMENT_EXT.test(details.url)) return null;

  const isMediaType = /^(video|audio)\//.test(type) && !/mpegurl/.test(type);
  if (!isMediaType && !MEDIA_EXT.test(details.url)) return null;
  if (details.url.startsWith('blob:') || details.url.startsWith('data:')) return null;

  let size = parseInt(header(details.responseHeaders, 'content-length') || '-1', 10);
  const range = header(details.responseHeaders, 'content-range');
  const m = /\/(\d+)$/.exec(range);
  if (m) size = parseInt(m[1], 10);
  if (size >= 0 && size < MIN_MEDIA_BYTES) return null; // tiny: ads, thumbnails, DASH fragments
  if (/[?&](range|bytestart|byteend|sq|segment)=/i.test(details.url)) return null;

  return { kind: type.startsWith('audio') ? 'audio' : 'video', size };
}

function remember(tabId, entry) {
  if (tabId < 0) return;
  if (!mediaByTab.has(tabId)) mediaByTab.set(tabId, new Map());
  const map = mediaByTab.get(tabId);
  const key = entry.url.split('#')[0];
  if (map.has(key)) return;
  map.set(key, entry);
  updateBadge(tabId);
  persist();
}

function updateBadge(tabId) {
  const n = mediaByTab.get(tabId)?.size || 0;
  chrome.action.setBadgeText({ tabId, text: n ? String(n) : '' }).catch(() => {});
  chrome.action.setBadgeBackgroundColor({ tabId, color: '#7c5cff' }).catch(() => {});
}

let persistTimer = null;
function persist() {
  clearTimeout(persistTimer);
  persistTimer = setTimeout(() => {
    const obj = {};
    for (const [tabId, map] of mediaByTab) obj[tabId] = [...map.values()];
    chrome.storage.session.set({ media: obj }).catch(() => {});
  }, 400);
}

async function restore() {
  try {
    const { media } = await chrome.storage.session.get('media');
    if (!media) return;
    for (const [tabId, list] of Object.entries(media)) {
      const map = new Map();
      list.forEach((e) => map.set(e.url.split('#')[0], e));
      mediaByTab.set(Number(tabId), map);
    }
  } catch {}
}
const ready = restore();

chrome.webRequest.onHeadersReceived.addListener(
  (details) => {
    if (details.statusCode >= 400) return;
    const info = classify(details);
    if (!info) return;
    ready.then(async () => {
      let title = '';
      let pageUrl = details.initiator || '';
      if (details.tabId >= 0) {
        try {
          const tab = await chrome.tabs.get(details.tabId);
          title = tab.title || '';
          pageUrl = tab.url || pageUrl;
        } catch {}
      }
      remember(details.tabId, { url: details.url, kind: info.kind, size: info.size, title, pageUrl, time: Date.now() });
    });
  },
  { urls: ['<all_urls>'], types: ['media', 'xmlhttprequest', 'other'] },
  ['responseHeaders']
);

// Wait for restore(): if this event woke the service worker, deleting before restore finishes
// would let restore() put the stale entries back.
chrome.tabs.onUpdated.addListener((tabId, change) => {
  if (change.status === 'loading' && change.url) {
    ready.then(() => {
      mediaByTab.delete(tabId);
      updateBadge(tabId);
      persist();
    });
  }
});
chrome.tabs.onRemoved.addListener((tabId) => {
  ready.then(() => {
    mediaByTab.delete(tabId);
    persist();
  });
});

// ------------------------------------------------------------------ browser downloads -> TurboGet (IDM-style instant takeover)

const interceptedDownloads = new Set();

async function takeoverBrowserDownload(item) {
  if (!item || interceptedDownloads.has(item.id)) return;
  const url = item.finalUrl || item.url || '';
  if (!/^https?:/i.test(url)) return;
  if (item.byExtensionId === chrome.runtime.id) return;
  // Incognito: cookies.getAll() would return the normal profile's cookies, and the app keeps a permanent history.
  if (item.incognito) return;

  // Claim the id synchronously, before any await, so a second event for the same download can't slip through.
  interceptedDownloads.add(item.id);

  let paused = false;
  try {
    const s = await settings();
    if (!s.intercept) return;

    // Pause so Chrome doesn't download in parallel while we hand it over.
    try { await chrome.downloads.pause(item.id); paused = true; } catch {}

    if (!(await appAlive())) return;

    const name = item.filename ? item.filename.split(/[\\/]/).pop() : '';
    const res = await sendToApp({
      url,
      referer: item.referrer || '',
      fileName: name || undefined,
    });

    // Only drop the browser's copy once TurboGet has confirmed it took the download.
    if (res && res.ok) {
      paused = false;
      try { await chrome.downloads.cancel(item.id); } catch {}
      try { await chrome.downloads.erase({ id: item.id }); } catch {}
    }
  } catch {
    // fall through: the browser keeps the download
  } finally {
    if (paused) { try { await chrome.downloads.resume(item.id); } catch {} }
  }
}

// One listener only: onDeterminingFilename carries the final file name; onCreated is the fallback (e.g. Firefox).
if (chrome.downloads.onDeterminingFilename) {
  chrome.downloads.onDeterminingFilename.addListener((item, suggest) => {
    try { suggest(); } catch {}
    takeoverBrowserDownload(item);
  });
} else {
  chrome.downloads.onCreated.addListener((item) => {
    takeoverBrowserDownload(item);
  });
}

// ------------------------------------------------------------------ context menu

async function reinjectOpenTabs() {
  try {
    const tabs = await chrome.tabs.query({ url: ['http://*/*', 'https://*/*'] });
    for (const tab of tabs) {
      if (!tab.id) continue;
      chrome.scripting.executeScript({
        target: { tabId: tab.id, allFrames: true },
        files: ['content.js'],
      }).catch(() => {});
    }
  } catch {}
}

function setupMenus() {
  chrome.contextMenus.removeAll(() => {
    chrome.contextMenus.create({
      id: 'turboget-link',
      title: '⬇ تحميل الرابط بواسطة TurboGet (16 قناة)',
      contexts: ['link', 'video', 'audio', 'image'],
    });
    chrome.contextMenus.create({
      id: 'turboget-page-video',
      title: '🎬 تحميل فيديو هذه الصفحة بواسطة TurboGet',
      contexts: ['page', 'frame', 'video'],
    });
  });
}

// Menus and content scripts survive service-worker restarts, so only (re)create them on install/update
// and browser startup — not every time the worker wakes up.
chrome.runtime.onInstalled.addListener(() => {
  setupMenus();
  reinjectOpenTabs();
});
chrome.runtime.onStartup.addListener(setupMenus);

function notify(message) {
  chrome.notifications?.create?.({ type: 'basic', iconUrl: 'icons/icon128.png', title: 'TurboGet', message });
}

chrome.contextMenus.onClicked.addListener(async (info, tab) => {
  try {
    let res;
    if (info.menuItemId === 'turboget-page-video') {
      const pageUrl = info.pageUrl || tab?.url || '';
      if (!/^https?:/i.test(pageUrl)) return;
      const cleanTitle = (tab?.title || 'Video').replace(/[\\/:*?"<>|]+/g, ' ').trim();
      res = await sendToApp({ url: pageUrl, referer: pageUrl, fileName: cleanTitle, quality: 'best' });
    } else {
      const url = info.linkUrl || info.srcUrl;
      if (!url || !/^https?:/i.test(url)) return;
      res = await sendToApp({ url, referer: tab?.url || '', prompt: false });
    }
    if (!res || !res.ok) notify('تعذّر إضافة التحميل: ' + (res?.error || 'خطأ غير معروف'));
  } catch {
    notify('برنامج TurboGet غير مشغّل');
  }
});

// ------------------------------------------------------------------ messages from popup / content script

chrome.runtime.onMessage.addListener((msg, sender, sendResponse) => {
  (async () => {
    await ready;
    if (msg.type === 'status') {
      sendResponse({ alive: await appAlive(), settings: await settings() });
    } else if (msg.type === 'getMedia') {
      const tabId = msg.tabId ?? sender.tab?.id;
      const list = [...(mediaByTab.get(tabId)?.values() || [])].sort((a, b) => b.time - a.time);
      sendResponse({ media: list });
    } else if (msg.type === 'send') {
      try {
        const res = await sendToApp(msg.item);
        sendResponse({ ok: !!res.ok, name: res.name });
      } catch {
        sendResponse({ ok: false, offline: true });
      }
    } else if (msg.type === 'saveSettings') {
      await chrome.storage.local.set(msg.settings);
      sendResponse({ ok: true });
    }
  })();
  return true; // async response
});
