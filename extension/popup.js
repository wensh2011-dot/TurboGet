const $ = (id) => document.getElementById(id);
const send = (msg) => new Promise((res) => chrome.runtime.sendMessage(msg, res));

const KIND = { hls: 'HLS', video: 'فيديو', audio: 'صوت', ytdlp: 'يوتيوب / فيديو' };
const STREAM_SITE = /(^|\.)(youtube\.com|youtu\.be|music\.youtube\.com|tiktok\.com|twitter\.com|x\.com|facebook\.com|fb\.watch|instagram\.com|vimeo\.com|dailymotion\.com|dai\.ly|twitch\.tv|soundcloud\.com|v\.redd\.it|streamable\.com|bilibili\.com|rumble\.com)$/i;

function fmtSize(n) {
  if (!n || n < 0) return 'اختيار الجودة متاح';
  const mb = n / 1048576;
  return mb >= 1024 ? (mb / 1024).toFixed(2) + ' GB' : mb.toFixed(1) + ' MB';
}

function shortName(u) {
  try {
    const p = new URL(u);
    return decodeURIComponent(p.pathname.split('/').filter(Boolean).pop() || p.hostname);
  } catch { return u; }
}

function isStreamTab(tabUrl) {
  try {
    const u = new URL(tabUrl);
    if (!STREAM_SITE.test(u.hostname)) return false;
    return u.pathname.length > 1 || u.search.length > 0;
  } catch { return false; }
}

function cleanTabUrl(tabUrl) {
  try {
    const u = new URL(tabUrl);
    if (/youtube\.com$/i.test(u.hostname) && u.pathname === '/watch') {
      const v = u.searchParams.get('v');
      if (v) return `https://www.youtube.com/watch?v=${v}`;
    }
    return u.href;
  } catch { return tabUrl; }
}

function cleanTitle(raw) {
  return (raw || '')
    .replace(/^\(\d+\)\s*/, '')
    .replace(/\s*[-|•]\s*(YouTube|TikTok|X|Instagram|Facebook|Vimeo|Dailymotion|Twitch).*$/i, '')
    .replace(/[\\/:*?"<>|]+/g, ' ')
    .replace(/\s+/g, ' ')
    .trim()
    .slice(0, 120);
}

async function init() {
  const status = await send({ type: 'status' });
  const stateEl = $('state');
  stateEl.textContent = status.alive ? 'البرنامج متصل' : 'البرنامج غير مشغّل';
  stateEl.className = 'state ' + (status.alive ? 'on' : 'off');

  $('intercept').checked = !!status.settings.intercept;
  $('port').value = status.settings.port;

  const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
  const { media } = await send({ type: 'getMedia', tabId: tab.id });
  const list = $('list');
  list.innerHTML = '';

  const items = [...media];
  if (tab && tab.url && isStreamTab(tab.url)) {
    const cleanUrl = cleanTabUrl(tab.url);
    const title = cleanTitle(tab.title) || 'فيديو';
    items.unshift(
      { url: cleanUrl, kind: 'ytdlp', quality: 'best', label: `${title} — أفضل جودة (MP4)`, title, pageUrl: tab.url, size: -1 },
      { url: cleanUrl, kind: 'ytdlp', quality: '720p', label: `${title} — جودة 720p (MP4)`, title, pageUrl: tab.url, size: -1 },
      { url: cleanUrl, kind: 'ytdlp', quality: 'audio', label: `${title} — صوت فقط (MP3)`, title, pageUrl: tab.url, size: -1 }
    );
  }

  $('empty').hidden = items.length > 0;

  items.forEach((m) => {
    const li = document.createElement('li');
    const meta = document.createElement('div');
    meta.className = 'meta';
    const name = document.createElement('div');
    name.className = 'name';
    name.textContent = m.label || shortName(m.url);
    name.title = m.url;
    const sub = document.createElement('div');
    sub.className = 'sub';
    sub.textContent = m.kind === 'ytdlp' ? (m.quality === 'audio' ? 'استخراج صوت MP3' : `فيديو MP4 (${m.quality})`) : fmtSize(m.size);
    const tag = document.createElement('span');
    tag.className = 'tag';
    tag.textContent = KIND[m.kind] || m.kind;
    sub.appendChild(tag);
    meta.append(name, sub);

    const btn = document.createElement('button');
    btn.className = 'dl';
    btn.textContent = 'تحميل';
    btn.addEventListener('click', async () => {
      btn.disabled = true;
      const clean = cleanTitle(m.title || tab.title);
      const res = await send({
        type: 'send',
        item: { url: m.url, referer: m.pageUrl || tab.url, fileName: clean || undefined, quality: m.quality },
      });
      btn.textContent = res && res.ok ? '✓ أُضيف' : 'فشل';
    });
    li.append(meta, btn);
    list.appendChild(li);
  });
}

// Registered once: init() re-runs on every port change and must not stack more listeners.
$('intercept').addEventListener('change', (e) => send({ type: 'saveSettings', settings: { intercept: e.target.checked } }));
$('port').addEventListener('change', (e) => {
  const port = parseInt(e.target.value, 10);
  if (port >= 1024 && port <= 65535) send({ type: 'saveSettings', settings: { port } }).then(init);
});

init();
