function getOrCreateGuestIdentity() {
    let gid = localStorage.getItem('terasa_guest_id');
    if (!gid || !/^-\d{5,7}$/.test(gid)) {
        gid = String(-Math.floor(100000 + Math.random() * 899999));
        try { localStorage.setItem('terasa_guest_id', gid); } catch { }
    }
    let gname = localStorage.getItem('terasa_guest_name');
    if (!gname || !gname.trim()) {
        gname = 'Гість #' + Math.abs(parseInt(gid, 10) % 1000);
        try { localStorage.setItem('terasa_guest_name', gname); } catch { }
    }
    return { id: gid, name: gname };
}

function setGuestDisplayName(name) {
    const clean = String(name || '').trim().slice(0, 28);
    if (!clean) return getOrCreateGuestIdentity().name;
    try { localStorage.setItem('terasa_guest_name', clean); } catch { }
    return clean;
}

const AppState = {
    userId: () => localStorage.getItem('myUserId'),
    isLoggedIn: () => !!localStorage.getItem('myUserId'),
    effectiveUserId: () => localStorage.getItem('myUserId') || getOrCreateGuestIdentity().id,
    username: () => localStorage.getItem('myUsername') || getOrCreateGuestIdentity().name,
    isAdmin: () => localStorage.getItem('myCanAccessAdmin') === 'true',
    isOwner: () => localStorage.getItem('myIsOwner') === 'true',
    canBuilder3D: () => localStorage.getItem('myCanAccessBuilder3D') === 'true'
};

const DEFAULT_SETTINGS = {
    theme: 'light',          // light | dark
    compact: false,
    reduceMotion: false,
    watchLang: 'uk',         // uk | en
    preferredMicId: '',
    joinVoiceMuted: false,
    lowLatencyVoice: true,
    autoDucking: true,
    soundAlerts: true
};

function getTerasaSettings() {
    try {
        const raw = JSON.parse(localStorage.getItem('terasa_settings') || '{}');
        return { ...DEFAULT_SETTINGS, ...raw };
    } catch {
        return { ...DEFAULT_SETTINGS };
    }
}

function saveTerasaSettings(patch) {
    const next = { ...getTerasaSettings(), ...patch };
    localStorage.setItem('terasa_settings', JSON.stringify(next));
    applyTerasaSettings(next);
    return next;
}

function applyTerasaSettings(s = getTerasaSettings()) {
    const html = document.documentElement;
    html.classList.toggle('theme-dark', s.theme === 'dark');
    html.classList.toggle('ui-compact', !!s.compact);
    html.classList.toggle('ui-reduce-motion', !!s.reduceMotion);
}

// Apply user appearance preferences immediately on script load
applyTerasaSettings();

function initPwa() {
    if (!document.querySelector('link[rel="manifest"]')) {
        const m = document.createElement('link');
        m.rel = 'manifest'; m.href = '/manifest.json';
        document.head.appendChild(m);
    }
    if (!document.querySelector('link[rel="icon"]')) {
        const ic = document.createElement('link');
        ic.rel = 'icon'; ic.type = 'image/svg+xml'; ic.href = '/icon.svg';
        document.head.appendChild(ic);
    }
    if (!document.querySelector('meta[name="theme-color"]')) {
        const tc = document.createElement('meta');
        tc.name = 'theme-color'; tc.content = '#18181b';
        document.head.appendChild(tc);
    }
    if ('serviceWorker' in navigator && (location.protocol === 'https:' || location.hostname === 'localhost')) {
        navigator.serviceWorker.register('/sw.js').catch(() => {});
    }
}

