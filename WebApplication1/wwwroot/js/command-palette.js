// @ts-nocheck
// Terasa v19 — Global Command Palette (Ctrl + K / Cmd + K)
(() => {
    let itemsFlat = [];
    let activeIndex = 0;
    let searchTimer = null;
    let remoteData = null;

    function buildStaticCommands() {
        const isAdmin = AppState.isAdmin();
        const can3D = AppState.canBuilder3D();
        const isDark = getTerasaSettings().theme === 'dark';

        const nav = [
            { group: 'Навігація', icon: '🏠', title: 'Головна', sub: 'Огляд платформи Terasa', url: 'menu.html' },
            { group: 'Навігація', icon: '🎬', title: 'Кінозал', sub: 'Каталог фільмів, озвучки та субтитри', url: 'cinema.html' },
            { group: 'Навігація', icon: '🍿', title: 'Watch Together (Разом)', sub: 'Спільний перегляд, голос, Movie Tinder', url: 'watch.html' },
            { group: 'Навігація', icon: '🧩', title: 'Моди для ігор', sub: 'Архіви модів з перевіркою на віруси', url: 'mods.html' },
            { group: 'Навігація', icon: '⚙', title: 'Налаштування сайту', sub: 'Тема, мікрофон, зміна пароля', url: 'settings.html' },
            { group: 'Навігація', icon: '📋', title: 'План розвитку', sub: 'Виконані етапи та майбутні фішки', url: 'tasks.html' },
            { group: 'Навігація', icon: '🧮', title: 'Калькулятор', sub: 'Вага торта, форма, математика', url: 'calc.html' },
            { group: 'Навігація', icon: '🗺', title: 'Карта', sub: 'Зона доставки по Києву', url: 'map.html' }
        ];
        if (isAdmin) {
            nav.push({ group: 'Адміністрування', icon: '🛡', title: 'Адмін-панель', sub: 'Заявки, фото, Feature Flags, Audit Log', url: 'admin.html' });
        }

        const actions = [
            {
                group: 'Швидкі дії',
                icon: isDark ? '☀️' : '🌙',
                title: isDark ? 'Увімкнути світлу тему' : 'Увімкнути темну тему',
                sub: 'Миттєво змінити оформлення сайту',
                action: () => {
                    const next = getTerasaSettings().theme === 'dark' ? 'light' : 'dark';
                    saveTerasaSettings({ theme: next });
                    showToast(next === 'dark' ? 'Темну тему увімкнено' : 'Світлу тему увімкнено', 'success');
                }
            },
            {
                group: 'Швидкі дії',
                icon: '🍓',
                title: 'Підібрати начинку для торта',
                sub: 'Відкрити дегустаційну карту смаків',
                url: 'market.html#flavors'
            }
        ];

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
            <div class="cmdk-panel" role="dialog" aria-modal="true" aria-label="Швидкий пошук">
                <div class="cmdk-head">
                    <svg width="17" height="17" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" style="color:var(--muted);flex-shrink:0;"><circle cx="11" cy="11" r="8"/><line x1="21" y1="21" x2="16.65" y2="16.65"/></svg>
                    <input type="text" id="cmdk-input" class="cmdk-input" placeholder="Пошук тортів, фільмів, модів, кімнат або сторінок..." autocomplete="off">
                    <span class="hdr-kbd">ESC</span>
                </div>
                <div id="cmdk-list" class="cmdk-list"></div>
                <div class="cmdk-foot">
                    <span>↑↓ вибір · Enter відкрити</span>
                    <span>Terasa Command Palette</span>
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
                if (itemsFlat.length) { activeIndex = (activeIndex + 1) % itemsFlat.length; highlightActive(); }
            } else if (e.key === 'ArrowUp') {
                e.preventDefault();
                if (itemsFlat.length) { activeIndex = (activeIndex - 1 + itemsFlat.length) % itemsFlat.length; highlightActive(); }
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

    async function fetchRemoteSearch(q) {
        try {
            const res = await apiFetch(`/api/search?q=${encodeURIComponent((q || '').trim())}`);
            if (!res.ok) return;
            const d = await res.json();
            remoteData = d.overview ? { ...(d.data || {}), rooms: d.rooms || [] } : d;
            renderPalette(document.getElementById('cmdk-input')?.value || '');
        } catch { }
    }

    function renderPalette(rawQuery) {
        const q = (rawQuery || '').trim().toLowerCase();
        const statics = buildStaticCommands().filter(c =>
            !q || c.title.toLowerCase().includes(q) || c.sub.toLowerCase().includes(q) || c.group.toLowerCase().includes(q)
        );

        const dynamic = [];
        if (remoteData) {
            (remoteData.rooms || []).forEach(r => {
                dynamic.push({
                    group: 'Активні кімнати Watch Together',
                    icon: '🔴',
                    title: `${r.name} (${r.code})`,
                    sub: `${r.videoTitle || ''} • Глядачів: ${r.participantsCount || 0}`,
                    url: `watch.html?room=${encodeURIComponent(r.code)}`
                });
            });
            (remoteData.cakes || []).forEach(c => {
                dynamic.push({ group: 'Портфоліо тортів', img: c.imageUrl, icon: '🎂', title: c.title, sub: c.subtitle || '', url: c.url });
            });
            (remoteData.movies || []).forEach(m => {
                dynamic.push({ group: 'Кінозал', img: m.imageUrl, icon: '🎬', title: m.title, sub: m.subtitle || '', url: m.url });
            });
            (remoteData.mods || []).forEach(m => {
                dynamic.push({ group: 'Моди ігор', img: m.imageUrl, icon: '🧩', title: m.title, sub: m.subtitle || '', url: m.url });
            });
        }

        const combined = q ? [...dynamic, ...statics] : [...statics.slice(0, 7), ...dynamic.slice(0, 8)];
        itemsFlat = combined;
        if (activeIndex >= itemsFlat.length) activeIndex = 0;

        const listEl = document.getElementById('cmdk-list');
        if (!listEl) return;
        if (!itemsFlat.length) {
            listEl.innerHTML = '<div style="padding:26px;text-align:center;color:var(--muted);font-size:13.5px;">Нічого не знайдено</div>';
            return;
        }

        let html = '';
        let lastGroup = '';
        itemsFlat.forEach((it, idx) => {
            if (it.group !== lastGroup) {
                lastGroup = it.group;
                html += `<div class="cmdk-group">${escapeHtml(lastGroup)}</div>`;
            }
            const thumb = it.img && (it.img.startsWith('http') || it.img.startsWith('/uploads/'))
                ? `<img class="cmdk-thumb" src="${escapeHtml(it.img)}" alt="">`
                : `<span class="cmdk-thumb">${it.icon || '→'}</span>`;
            html += `
                <button type="button" class="cmdk-item ${idx === activeIndex ? 'active' : ''}" data-cidx="${idx}">
                    <div class="cmdk-item-left">
                        ${thumb}
                        <div style="min-width:0;">
                            <div class="cmdk-title">${escapeHtml(it.title)}</div>
                            <div class="cmdk-sub">${escapeHtml(it.sub || '')}</div>
                        </div>
                    </div>
                    <span style="font-size:12px;color:var(--muted);">↵</span>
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
        const bg = document.getElementById('cmdk-bg');
        if (bg) bg.classList.remove('open');
    };

    document.addEventListener('keydown', (e) => {
        if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === 'k') {
            e.preventDefault();
            const bg = document.getElementById('cmdk-bg');
            if (bg && bg.classList.contains('open')) window.closeCommandPalette();
            else window.openCommandPalette();
        }
    });
})();
