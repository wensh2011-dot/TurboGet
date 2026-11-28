// TurboGet content script v1.1.0: floating "download" button over <video> elements (including YouTube & streaming sites).
(() => {
  if (typeof window.__turbogetCleanup === 'function') {
    try { window.__turbogetCleanup(); } catch {}
  }
  document.querySelectorAll('[data-turboget-host]').forEach((el) => el.remove());

  const STREAM_SITE = /(^|\.)(youtube\.com|youtu\.be|music\.youtube\.com|tiktok\.com|twitter\.com|x\.com|facebook\.com|fb\.watch|instagram\.com|vimeo\.com|dailymotion\.com|dai\.ly|twitch\.tv|soundcloud\.com|v\.redd\.it|streamable\.com|bilibili\.com|rumble\.com)$/i;

  const host = document.createElement('div');
  host.setAttribute('data-turboget-host', '1.1.0');
  host.style.cssText = 'all:initial;position:fixed;z-index:2147483647;top:0;left:0;width:0;height:0;';
  const root = host.attachShadow({ mode: 'closed' });
  root.innerHTML = `
    <style>
      :host { all: initial; }
      * { box-sizing: border-box; font-family: 'Segoe UI', Tahoma, Arial, sans-serif; }
      .btn {
        position: fixed; display: none; align-items: center; gap: 8px; direction: rtl;
        padding: 8px 14px 8px 12px; border: 0; border-radius: 999px; cursor: pointer;
        color: #fff; font-size: 13px; font-weight: 600;
        background: linear-gradient(135deg, #7c5cff, #00d4ff);
        box-shadow: 0 6px 24px rgba(80, 60, 255, .45), inset 0 0 0 1px rgba(255,255,255,.25);
        transition: transform .15s ease, box-shadow .15s ease; opacity: 0; animation: in .18s ease forwards;
      }
      .btn:hover { transform: translateY(-1px) scale(1.04); box-shadow: 0 10px 30px rgba(80,60,255,.6); }
      .btn svg { width: 16px; height: 16px; }
      @keyframes in { to { opacity: 1; } }
      .menu {
        position: fixed; display: none; min-width: 280px; max-width: 420px; direction: rtl;
        background: rgba(18, 20, 33, .96); color: #e8eaf6; border-radius: 14px; padding: 6px;
        box-shadow: 0 18px 50px rgba(0,0,0,.55), inset 0 0 0 1px rgba(255,255,255,.08);
        backdrop-filter: blur(12px);
      }
      .menu h4 { margin: 8px 10px; font-size: 12px; color: #9aa3c7; font-weight: 600; }
      .item {
        display: flex; justify-content: space-between; gap: 12px; padding: 9px 12px; border-radius: 9px;
        cursor: pointer; font-size: 13px; align-items: center;
      }
      .item:hover { background: rgba(124, 92, 255, .25); }
      .tag { font-size: 11px; padding: 2px 8px; border-radius: 99px; background: rgba(124, 92, 255, .22); color: #d5ccff; white-space: nowrap; }
      .name { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; flex: 1; }
      .name.ltr { direction: ltr; text-align: left; }
      .toast {
        position: fixed; bottom: 28px; left: 50%; transform: translateX(-50%); display: none; direction: rtl;
        background: #151729; color: #fff; padding: 12px 20px; border-radius: 12px; font-size: 14px;
        box-shadow: 0 12px 40px rgba(0,0,0,.5), inset 0 0 0 1px rgba(255,255,255,.1);
      }
      .toast.ok { box-shadow: 0 12px 40px rgba(0,0,0,.5), inset 0 0 0 1px #3ddc97; }
      .toast.err { box-shadow: 0 12px 40px rgba(0,0,0,.5), inset 0 0 0 1px #ff6b6b; }
    </style>
    <button class="btn" id="btn" type="button">
      <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round"><path d="M12 3v12m0 0l-5-5m5 5l5-5M5 21h14"/></svg>
      تحميل الفيديو
    </button>
    <div class="menu" id="menu"></div>
    <div class="toast" id="toast"></div>`;
  document.documentElement.appendChild(host);

  const btn = root.getElementById('btn');
  const menu = root.getElementById('menu');
  const toast = root.getElementById('toast');
  let current = null;
  let hideTimer = null;
  let toastTimer = null;

  function showToast(text, kind) {
    toast.textContent = text;
    toast.className = 'toast ' + (kind || '');
    toast.style.display = 'block';
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => (toast.style.display = 'none'), 3500);
  }

  function visibleVideos() {
    return [...document.querySelectorAll('video')].filter((v) => {
      const r = v.getBoundingClientRect();
      return r.width >= 200 && r.height >= 110 && r.bottom > 0 && r.right > 0 &&
        r.top < innerHeight && r.left < innerWidth && getComputedStyle(v).visibility !== 'hidden';
    });
  }

  function placeButton(video) {
    const r = video.getBoundingClientRect();
    btn.style.display = 'flex';
    btn.style.top = Math.max(10, r.top + 14) + 'px';
    btn.style.left = Math.min(innerWidth - 155, Math.max(10, r.right - 155)) + 'px';
  }

  function hideAll() {
    btn.style.display = 'none';
    menu.style.display = 'none';
    current = null;
  }

  const onMouseMove = (e) => {
    const hit = visibleVideos().find((v) => {
      const r = v.getBoundingClientRect();
      return e.clientX >= r.left && e.clientX <= r.right && e.clientY >= r.top && e.clientY <= r.bottom;
    });
    if (hit) {
      current = hit;
      placeButton(hit);
      clearTimeout(hideTimer);
      hideTimer = setTimeout(() => { if (menu.style.display !== 'block') hideAll(); }, 3200);
    }
  };

  // Also show the floating button automatically whenever a video starts playing (just like IDM)
  const onVideoPlay = (e) => {
    const v = e.target;
    if (v && v.tagName === 'VIDEO') {
      const r = v.getBoundingClientRect();
      if (r.width >= 200 && r.height >= 110) {
        current = v;
        placeButton(v);
        clearTimeout(hideTimer);
        hideTimer = setTimeout(() => { if (menu.style.display !== 'block') hideAll(); }, 4500);
      }
    }
  };

  const onScroll = () => { if (current) placeButton(current); };
  const onDocClick = (e) => {
    if (!e.composedPath().includes(host)) menu.style.display = 'none';
  };

  document.addEventListener('mousemove', onMouseMove, { passive: true, capture: true });
  document.addEventListener('play', onVideoPlay, { passive: true, capture: true });
  document.addEventListener('scroll', onScroll, { passive: true, capture: true });
  document.addEventListener('click', onDocClick, true);

  window.__turbogetCleanup = () => {
    document.removeEventListener('mousemove', onMouseMove, { capture: true });
    document.removeEventListener('play', onVideoPlay, { capture: true });
    document.removeEventListener('scroll', onScroll, { capture: true });
    document.removeEventListener('click', onDocClick, true);
    host.remove();
  };

  function send(item) {
    try {
      chrome.runtime.sendMessage({ type: 'send', item }, (res) => {
        if (chrome.runtime.lastError || !res) return showToast('تعذّر الاتصال بالإضافة — اضغط F5 لتحديث الصفحة', 'err');
        if (res.ok) showToast('✓ بدأ التحميل السريع (16 قناة) في TurboGet', 'ok');
        else if (res.offline) showToast('برنامج TurboGet غير مشغّل. شغّله ثم حاول مرة أخرى', 'err');
        else showToast('رفض البرنامج هذا الرابط', 'err');
      });
    } catch {
      showToast('تم تحديث الإضافة — اضغط F5 لتحديث صفحة الفيديو', 'err');
    }
  }

  function cleanTitle() {
    return (document.title || '')
      .replace(/^\(\d+\)\s*/, '')
      .replace(/\s*[-|•]\s*(YouTube|TikTok|X|Instagram|Facebook|Vimeo|Dailymotion|Twitch).*$/i, '')
      .replace(/[\\/:*?"<>|]+/g, ' ')
      .replace(/\s+/g, ' ')
      .trim()
      .slice(0, 120);
  }

  function cleanPageUrl() {
    try {
      const u = new URL(location.href);
      if (/youtube\.com$/i.test(u.hostname) && u.pathname === '/watch') {
        const v = u.searchParams.get('v');
        if (v) return `https://www.youtube.com/watch?v=${v}`;
      }
      return u.href;
    } catch {
      return location.href;
    }
  }

  function shortName(u) {
    try {
      const p = new URL(u);
      const last = decodeURIComponent(p.pathname.split('/').filter(Boolean).pop() || p.hostname);
      return last.length > 38 ? last.slice(0, 18) + '…' + last.slice(-16) : last;
    } catch { return u.slice(0, 40); }
  }

  function fmtSize(n) {
    if (!n || n < 0) return '';
    const mb = n / 1048576;
    return mb >= 1024 ? (mb / 1024).toFixed(1) + ' GB' : mb.toFixed(mb < 10 ? 1 : 0) + ' MB';
  }

  const KIND = { hls: 'HLS', video: 'فيديو مباشر', audio: 'صوت' };
  const STREAM_QUALITIES = [
    { q: 'best', label: 'أفضل جودة متاحة (MP4)', badge: 'FHD / 4K' },
    { q: '1080p', label: 'جودة عالية 1080p (MP4)', badge: 'Full HD' },
    { q: '720p', label: 'جودة عالية 720p (MP4)', badge: 'HD' },
    { q: '480p', label: 'جودة متوسطة 480p (MP4)', badge: 'SD' },
    { q: '360p', label: 'جودة اقتصادية 360p (MP4)', badge: 'سريع' },
    { q: 'audio', label: 'صوت فقط (MP3)', badge: 'صوت' },
  ];

  function openMenuAtButton() {
    const r = btn.getBoundingClientRect();
    menu.style.display = 'block';
    menu.style.top = Math.min(innerHeight - menu.offsetHeight - 10, r.bottom + 8) + 'px';
    menu.style.left = Math.max(8, Math.min(innerWidth - menu.offsetWidth - 8, r.right - menu.offsetWidth)) + 'px';
  }

  function appendStreamQualityRows(pageUrl, title) {
    STREAM_QUALITIES.forEach((opt) => {
      const row = document.createElement('div');
      row.className = 'item';
      row.innerHTML = '<span class="tag"></span><span class="name"></span>';
      row.children[0].textContent = opt.badge;
      row.children[1].textContent = opt.label;
      row.addEventListener('click', () => {
        menu.style.display = 'none';
        send({ url: pageUrl, referer: location.href, fileName: title, quality: opt.q });
      });
      menu.appendChild(row);
    });
  }

  function showStreamQualityMenu(pageUrl) {
    const title = cleanTitle() || 'Video';
    menu.innerHTML = '<h4>اختر جودة التحميل (16 قناة سرعة)</h4>';
    appendStreamQualityRows(pageUrl, title);
    openMenuAtButton();
  }

  btn.addEventListener('click', (e) => {
    e.stopPropagation();
    const video = current;
    // Anchored match only: a loose /x\.com/ also matched netflix.com, dropbox.com, box.com…
    const isStreamSite = STREAM_SITE.test(location.hostname);

    if (isStreamSite) {
      showStreamQualityMenu(cleanPageUrl());
      return;
    }

    const direct = video && /^https?:/i.test(video.currentSrc || video.src || '') ? (video.currentSrc || video.src) : null;

    try {
      chrome.runtime.sendMessage({ type: 'getMedia' }, (res) => {
        if (chrome.runtime.lastError) {
          showStreamQualityMenu(cleanPageUrl());
          return;
        }
        const list = (res && res.media) || [];
        const options = [];
        if (direct && !list.some((m) => m.url === direct)) options.push({ url: direct, kind: /\.m3u8/i.test(direct) ? 'hls' : 'video', size: -1 });
        options.push(...list);

        if (options.length === 0) {
          showStreamQualityMenu(cleanPageUrl());
          return;
        }

        const title = cleanTitle() || 'Video';
        const pick = (m) => { menu.style.display = 'none'; send({ url: m.url, referer: location.href, fileName: title }); };

        menu.innerHTML = '<h4>الروابط المباشرة المكتشفة في الصفحة</h4>';
        options.slice(0, 6).forEach((m) => {
          const row = document.createElement('div');
          row.className = 'item';
          row.innerHTML = '<span class="tag"></span><span class="name ltr"></span><span class="tag"></span>';
          row.children[0].textContent = KIND[m.kind] || m.kind;
          row.children[1].textContent = shortName(m.url);
          row.children[2].textContent = fmtSize(m.size) || '16 قناة';
          row.addEventListener('click', () => pick(m));
          menu.appendChild(row);
        });

        const h4 = document.createElement('h4');
        h4.textContent = 'أو التحميل مع تحديد الجودة';
        menu.appendChild(h4);
        appendStreamQualityRows(cleanPageUrl(), title);

        openMenuAtButton();
      });
    } catch {
      showStreamQualityMenu(cleanPageUrl());
    }
  });
})();