function escapeHtml(str) {
    if (str === null || str === undefined) return '';
    return String(str)
        .replace(/&/g, '&amp;').replace(/</g, '&lt;')
        .replace(/>/g, '&gt;').replace(/"/g, '&quot;').replace(/'/g, '&#39;');
}

function escapeJsArg(str) {
    if (str === null || str === undefined) return '';
    return escapeHtml(
        String(str)
            .replace(/\\/g, '\\\\')
            .replace(/'/g, "\\'")
            .replace(/\r/g, '\\r')
            .replace(/\n/g, '\\n')
    );
}

function formatPrice(v) {
    return (Number(v) || 0).toLocaleString('uk-UA', { minimumFractionDigits: 0, maximumFractionDigits: 2 }) + ' грн';
}

function formatWeight(grams) {
    const g = Number(grams) || 0;
    if (g <= 0) return '';
    return g >= 1000 ? `${(g / 1000).toFixed(g % 1000 === 0 ? 0 : 1)} кг` : `${g} г`;
}

function formatBytes(bytes) {
    const b = Number(bytes) || 0;
    if (b <= 0) return '—';
    if (b < 1024) return `${b} Б`;
    if (b < 1024 * 1024) return `${(b / 1024).toFixed(1)} КБ`;
    return `${(b / (1024 * 1024)).toFixed(2)} МБ`;
}

function formatTime(sec) {
    const s = Math.max(0, Math.floor(Number(sec) || 0));
    const h = Math.floor(s / 3600), m = Math.floor((s % 3600) / 60), r = s % 60;
    const pad = (n) => String(n).padStart(2, '0');
    return h > 0 ? `${h}:${pad(m)}:${pad(r)}` : `${m}:${pad(r)}`;
}

const VALID_UA_PREFIXES = new Set([
    '39','50','63','66','67','68','73','75','77',
    '91','92','93','94','95','96','97','98','99',
    '31','32','33','34','35','36','37','38',
    '41','43','44','45','46','47','48',
    '51','52','53','54','55','56','57',
    '61','62','64','65'
]);

function validateUaPhone(raw) {
    const trimmed = (raw || '').trim();
    if (!trimmed) return { ok: false, error: 'Вкажіть номер телефону у форматі +380XXXXXXXXX' };
    if (/[a-zA-Zа-яА-ЯіІїЇєЄ]/.test(trimmed)) return { ok: false, error: 'Номер не може містити літери' };

    let digits = trimmed.replace(/\D/g, '');
    if (digits.length === 10 && digits.startsWith('0')) digits = '38' + digits;
    else if (digits.length === 9 && !digits.startsWith('0')) digits = '380' + digits;

    if (digits.length !== 12 || !digits.startsWith('380')) {
        return { ok: false, error: 'Введіть український номер: +380XXXXXXXXX (12 цифр)' };
    }
    const prefix = digits.slice(3, 5);
    if (!VALID_UA_PREFIXES.has(prefix)) {
        return { ok: false, error: `Невідомий код оператора «0${prefix}»` };
    }
    if (/^(\d)\1{6}$/.test(digits.slice(5))) {
        return { ok: false, error: 'Введіть реальний номер телефону' };
    }
    return { ok: true, formatted: '+' + digits, digits };
}

function showToast(msg, type = 'info') {
    let wrap = document.getElementById('toasts');
    if (!wrap) {
        wrap = document.createElement('div');
        wrap.id = 'toasts';
        wrap.className = 'toasts';
        document.body.appendChild(wrap);
    }
    const cls = type === 'success' ? 'ok' : type === 'error' ? 'err' : type === 'warning' ? 'warn' : '';
    const el = document.createElement('div');
    el.className = `toast-item ${cls}`;
    el.textContent = msg;
    wrap.appendChild(el);
    setTimeout(() => {
        el.style.opacity = '0';
        el.style.transition = 'opacity 0.25s';
        setTimeout(() => el.remove(), 260);
    }, 3600);
}

function generateIdempotencyKey() {
    if (window.crypto && typeof window.crypto.randomUUID === 'function') {
        return window.crypto.randomUUID();
    }
    return 'idem_' + Date.now().toString(36) + '_' + Math.random().toString(36).slice(2, 12);
}

let _cachedFeatureFlags = null;
async function loadFeatureFlags(force = false) {
    if (_cachedFeatureFlags && !force) return _cachedFeatureFlags;
    try {
        const res = await fetch('/api/features', { credentials: 'same-origin' });
        if (res.ok) {
            _cachedFeatureFlags = await res.json();
            return _cachedFeatureFlags;
        }
    } catch { }
    return {};
}

function isFeatureEnabled(flags, key) {
    if (!flags || typeof flags !== 'object') return true;
    const found = Object.keys(flags).find(k => k.toLowerCase() === String(key).toLowerCase());
    return found ? flags[found] !== false : true;
}

async function apiFetch(url, options = {}) {
    const headers = new Headers(options.headers || {});
    const uid = AppState.userId();
    if (uid) headers.set('X-User-Id', uid);
    return fetch(url, { credentials: 'same-origin', ...options, headers });
}

function requireAuth() {
    const uid = AppState.userId();
    if (!uid) {
        const cur = (window.location.pathname.split('/').pop() || 'menu.html') + window.location.search;
        window.location.href = 'login.html?next=' + encodeURIComponent(cur);
        return null;
    }
    return uid;
}

function logout(reason) {
    fetch('/api/auth/logout', { method: 'POST', credentials: 'same-origin', keepalive: true }).catch(() => {});
    ['myUserId', 'myUsername', 'myEmail', 'myPhone', 'myRole', 'myIsOwner', 'myCanAccessAdmin', 'myCanAccessBuilder3D']
        .forEach(k => localStorage.removeItem(k));
    if (reason) {
        sessionStorage.setItem('logoutReason', reason);
        window.location.href = 'login.html';
    } else {
        window.location.href = 'menu.html';
    }
}

function updateDynamicNavRoles(prof) {
    const isAdmin = !!prof?.canAccessAdmin;
    const can3D = !!prof?.canAccessBuilder3D;
    const nCnt = prof?.stats?.newOrdersCount || 0;

    ['nav-admin-link', 'mob-admin-link'].forEach(id => {
        const el = document.getElementById(id);
        if (!el) return;
        el.style.display = isAdmin ? 'flex' : 'none';
        const badge = el.querySelector('.adm-new-cnt');
        if (badge) {
            badge.textContent = nCnt;
            badge.classList.toggle('visible', nCnt > 0);
        }
    });

    ['nav-builder-link', 'mob-builder-link'].forEach(id => {
        const el = document.getElementById(id);
        if (el) el.style.display = can3D ? 'flex' : 'none';
    });

    const moreDot = document.getElementById('more-admin-dot');
    if (moreDot) moreDot.classList.toggle('visible', isAdmin && nCnt > 0);
    const mobDot = document.getElementById('mob-menu-dot');
    if (mobDot) mobDot.classList.toggle('visible', isAdmin && nCnt > 0);

    const nm = document.getElementById('hdr-user-name');
    if (nm && prof?.username) nm.textContent = prof.username;
    const av = document.getElementById('hdr-user-avatar');
    if (av && prof?.username) av.textContent = prof.username.trim().charAt(0).toUpperCase();
}

async function syncSessionAccess() {
    const uid = AppState.userId();
    if (!uid) return null;
    try {
        const res = await apiFetch('/api/auth/me');
        if (res.status === 401) {
            logout('Сесію завершено — увійдіть у свій акаунт.');
            return null;
        }
        if (res.status === 403) {
            const d = await res.json().catch(() => ({}));
            logout(d.message || 'Доступ до сайту обмежено адміністратором.');
            return null;
        }
        if (res.status === 404) { logout(); return null; }
        if (!res.ok) return null;

        const prof = await res.json();
        if (prof.id) localStorage.setItem('myUserId', String(prof.id));
        localStorage.setItem('myUsername', prof.username || '');
        localStorage.setItem('myEmail', prof.email || '');
        localStorage.setItem('myPhone', prof.phone || '');
        localStorage.setItem('myRole', prof.role || 'User');
        localStorage.setItem('myIsOwner', String(!!prof.isOwner));
        localStorage.setItem('myCanAccessAdmin', String(!!prof.canAccessAdmin));
        localStorage.setItem('myCanAccessBuilder3D', String(!!prof.canAccessBuilder3D));

        window._terasaProfile = prof;
        if (Array.isArray(prof.badges)) {
            try { localStorage.setItem('myBadgesJson', JSON.stringify(prof.badges)); } catch { }
        }
        updateDynamicNavRoles(prof);
        return prof;
    } catch { return null; }
}


function renderSkeletonCards(count = 4, dark = false) {
    const cls = dark ? 'skel-card skel-dark' : 'skel-card';
    return Array.from({ length: count }, () => `
        <div class="${cls}" aria-hidden="true">
            <div class="skel-block skel-img"></div>
            <div class="skel-body">
                <div class="skel-block skel-line w-40"></div>
                <div class="skel-block skel-line w-80"></div>
                <div class="skel-block skel-line w-60"></div>
            </div>
        </div>`).join('');
}

function renderProductThumb(imageUrl, height = 180, subtitle = '') {
    if (imageUrl && (imageUrl.startsWith('http://') || imageUrl.startsWith('https://') || imageUrl.startsWith('/uploads/'))) {
        return `<img src="${escapeHtml(imageUrl)}" alt="" loading="lazy" style="width:100%;height:${height}px;object-fit:cover;display:block;border-radius:8px;background:#efece6;">`;
    }
    return `
        <div style="height:${height}px;border-radius:8px;background:#f3efe8;border:1px solid #e7e1d7;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:8px;color:#8c7d6e;">
            <svg width="36" height="36" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" stroke-linejoin="round">
                <path d="M4 11h16v8a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2v-8z"/>
                <path d="M4 15c2 0 2-1.5 4-1.5s2 1.5 4 1.5 2-1.5 4-1.5 2 1.5 4 1.5"/>
                <path d="M7 11V8a2 2 0 0 1 2-2h6a2 2 0 0 1 2 2v3"/>
                <path d="M12 6V3"/>
            </svg>
            <span style="font-size:11.5px;font-weight:500;">${escapeHtml(subtitle || 'Фото очікується')}</span>
        </div>`;
}

function injectHeader() {
    initPwa();
    const page = (window.location.pathname.split('/').pop() || 'index.html').toLowerCase();
    if (page === '' || page === 'index.html' || page === 'login.html' || page === 'cake-preview.html') return;

    document.body.classList.add('has-app-shell');

    const uid = AppState.userId();
    const isAdmin = AppState.isAdmin();
    const can3D = AppState.canBuilder3D();
    const uname = AppState.username();
    const initial = uname.trim().charAt(0).toUpperCase() || 'Г';

    const act = (p) => {
        if (page === p) return 'active';
        if (p === 'market.html' && page === 'product.html') return 'active';
        if (p === 'cinema.html' && page === 'watch.html') return 'active';
        return '';
    };
    const inMore = ['builder.html', 'calc.html', 'map.html', 'tasks.html', 'settings.html', 'admin.html'].includes(page);

    if (!document.getElementById('site-header')) {
        const hdr = document.createElement('header');
        hdr.id = 'site-header';
        hdr.className = 'site-header';
        hdr.innerHTML = `
            <div class="site-header-inner">
                <a class="brand-link" href="menu.html">
                    <span class="brand-dot"></span>
                    <span>Terasa Hub</span>
                </a>

                <nav class="primary-nav" aria-label="Головна навігація">
                    <a class="nav-link ${act('menu.html')}" href="menu.html">Головна</a>
                                        <a class="nav-link ${act('cinema.html')}" href="cinema.html">Кіно <span id="nav-live-pill" class="nav-live-pill"><span class="live-dot"></span><span id="nav-live-cnt">0</span></span></a>
                    <a class="nav-link ${act('mods.html')}" href="mods.html">Моди</a>
                </nav>

                <div class="header-right">
                    <button type="button" class="hdr-search-btn" onclick="window.openCommandPalette && openCommandPalette()" title="Швидкий пошук (Ctrl + K)">
                        <svg width="14" height="14" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.1"><circle cx="11" cy="11" r="8"/><line x1="21" y1="21" x2="16.65" y2="16.65"/></svg>
                        <span class="hdr-search-label">Пошук</span>
                        <span class="hdr-kbd">Ctrl+K</span>
                    </button>

                    <div id="nav-more-wrap" class="nav-dropdown">
                        <button type="button" class="nav-drop-btn ${inMore ? 'active' : ''}" onclick="toggleMoreMenu(event)">
                            <span>Ще</span>
                            <span id="more-admin-dot" class="count-pill" style="width:7px;min-width:7px;height:7px;padding:0;"></span>
                            <svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2"><polyline points="6 9 12 15 18 9"/></svg>
                        </button>
                        <div class="nav-drop-menu">
                                                        <a id="nav-admin-link" class="nav-drop-item accent ${act('admin.html')}" href="admin.html" style="display:${isAdmin ? 'flex' : 'none'};">
                                <span>Адмінка</span><span class="count-pill adm-new-cnt">0</span>
                            </a>
                            <div class="nav-drop-sep" style="display:${(can3D || isAdmin) ? 'block' : 'none'};"></div>
                            <a class="nav-drop-item ${act('tasks.html')}" href="tasks.html"><span>План розвитку</span></a>
                            <a class="nav-drop-item ${act('calc.html')}" href="calc.html"><span>Калькулятор</span></a>
                            <a class="nav-drop-item ${act('map.html')}" href="map.html"><span>Карта</span></a>
                            <div class="nav-drop-sep"></div>
                            <a class="nav-drop-item ${act('settings.html')}" href="settings.html"><span>Налаштування</span></a>
                        </div>
                    </div>

                    <a class="hdr-btn hdr-icon-btn ${act('settings.html')}" href="settings.html" title="Налаштування сайту">
                        <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><circle cx="12" cy="12" r="3"/><path d="M19.4 15a1.65 1.65 0 0 0 .33 1.82l.06.06a2 2 0 1 1-2.83 2.83l-.06-.06a1.65 1.65 0 0 0-1.82-.33 1.65 1.65 0 0 0-1 1.51V21a2 2 0 1 1-4 0v-.09A1.65 1.65 0 0 0 9 19.4a1.65 1.65 0 0 0-1.82.33l-.06.06a2 2 0 1 1-2.83-2.83l.06-.06a1.65 1.65 0 0 0 .33-1.82 1.65 1.65 0 0 0-1.51-1H3a2 2 0 1 1 0-4h.09A1.65 1.65 0 0 0 4.6 9a1.65 1.65 0 0 0-.33-1.82l-.06-.06a2 2 0 1 1 2.83-2.83l.06.06a1.65 1.65 0 0 0 1.82.33H9a1.65 1.65 0 0 0 1-1.51V3a2 2 0 1 1 4 0v.09a1.65 1.65 0 0 0 1 1.51 1.65 1.65 0 0 0 1.82-.33l.06-.06a2 2 0 1 1 2.83 2.83l-.06.06a1.65 1.65 0 0 0-.33 1.82V9a1.65 1.65 0 0 0 1.51 1H21a2 2 0 1 1 0 4h-.09a1.65 1.65 0 0 0-1.51 1z"/></svg>
                    </a>

                    ${uid ? `
                    <button class="hdr-btn" onclick="toggleProfileModal()" title="Профіль">
                        <span id="hdr-user-avatar" class="avatar-dot">${escapeHtml(initial)}</span>
                        <span id="hdr-user-name" class="hdr-user-label">${escapeHtml(uname)}</span>
                    </button>` : `
                    <a class="hdr-btn" href="login.html" title="Увійти в акаунт" style="font-weight:600;">
                        <span>Увійти</span>
                    </a>`}
                </div>
            </div>
        `;
        document.body.prepend(hdr);
    }

    // Mobile Bottom Navigation: Головна · Торти · Кіно · Моди · Меню
    if (!document.getElementById('mob-bottom-nav')) {
        const bnav = document.createElement('nav');
        bnav.id = 'mob-bottom-nav';
        bnav.className = 'mob-bottom-nav';
        bnav.innerHTML = `
            <a class="mob-tab ${act('menu.html')}" href="menu.html">
                <svg viewBox="0 0 24 24" fill="none" stroke="currentColor"><path d="M3 9l9-7 9 7v11a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z"/><polyline points="9 22 9 12 15 12 15 22"/></svg>
                <span>Головна</span>
            </a>
            <a class="mob-tab ${act('watch.html')}" href="watch.html">
                <svg viewBox="0 0 24 24" fill="none" stroke="currentColor"><path d="M17 21v-2a4 4 0 0 0-4-4H5a4 4 0 0 0-4 4v2"/><circle cx="9" cy="7" r="4"/><path d="M23 21v-2a4 4 0 0 0-3-3.87"/><path d="M16 3.13a4 4 0 0 1 0 7.75"/></svg>
                <span>Разом</span>
            </a>
            <a class="mob-tab ${act('cinema.html')}" href="cinema.html">
                <svg viewBox="0 0 24 24" fill="none" stroke="currentColor"><rect x="2" y="3" width="20" height="14" rx="2"/><polygon points="10 7 15 10 10 13 10 7"/><line x1="8" y1="21" x2="16" y2="21"/><line x1="12" y1="17" x2="12" y2="21"/></svg>
                <span>Кіно</span>
            </a>
            <a class="mob-tab ${act('mods.html')}" href="mods.html">
                <svg viewBox="0 0 24 24" fill="none" stroke="currentColor"><path d="M21 16V8a2 2 0 0 0-1-1.73l-7-4a2 2 0 0 0-2 0l-7 4A2 2 0 0 0 3 8v8a2 2 0 0 0 1 1.73l7 4a2 2 0 0 0 2 0l7-4A2 2 0 0 0 21 16z"/></svg>
                <span>Моди</span>
            </a>
            <button type="button" class="mob-tab ${inMore ? 'active' : ''}" onclick="toggleMobileSheet()">
                <span id="mob-menu-dot" class="mob-tab-dot"></span>
                <svg viewBox="0 0 24 24" fill="none" stroke="currentColor"><line x1="3" y1="6" x2="21" y2="6"/><line x1="3" y1="12" x2="21" y2="12"/><line x1="3" y1="18" x2="21" y2="18"/></svg>
                <span>Меню</span>
            </button>
        `;
        document.body.appendChild(bnav);
    }

    if (!document.getElementById('mob-sheet-bg')) {
        const sh = document.createElement('div');
        sh.id = 'mob-sheet-bg';
        sh.className = 'mob-sheet-bg';
        sh.addEventListener('click', (e) => { if (e.target === sh) toggleMobileSheet(false); });
        sh.innerHTML = `
            <div class="mob-sheet">
                <div class="mob-sheet-handle"></div>
                <div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:12px;">
                    <strong style="font-size:16px;">Меню</strong>
                    <button class="btn btn-outline btn-sm" onclick="toggleMobileSheet(false)">Закрити</button>
                </div>
                <div class="mob-sheet-grid">
                    <a id="mob-admin-link" class="mob-sheet-link accent ${act('admin.html')}" href="admin.html" style="display:${isAdmin ? 'flex' : 'none'};"><span>Адмінка</span><span class="count-pill adm-new-cnt">0</span></a>
                    <a class="mob-sheet-link ${act('settings.html')}" href="settings.html"><span>Налаштування</span><span>⚙</span></a>
                    <a class="mob-sheet-link ${act('tasks.html')}" href="tasks.html"><span>План розвитку</span><span>→</span></a>
                    <a class="mob-sheet-link ${act('calc.html')}" href="calc.html"><span>Калькулятор</span><span>→</span></a>
                    <a class="mob-sheet-link ${act('map.html')}" href="map.html"><span>Карта</span><span>→</span></a>
                    ${uid ? `<button type="button" class="mob-sheet-link" style="cursor:pointer;" onclick="toggleMobileSheet(false);toggleProfileModal();"><span>Профіль</span><span>→</span></button>` : `<a class="mob-sheet-link accent" href="login.html"><span>Увійти / Реєстрація</span><span>→</span></a>`}
                </div>
            </div>
        `;
        document.body.appendChild(sh);
    }

    if (!document.getElementById('profile-modal')) {
        const m = document.createElement('div');
        m.id = 'profile-modal';
        m.className = 'modal-bg';
        m.addEventListener('click', (e) => { if (e.target === m) toggleProfileModal(); });
        m.innerHTML = `
            <div class="modal-panel">
                <div class="modal-top">
                    <h3>Профіль</h3>
                    <button class="btn btn-outline btn-sm" onclick="toggleProfileModal()">Закрити</button>
                </div>
                <div style="padding:10px 12px;background:var(--surface-soft);border:1px solid var(--border);border-radius:8px;margin-bottom:14px;font-size:13px;">
                    <div><strong>Email:</strong> <span id="pm-email"></span></div>
                    <div style="margin-top:4px;"><strong>Статус:</strong> <span id="pm-role" class="pill pill-gray"></span></div>
                </div>
                <div id="pm-badges-wrap" style="margin-bottom:12px;"></div>
                <label class="label">Ім'я</label>
                <input type="text" id="pm-name" class="input">
                <label class="label">Телефон (+380XXXXXXXXX)</label>
                <input type="tel" id="pm-phone" class="input" placeholder="+380991234567" maxlength="19">
                <div id="pm-phone-err" class="field-error"></div>
                <button class="btn btn-dark btn-full" style="margin-bottom:8px;" onclick="saveProfileModal()">Зберегти</button>
                <a class="btn btn-outline btn-full" style="margin-bottom:8px;" href="settings.html">Налаштування сайту</a>
                <button class="btn btn-danger btn-full" onclick="logout()">Вийти</button>
            </div>`;
        document.body.appendChild(m);
    }

    document.addEventListener('click', (e) => {
        const wrap = document.getElementById('nav-more-wrap');
        if (wrap && !wrap.contains(e.target)) wrap.classList.remove('open');
    });

    if (!document.getElementById('cmdk-script')) {
        const s = document.createElement('script');
        s.id = 'cmdk-script';
        s.src = 'js/command-palette.js';
        s.defer = true;
        document.body.appendChild(s);
    }
    if (uid) { syncSessionAccess(); syncLivePresence(); setInterval(syncLivePresence, 45000); }
}

function toggleMoreMenu(e) {
    if (e) e.stopPropagation();
    const wrap = document.getElementById('nav-more-wrap');
    if (wrap) wrap.classList.toggle('open');
}

function toggleMobileSheet(force) {
    const sh = document.getElementById('mob-sheet-bg');
    if (!sh) return;
    if (typeof force === 'boolean') sh.classList.toggle('open', force);
    else sh.classList.toggle('open');
}

function toggleProfileModal() {
    const m = document.getElementById('profile-modal');
    if (!m) return;
    m.classList.toggle('open');
    if (m.classList.contains('open')) {
        document.getElementById('pm-name').value = localStorage.getItem('myUsername') || '';
        document.getElementById('pm-phone').value = localStorage.getItem('myPhone') || '';
        document.getElementById('pm-email').textContent = localStorage.getItem('myEmail') || '';
        document.getElementById('pm-role').textContent = localStorage.getItem('myRole') || 'User';
        document.getElementById('pm-phone-err').classList.remove('visible');
        renderProfileBadges();
    }
}

async function saveProfileModal() {
    const uid = AppState.userId();
    const username = document.getElementById('pm-name').value.trim();
    const phone = document.getElementById('pm-phone').value.trim();
    const errEl = document.getElementById('pm-phone-err');
    errEl.classList.remove('visible');

    if (!username) return showToast("Вкажіть ім'я", 'warning');
    if (phone) {
        const chk = validateUaPhone(phone);
        if (!chk.ok) { errEl.textContent = chk.error; errEl.classList.add('visible'); return; }
    }

    const res = await apiFetch(`/api/auth/profile/${uid}`, {
        method: 'PUT', headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ username, phone })
    });
    const d = await res.json();
    if (res.ok) {
        localStorage.setItem('myUsername', d.username);
        localStorage.setItem('myPhone', d.phone || '');
        syncSessionAccess();
        showToast('Профіль оновлено', 'success');
        toggleProfileModal();
    } else {
        errEl.textContent = d.message || 'Помилка збереження';
        errEl.classList.add('visible');
    }
}

