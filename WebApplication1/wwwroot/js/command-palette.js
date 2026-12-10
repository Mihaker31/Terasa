// @ts-nocheck
// Terasa Hub — Global Command Palette (Ctrl + K / Cmd + K)
(() => {
    let itemsFlat = [];
    let activeIndex = 0;
    let searchTimer = null;
    let searchAbort = null;
    let searchSeq = 0;
    let isLoadingRemote = false;
    let remoteData = null;

    function extractRoomCodeQuery(raw) {
        const text = String(raw || '').trim();
        if (!text) return '';
        const m = text.match(/[?&]room=([A-Za-z0-9]{4,10})/i);
        if (m) return m[1].toUpperCase();
        if (/^[A-Za-z0-9]{4,10}$/.test(text) && /\d/.test(text)) {
            return text.toUpperCase();
        }
        return '';
    }

    function buildStaticCommands() {
        const isAdmin = AppState.isAdmin();
        const isLoggedIn = AppState.isLoggedIn();
        const isDark = getTerasaSettings().theme === 'dark';

        const nav = [
            { group: 'Навігація', icon: '🏠', title: 'Головна', sub: 'Огляд платформи Terasa та активні кімнати', url: 'menu.html' },
            { group: 'Навігація', icon: '🍿', title: 'Watch Together (Разом)', sub: 'Спільний перегляд, голосовий чат, черга та рулетка', url: 'watch.html' },
            { group: 'Навігація', icon: '🎬', title: 'Кінозал', sub: 'Каталог фільмів, озвучки, субтитри та таймкоди', url: 'cinema.html' },
            { group: 'Навігація', icon: '🧩', title: 'Моди для ігор', sub: 'Каталог модифікацій із перевіркою безпеки та SHA-256', url: 'mods.html' },
            { group: 'Навігація', icon: '⚙', title: 'Налаштування', sub: 'Тема, мова, тест мікрофона та профіль', url: 'settings.html' }
        ];

        if (isAdmin) {
            nav.push({
                group: 'Адміністрування',
                icon: '🛡',
                title: 'Адмін-панель',
                sub: 'Кінозал, моди, користувачі, DDoS, бекапи та TURN',
                url: 'admin.html'
            });
            nav.push({
                group: 'Адміністрування',
                icon: '📋',
                title: 'План розвитку',
                sub: 'Задачі, прогрес та наступні оновлення Terasa',
                url: 'tasks.html'
            });
        }

        const actions = [
            {
                group: 'Швидкі дії',
                icon: '🎙',
                title: 'Перевірити мікрофон і голос',
                sub: 'Відкрити тест мікрофона та вибір пристрою',
                url: 'settings.html'
            },
            {
                group: 'Швидкі дії',
                icon: isDark ? '☀️' : '🌙',
                title: isDark ? 'Увімкнути світлу тему (службові сторінки)' : 'Увімкнути темну тему',
                sub: 'Миттєво змінити локальну тему оформлення',
                action: () => {
                    const next = getTerasaSettings().theme === 'dark' ? 'light' : 'dark';
                    saveTerasaSettings({ theme: next });
                    showToast(next === 'dark' ? 'Темну тему увімкнено' : 'Світлу тему увімкнено', 'success');
                }
            }
        ];

        if (isLoggedIn) {
            actions.push({
                group: 'Швидкі дії',
                icon: '👤',
                title: 'Відкрити мій профіль',
                sub: 'Досягнення, ім’я, телефон та вихід з акаунта',
                action: () => {
                    if (typeof toggleProfileModal === 'function') toggleProfileModal(true);
                    else window.location.href = 'settings.html';
                }
            });
        } else {
            actions.push({
                group: 'Швидкі дії',
                icon: '🔑',
                title: 'Увійти або створити акаунт',
                sub: 'Синхронізація Кінозалу, відгуки та публікація модів',
                url: typeof getLoginHref === 'function' ? getLoginHref() : 'login.html'
            });
        }

        return [...nav, ...actions];
    }

    function ensurePaletteModal() {
        let bg = document.getElementById('cmdk-bg');
        if (bg) return bg;

        bg = document.createElement('div');
        bg.id = 'cmdk-bg';
        bg.className = 'cmdk-bg';
        bg.addEventListener('click', (e) => { if (e.target === bg) closeCommandPalette(); });
        bg.innerHTML = `
            <div class="cmdk-panel" role="dialog" aria-modal="true" aria-label="Швидкий пошук Terasa">
                <div class="cmdk-head">
                    <svg width="17" height="17" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" style="color:var(--muted);flex-shrink:0;" aria-hidden="true"><circle cx="11" cy="11" r="8"/><line x1="21" y1="21" x2="16.65" y2="16.65"/></svg>
                    <input type="text" id="cmdk-input" class="cmdk-input" placeholder="Пошук фільмів, модів, кімнат, коду кімнати або дій..." autocomplete="off" spellcheck="false">
                    <button type="button" class="hdr-kbd" style="cursor:pointer;" onclick="closeCommandPalette()" title="Закрити (ESC)">ESC</button>
                </div>
                <div id="cmdk-list" class="cmdk-list" role="listbox"></div>
                <div class="cmdk-foot">
                    <span>↑↓ вибір · Enter відкрити</span>
                    <span id="cmdk-status">Terasa · Ctrl+K</span>
                </div>
            </div>`;
        document.body.appendChild(bg);

        const inp = document.getElementById('cmdk-input');
        inp.addEventListener('input', () => {
            activeIndex = 0;
            renderPalette(inp.value);
            clearTimeout(searchTimer);
            searchTimer = setTimeout(() => fetchRemoteSearch(inp.value), 160);
        });
        inp.addEventListener('keydown', (e) => {
            if (e.key === 'ArrowDown') {
                e.preventDefault();
                if (itemsFlat.length) {
                    activeIndex = (activeIndex + 1) % itemsFlat.length;
                    highlightActive(true);
                }
            } else if (e.key === 'ArrowUp') {
                e.preventDefault();
                if (itemsFlat.length) {
                    activeIndex = (activeIndex - 1 + itemsFlat.length) % itemsFlat.length;
                    highlightActive(true);
                }
            } else if (e.key === 'Enter') {
                e.preventDefault();
                runItem(activeIndex);
            } else if (e.key === 'Escape') {
                e.preventDefault();
                closeCommandPalette();
            }
        });
        return bg;
    }

    function setPaletteStatus(text) {
        const el = document.getElementById('cmdk-status');
        if (el) el.textContent = text;
    }

    async function fetchRemoteSearch(q) {
        const mySeq = ++searchSeq;
        if (searchAbort) {
            try { searchAbort.abort(); } catch { }
        }
        searchAbort = new AbortController();
        const timer = setTimeout(() => {
            try { searchAbort?.abort(); } catch { }
        }, 5000);

        isLoadingRemote = true;
        setPaletteStatus('Пошук...');

        try {
            const res = await apiFetch(`/api/search?q=${encodeURIComponent((q || '').trim())}`, {
                signal: searchAbort.signal
            });
            clearTimeout(timer);
            if (mySeq !== searchSeq || !res.ok) return;

            const d = await res.json();
            remoteData = d.overview ? { ...(d.data || {}), rooms: d.rooms || [] } : d;
            renderPalette(document.getElementById('cmdk-input')?.value || '');
            setPaletteStatus('Terasa · Ctrl+K');
        } catch (err) {
            clearTimeout(timer);
            if (mySeq !== searchSeq) return;
            if (err?.name !== 'AbortError') {
                setPaletteStatus('Локальний режим');
            }
        } finally {
            if (mySeq === searchSeq) {
                isLoadingRemote = false;
            }
        }
    }

    function renderPalette(rawQuery) {
        const q = (rawQuery || '').trim().toLowerCase();
        const statics = buildStaticCommands().filter(c =>
            !q ||
            c.title.toLowerCase().includes(q) ||
            c.sub.toLowerCase().includes(q) ||
            c.group.toLowerCase().includes(q)
        );

        const quickRoomCode = extractRoomCodeQuery(rawQuery);
        const directRoomItems = quickRoomCode ? [{
            group: 'Швидкий вхід за кодом',
            icon: '🍿',
            title: `Приєднатися до кімнати ${quickRoomCode}`,
            sub: 'Перейти одразу в Watch Together за цим кодом',
            url: `watch.html?room=${encodeURIComponent(quickRoomCode)}`
        }] : [];

        const dynamic = [];
        if (remoteData) {
            (remoteData.rooms || []).forEach(r => {
                if (!r?.code) return;
                dynamic.push({
                    group: 'Активні кімнати Watch Together',
                    icon: '🔴',
                    title: `${r.name || 'Кімната'} (${r.code})`,
                    sub: `${r.videoTitle || 'Відео'} • Глядачів: ${r.participantsCount || 0}`,
                    url: `watch.html?room=${encodeURIComponent(r.code)}`
                });
            });
            (remoteData.movies || []).forEach(m => {
                dynamic.push({
                    group: 'Кінозал',
                    img: m.imageUrl,
                    icon: '🎬',
                    title: m.title,
                    sub: m.subtitle || '',
                    url: m.url
                });
            });
            (remoteData.mods || []).forEach(m => {
                dynamic.push({
                    group: 'Моди ігор',
                    img: m.imageUrl,
                    icon: '🧩',
                    title: m.title,
                    sub: m.subtitle || '',
                    url: m.url
                });
            });
        }

        const combined = q
            ? [...directRoomItems, ...dynamic, ...statics]
            : [...statics.slice(0, 7), ...dynamic.slice(0, 8)];

        itemsFlat = combined;
        if (activeIndex >= itemsFlat.length) activeIndex = 0;

        const listEl = document.getElementById('cmdk-list');
        if (!listEl) return;

        if (!itemsFlat.length) {
            listEl.innerHTML = `<div style="padding:26px;text-align:center;color:var(--muted);font-size:13.5px;">${isLoadingRemote ? '⏳ Пошук у каталозі...' : 'Нічого не знайдено'}</div>`;
            return;
        }

        let html = '';
        let lastGroup = '';
        itemsFlat.forEach((it, idx) => {
            if (it.group !== lastGroup) {
                lastGroup = it.group;
                html += `<div class="cmdk-group">${escapeHtml(lastGroup)}</div>`;
            }
            const hasValidImg = it.img && (it.img.startsWith('http://') || it.img.startsWith('https://') || it.img.startsWith('/uploads/'));
            const thumb = hasValidImg
                ? `<img class="cmdk-thumb" src="${escapeHtml(it.img)}" alt="" onerror="this.replaceWith(Object.assign(document.createElement('span'),{className:'cmdk-thumb',textContent:'${escapeJsArg(it.icon || '→')}'}))">`
                : `<span class="cmdk-thumb" aria-hidden="true">${escapeHtml(it.icon || '→')}</span>`;

            html += `
                <button type="button" class="cmdk-item ${idx === activeIndex ? 'active' : ''}" role="option" aria-selected="${idx === activeIndex}" data-cidx="${idx}">
                    <div class="cmdk-item-left">
                        ${thumb}
                        <div style="min-width:0;">
                            <div class="cmdk-title">${escapeHtml(it.title)}</div>
                            <div class="cmdk-sub">${escapeHtml(it.sub || '')}</div>
                        </div>
                    </div>
                    <span style="font-size:12px;color:var(--muted);flex-shrink:0;" aria-hidden="true">↵</span>
                </button>`;
        });

        listEl.innerHTML = html;
        listEl.querySelectorAll('.cmdk-item').forEach(btn => {
            btn.addEventListener('click', () => runItem(parseInt(btn.dataset.cidx, 10)));
            btn.addEventListener('mouseenter', () => {
                activeIndex = parseInt(btn.dataset.cidx, 10);
                highlightActive(false);
            });
        });
    }

    function highlightActive(scroll = true) {
        const listEl = document.getElementById('cmdk-list');
        if (!listEl) return;
        listEl.querySelectorAll('.cmdk-item').forEach((el, i) => {
            const on = i === activeIndex;
            el.classList.toggle('active', on);
            el.setAttribute('aria-selected', String(on));
            if (on && scroll) el.scrollIntoView({ block: 'nearest' });
        });
    }

    function runItem(idx) {
        const item = itemsFlat[idx];
        if (!item) return;
        closeCommandPalette();
        if (typeof item.action === 'function') item.action();
        else if (item.url) window.location.href = item.url;
    }

    window.openCommandPalette = () => {
        const bg = ensurePaletteModal();
        bg.classList.add('open');
        const inp = document.getElementById('cmdk-input');
        inp.value = '';
        activeIndex = 0;
        renderPalette('');
        fetchRemoteSearch('');
        setTimeout(() => inp.focus(), 30);
    };

    window.closeCommandPalette = () => {
        clearTimeout(searchTimer);
        if (searchAbort) {
            try { searchAbort.abort(); } catch { }
            searchAbort = null;
        }
        const bg = document.getElementById('cmdk-bg');
        if (bg) bg.classList.remove('open');
    };

    document.addEventListener('keydown', (e) => {
        const bg = document.getElementById('cmdk-bg');
        const isOpen = !!(bg && bg.classList.contains('open'));

        // Works on both Latin (K) and Ukrainian/Cyrillic (Л) keyboard layouts via e.code === 'KeyK'
        if ((e.ctrlKey || e.metaKey) && (e.code === 'KeyK' || (e.key && e.key.toLowerCase() === 'k'))) {
            e.preventDefault();
            if (isOpen) window.closeCommandPalette();
            else window.openCommandPalette();
            return;
        }

        if (isOpen && e.key === 'Escape') {
            e.preventDefault();
            window.closeCommandPalette();
        }
    });
})();