function refreshCartBadge() {}

document.addEventListener('DOMContentLoaded', injectHeader);


// Global frontend error catcher (max 3 reports per page load, deduplicated on server)
(() => {
    let sentCount = 0;
    function sendClientErr(msg, src, line) {
        if (sentCount >= 3 || !msg) return;
        const text = String(msg);
        if (text.includes('ResizeObserver loop') || text === 'Script error.') return;
        sentCount++;
        fetch('/api/diagnostics/client-error', {
            method: 'POST',
            credentials: 'same-origin',
            keepalive: true,
            headers: { 'Content-Type': 'application/json' },
            body: JSON.stringify({
                page: location.pathname.split('/').pop() || 'index.html',
                message: text.slice(0, 260),
                source: String(src || '').slice(0, 140),
                line: Number(line) || 0
            })
        }).catch(() => {});
    }
    window.addEventListener('error', (ev) => {
        if (ev?.message) sendClientErr(ev.message, ev.filename, ev.lineno);
    });
    window.addEventListener('unhandledrejection', (ev) => {
        const reason = String(ev?.reason?.message || ev?.reason || '');
        if (!reason || reason.includes('ViewTransition') || reason.includes('Transition was aborted')) return;
        sendClientErr('UnhandledPromise: ' + reason, '', 0);
    });
})();


function renderProfileBadges() {
    const box = document.getElementById('pm-badges-wrap');
    if (!box) return;
    let badges = window._terasaProfile?.badges;
    if (!Array.isArray(badges)) {
        try { badges = JSON.parse(localStorage.getItem('myBadgesJson') || '[]'); } catch { badges = []; }
    }
    if (!badges.length) { box.innerHTML = ''; return; }
    const earned = badges.filter(b => b.earned).length;
    box.innerHTML = `
        <div style="font-size:12px;font-weight:700;color:var(--muted);margin-bottom:6px;">Досягнення (${earned}/${badges.length})</div>
        <div class="badges-strip" style="margin:0;">
            ${badges.map(b => `
                <span class="badge-chip tone-${escapeHtml(b.tone || 'gray')} ${b.earned ? '' : 'locked'}" title="${escapeHtml(b.description)}${b.earned ? ' (Отримано!)' : ` (${b.current}/${b.target})`}">
                    <span>${escapeHtml(b.icon)}</span>
                    <span>${escapeHtml(b.title)}</span>
                    ${!b.earned ? `<span style="font-size:10.5px;opacity:0.8;">${b.current}/${b.target}</span>` : ''}
                </span>`).join('')}
        </div>`;
}

async function syncLivePresence() {
    try {
        const res = await fetch('/api/watchparty/presence', { credentials: 'same-origin' });
        if (!res.ok) return null;
        const p = await res.json();
        window._terasaPresence = p;

        const pill = document.getElementById('nav-live-pill');
        const cnt = document.getElementById('nav-live-cnt');
        if (pill && cnt) {
            const active = (p.totalViewers || 0) > 0;
            pill.classList.toggle('visible', active);
            cnt.textContent = String(p.totalViewers || 0);
        }
        window.dispatchEvent(new CustomEvent('terasa:presence', { detail: p }));
        return p;
    } catch { return null; }
}
