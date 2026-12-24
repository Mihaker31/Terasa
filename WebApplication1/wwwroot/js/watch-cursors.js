// @ts-nocheck
// Terasa Watch Together — Live Collaborative Cursors, Click Ping, Laser Telestrator, Room Polls, Auto-Drift & Hotkeys

let cursorsEnabled = true;
let pointerModeActive = false;
let shiftTempPointer = false;
const remoteCursors = {}; // connectionId -> { el, hideTimer }
let lastCursorSentAt = 0;

// Matches WatchPartyHub.cs CursorPalette so local & remote colors stay consistent
const LOCAL_CURSOR_PALETTE = [
    '#f43f5e', '#38bdf8', '#22c55e', '#f59e0b',
    '#a855f7', '#ec4899', '#14b8a6', '#fb7185'
];

const SAFE_HEX_RE = /^#[0-9a-fA-F]{6}$/;

let customLaserColor = null;
try {
    const saved = localStorage.getItem('terasa_laser_color');
    if (saved && SAFE_HEX_RE.test(saved)) customLaserColor = saved;
} catch { }

function safeColor(hex, fallback) {
    return (typeof hex === 'string' && SAFE_HEX_RE.test(hex.trim())) ? hex.trim() : fallback;
}

function getMyCursorColor() {
    const id = parseInt(typeof uid !== 'undefined' ? uid : '0', 10) || 0;
    return LOCAL_CURSOR_PALETTE[Math.abs(id) % LOCAL_CURSOR_PALETTE.length];
}

function getActiveLaserColor() {
    return customLaserColor || getMyCursorColor();
}

function syncLaserSwatchesUI() {
    const active = getActiveLaserColor().toLowerCase();
    document.querySelectorAll('#laser-swatches .laser-swatch').forEach(btn => {
        btn.classList.toggle('active', (btn.dataset.color || '').toLowerCase() === active);
    });
}

window.setLaserColor = (hex) => {
    if (!hex || !SAFE_HEX_RE.test(hex)) return;
    customLaserColor = hex;
    try { localStorage.setItem('terasa_laser_color', hex); } catch { }
    syncLaserSwatchesUI();
};

// Laser Telestrator state
const laserStrokes = []; // { x1, y1, x2, y2, color, createdAt }
let laserDrawing = false;
let laserLastPt = null;
let laserLastSentPt = null;
let laserRafId = null;
let lastDrawSentAt = 0;
let activeRoomPoll = null;
let driftHeartbeatTimer = null;

function wipeLaserCanvasNow() {
    laserStrokes.length = 0;
    if (laserRafId) {
        cancelAnimationFrame(laserRafId);
        laserRafId = null;
    }
    const canvas = document.getElementById('laser-canvas');
    if (canvas) {
        const ctx = canvas.getContext('2d');
        if (ctx) ctx.clearRect(0, 0, canvas.width, canvas.height);
    }
    updateCursorToolbarButtons();
}

window.clearRoomDrawings = () => {
    wipeLaserCanvasNow();
    if (conn && currentRoom && conn.state === 'Connected') {
        conn.invoke('ClearDrawings', currentRoom.code).catch(() => {});
    }
};

window.handleRemoteDrawCleared = (data) => {
    wipeLaserCanvasNow();
    const myConnId = conn?.connectionId || '';
    const who = data?.actor || data?.username || '';
    if (data && data.connectionId && data.connectionId !== myConnId && who) {
        showToast(`🧹 ${who} очистив малюнок`, 'info');
    }
};

function isPointerOverlayInteractive() {
    return pointerModeActive || shiftTempPointer;
}

function updateCursorToolbarButtons() {
    const cBtn = document.getElementById('btn-cursors');
    if (cBtn) {
        cBtn.style.borderColor = cursorsEnabled ? '#38bdf8' : '';
        cBtn.style.color = cursorsEnabled ? '#bae6fd' : '';
        cBtn.textContent = cursorsEnabled ? '🖱 Курсори: ВКЛ' : '🖱 Курсори: ВИМК';
    }
    const pBtn = document.getElementById('btn-pointer-mode');
    if (pBtn) {
        const on = isPointerOverlayInteractive();
        pBtn.style.borderColor = on ? '#f43f5e' : '';
        pBtn.style.background = on ? 'rgba(244,63,94,0.22)' : '';
        pBtn.style.color = on ? '#fecdd3' : '';
        pBtn.textContent = on ? '🎯 Вказівник: АКТИВНИЙ' : '🎯 Вказівник / Малювати';
    }
    const canvas = document.getElementById('laser-canvas');
    if (canvas) {
        const interactive = isPointerOverlayInteractive();
        canvas.classList.toggle('interactive', interactive);
        canvas.style.touchAction = interactive ? 'none' : '';
    }
    const tools = document.getElementById('laser-tools');
    if (tools) {
        tools.classList.toggle('open', isPointerOverlayInteractive() || laserStrokes.length > 0);
    }
    const swatches = document.getElementById('laser-swatches');
    if (swatches) {
        swatches.style.display = isPointerOverlayInteractive() ? 'inline-flex' : 'none';
    }
    syncLaserSwatchesUI();
}

window.toggleCursorsVisibility = () => {
    cursorsEnabled = !cursorsEnabled;
    const layer = document.getElementById('cursors-layer');
    if (layer) layer.style.display = cursorsEnabled ? 'block' : 'none';
    if (!cursorsEnabled && conn && currentRoom && conn.state === 'Connected') {
        conn.invoke('SendCursor', currentRoom.code, 0, 0, false).catch(() => {});
    }
    updateCursorToolbarButtons();
    showToast(cursorsEnabled ? 'Спільні курсори увімкнено' : 'Спільні курсори приховано', 'info');
};

window.togglePointerMode = () => {
    pointerModeActive = !pointerModeActive;
    if (!pointerModeActive) laserDrawing = false;
    updateCursorToolbarButtons();
    if (pointerModeActive) {
        showToast('Режим вказівника: водіть поверх відео, клік — пінг, затисніть ЛКМ — малювати (P щоб вимкнути)', 'info');
    }
};

function getNormalizedVideoPos(ev) {
    const box = document.getElementById('video-box');
    if (!box) return null;
    const r = box.getBoundingClientRect();
    if (r.width <= 0 || r.height <= 0) return null;
    const x = (ev.clientX - r.left) / r.width;
    const y = (ev.clientY - r.top) / r.height;
    return {
        x: Math.max(0, Math.min(1, x)),
        y: Math.max(0, Math.min(1, y)),
        inside: x >= 0 && x <= 1 && y >= 0 && y <= 1
    };
}

function emitCursorPosition(x, y, visible) {
    if (!cursorsEnabled || !conn || !currentRoom || conn.state !== 'Connected') return;
    const now = performance.now();
    if (visible && now - lastCursorSentAt < 45) return;
    lastCursorSentAt = now;
    conn.invoke('SendCursor', currentRoom.code, x, y, visible).catch(() => {});
}

window.handleRemoteCursorMoved = (data) => {
    if (!cursorsEnabled || !data || !data.connectionId) return;
    const layer = document.getElementById('cursors-layer');
    if (!layer) return;

    if (!data.visible) {
        window.handleRemoteCursorLeft(data.connectionId);
        return;
    }

    let entry = remoteCursors[data.connectionId];
    if (!entry) {
        const el = document.createElement('div');
        el.className = 'remote-cursor';
        const color = safeColor(data.color, '#38bdf8');
        el.innerHTML = `
            <svg width="20" height="20" viewBox="0 0 24 24" fill="${color}" stroke="#09090d" stroke-width="1.8" style="filter:drop-shadow(0 2px 4px rgba(0,0,0,0.65));">
                <path d="M4 2l16 10-7.2 1.8L10 21z"/>
            </svg>
            <span class="remote-cursor-tag" style="background:${color};">${escapeHtml(data.username || 'Глядач')}</span>`;
        layer.appendChild(el);
        entry = { el, hideTimer: null };
        remoteCursors[data.connectionId] = entry;
    }

    const nx = Math.max(0, Math.min(1, Number(data.x) || 0));
    const ny = Math.max(0, Math.min(1, Number(data.y) || 0));
    entry.el.style.left = `${(nx * 100).toFixed(2)}%`;
    entry.el.style.top = `${(ny * 100).toFixed(2)}%`;
    entry.el.style.opacity = '1';

    clearTimeout(entry.hideTimer);
    entry.hideTimer = setTimeout(() => {
        if (entry.el) entry.el.style.opacity = '0';
    }, 4000);
};

window.handleRemoteCursorLeft = (connId) => {
    const entry = remoteCursors[connId];
    if (!entry) return;
    clearTimeout(entry.hideTimer);
    if (entry.el) entry.el.remove();
    delete remoteCursors[connId];
};

window.clearAllRemoteCursors = () => {
    Object.keys(remoteCursors).forEach(id => window.handleRemoteCursorLeft(id));
    pointerModeActive = false;
    shiftTempPointer = false;
    laserDrawing = false;
    laserLastPt = null;
    laserLastSentPt = null;
    wipeLaserCanvasNow();
};

window.handleRemoteCursorPing = (data) => {
    if (!cursorsEnabled || !data) return;
    const layer = document.getElementById('cursors-layer');
    if (!layer) return;

    const ping = document.createElement('div');
    ping.className = 'cursor-ping-ring';
    const color = safeColor(data.color, '#f43f5e');
    const nx = Math.max(0, Math.min(1, Number(data.x) || 0.5));
    const ny = Math.max(0, Math.min(1, Number(data.y) || 0.5));
    ping.style.left = `${(nx * 100).toFixed(2)}%`;
    ping.style.top = `${(ny * 100).toFixed(2)}%`;
    ping.style.borderColor = color;
    ping.innerHTML = `<span class="cursor-ping-lbl" style="background:${color};">${escapeHtml(data.username || '')}</span>`;
    layer.appendChild(ping);
    setTimeout(() => ping.remove(), 1150);
};

// ============================================================
// LASER TELESTRATOR CANVAS (Fading Glowing Lines Over Video)
// ============================================================
function resizeLaserCanvas() {
    const canvas = document.getElementById('laser-canvas');
    const box = document.getElementById('video-box');
    if (!canvas || !box) return;
    const w = Math.max(1, Math.round(box.clientWidth));
    const h = Math.max(1, Math.round(box.clientHeight));
    if (canvas.width !== w || canvas.height !== h) {
        canvas.width = w;
        canvas.height = h;
    }
}

function startLaserRenderLoop() {
    if (laserRafId) return;
    const step = () => {
        const canvas = document.getElementById('laser-canvas');
        if (!canvas) { laserRafId = null; return; }
        resizeLaserCanvas();
        const ctx = canvas.getContext('2d');
        if (!ctx) { laserRafId = null; return; }
        ctx.clearRect(0, 0, canvas.width, canvas.height);

        const now = performance.now();
        const ttl = 4200;
        let alive = 0;
        ctx.lineCap = 'round';
        ctx.lineJoin = 'round';

        for (let i = laserStrokes.length - 1; i >= 0; i--) {
            const s = laserStrokes[i];
            const age = now - s.createdAt;
            if (age >= ttl) {
                laserStrokes.splice(i, 1);
                continue;
            }
            alive++;
            const alpha = age > 2600 ? Math.max(0, 1 - (age - 2600) / (ttl - 2600)) : 1;
            ctx.save();
            ctx.globalAlpha = alpha;
            ctx.strokeStyle = s.color || '#f43f5e';
            ctx.shadowColor = s.color || '#f43f5e';
            ctx.shadowBlur = 10;
            ctx.lineWidth = 4;
            ctx.beginPath();
            ctx.moveTo(s.x1 * canvas.width, s.y1 * canvas.height);
            ctx.lineTo(s.x2 * canvas.width, s.y2 * canvas.height);
            ctx.stroke();
            ctx.restore();
        }

        if (alive > 0) {
            laserRafId = requestAnimationFrame(step);
        } else {
            laserRafId = null;
            updateCursorToolbarButtons();
        }
    };
    laserRafId = requestAnimationFrame(step);
}

window.handleRemoteDrawSegment = (seg) => {
    if (!cursorsEnabled || !seg) return;
    if (laserStrokes.length > 600) laserStrokes.splice(0, 100);
    laserStrokes.push({
        x1: Math.max(0, Math.min(1, Number(seg.x1) || 0)),
        y1: Math.max(0, Math.min(1, Number(seg.y1) || 0)),
        x2: Math.max(0, Math.min(1, Number(seg.x2) || 0)),
        y2: Math.max(0, Math.min(1, Number(seg.y2) || 0)),
        color: safeColor(seg.color, '#38bdf8'),
        createdAt: performance.now()
    });
    startLaserRenderLoop();
    updateCursorToolbarButtons();
};

function initCursorAndLaserListeners() {
    const box = document.getElementById('video-box');
    const canvas = document.getElementById('laser-canvas');
    if (!box || !canvas || box.dataset.cursorsBound) return;
    box.dataset.cursorsBound = '1';

    let pointerDownPos = null;
    let movedWhileDown = false;

    box.addEventListener('pointermove', (ev) => {
        const pt = getNormalizedVideoPos(ev);
        if (!pt || !pt.inside) return;
        emitCursorPosition(pt.x, pt.y, true);
    });

    box.addEventListener('pointerleave', () => {
        emitCursorPosition(0, 0, false);
        laserDrawing = false;
        laserLastPt = null;
        laserLastSentPt = null;
    });

    // Double-click anywhere on HTML5 video stage sends a quick ping
    box.addEventListener('dblclick', (ev) => {
        if (isPointerOverlayInteractive()) return;
        const pt = getNormalizedVideoPos(ev);
        if (pt && pt.inside && conn && currentRoom && conn.state === 'Connected') {
            conn.invoke('SendCursorPing', currentRoom.code, pt.x, pt.y).catch(() => {});
        }
    });

    // Interactive Laser/Pointer canvas (works over YouTube iframe too!)
    canvas.addEventListener('pointerdown', (ev) => {
        if (!isPointerOverlayInteractive()) return;
        ev.preventDefault();
        const pt = getNormalizedVideoPos(ev);
        if (!pt) return;
        laserDrawing = true;
        laserLastPt = pt;
        laserLastSentPt = pt;
        pointerDownPos = pt;
        movedWhileDown = false;
        try { canvas.setPointerCapture(ev.pointerId); } catch { }
    });

    canvas.addEventListener('pointermove', (ev) => {
        if (!isPointerOverlayInteractive()) return;
        const pt = getNormalizedVideoPos(ev);
        if (!pt || !pt.inside) return;
        emitCursorPosition(pt.x, pt.y, true);

        if (laserDrawing && laserLastPt) {
            const dist = Math.hypot(pt.x - laserLastPt.x, pt.y - laserLastPt.y);
            if (dist > 0.003) {
                movedWhileDown = true;
                const myColor = getActiveLaserColor();
                if (laserStrokes.length > 600) laserStrokes.splice(0, 100);
                laserStrokes.push({
                    x1: laserLastPt.x, y1: laserLastPt.y,
                    x2: pt.x, y2: pt.y,
                    color: myColor,
                    createdAt: performance.now()
                });
                startLaserRenderLoop();
                const now = performance.now();
                if (conn && currentRoom && conn.state === 'Connected' && laserLastSentPt && now - lastDrawSentAt > 28) {
                    lastDrawSentAt = now;
                    conn.invoke('SendDrawSegment', currentRoom.code, laserLastSentPt.x, laserLastSentPt.y, pt.x, pt.y, myColor).catch(() => {});
                    laserLastSentPt = pt;
                }
                laserLastPt = pt;
            }
        }
    });

    const finishPointer = (ev) => {
        if (!laserDrawing) return;
        laserDrawing = false;
        const pt = getNormalizedVideoPos(ev) || laserLastPt || pointerDownPos;
        if (movedWhileDown && pt && laserLastSentPt && conn && currentRoom && conn.state === 'Connected') {
            const rem = Math.hypot(pt.x - laserLastSentPt.x, pt.y - laserLastSentPt.y);
            if (rem > 0.002) {
                conn.invoke('SendDrawSegment', currentRoom.code, laserLastSentPt.x, laserLastSentPt.y, pt.x, pt.y, getActiveLaserColor()).catch(() => {});
            }
        } else if (!movedWhileDown && pt && conn && currentRoom && conn.state === 'Connected') {
            conn.invoke('SendCursorPing', currentRoom.code, pt.x, pt.y).catch(() => {});
        }
        laserLastPt = null;
        laserLastSentPt = null;
        pointerDownPos = null;
    };

    canvas.addEventListener('pointerup', finishPointer);
    canvas.addEventListener('pointercancel', finishPointer);

    // Hold Shift temporarily to point/draw over YouTube without toggling button!
    window.addEventListener('keydown', (e) => {
        if (e.key === 'Shift' && !shiftTempPointer && currentRoom && !hasOpenOverlayModal()) {
            const tag = (document.activeElement?.tagName || '').toLowerCase();
            if (tag === 'input' || tag === 'textarea' || tag === 'select') return;
            shiftTempPointer = true;
            updateCursorToolbarButtons();
        }
    });

    const releaseShiftOverlay = () => {
        if (shiftTempPointer) {
            shiftTempPointer = false;
            laserDrawing = false;
            laserLastPt = null;
            laserLastSentPt = null;
            updateCursorToolbarButtons();
        }
    };
    window.addEventListener('keyup', (e) => { if (e.key === 'Shift') releaseShiftOverlay(); });
    window.addEventListener('blur', releaseShiftOverlay);
}

// ============================================================
// HOST AUTO-DRIFT HEARTBEAT (KEEPS EVERYONE IN SYNC)
// ============================================================
window.startDriftHeartbeat = () => {
    if (driftHeartbeatTimer) clearInterval(driftHeartbeatTimer);
    driftHeartbeatTimer = setInterval(() => {
        if (!isHost || !conn || !currentRoom || conn.state !== 'Connected') return;
        let t = 0, r = 1, playing = false;
        if (ytPlayer && typeof ytPlayer.getCurrentTime === 'function') {
            t = ytPlayer.getCurrentTime() || 0;
            r = ytPlayer.getPlaybackRate ? (ytPlayer.getPlaybackRate() || 1) : 1;
            playing = !!(ytPlayer.getPlayerState && typeof YT !== 'undefined' && ytPlayer.getPlayerState() === YT.PlayerState.PLAYING);
        } else if (htmlVideo) {
            t = htmlVideo.currentTime || 0;
            r = htmlVideo.playbackRate || 1;
            playing = !htmlVideo.paused;
        } else {
            return;
        }
        if (playing) {
            conn.invoke('HostHeartbeat', currentRoom.code, t, r, true).catch(() => {});
        }
    }, 12000);
};

window.stopDriftHeartbeat = () => {
    if (driftHeartbeatTimer) { clearInterval(driftHeartbeatTimer); driftHeartbeatTimer = null; }
};

window.handleDriftCheck = (d) => {
    if (!d || isHost || isIgnoring()) return;

    // Compatible with both `positionSeconds` (v12 hub) and `timeSeconds` (v2 hub)
    const rawPos = Number.isFinite(d.positionSeconds) ? d.positionSeconds : Number(d.timeSeconds);
    if (!Number.isFinite(rawPos)) return;

    const rate = Number.isFinite(d.playbackRate) && d.playbackRate > 0 ? d.playbackRate : 1;
    let targetPos = rawPos;
    if (d.isPlaying !== false && Number.isFinite(d.sentAtUtcMs)) {
        const transitSec = Math.max(0, Math.min(2.5, (Date.now() - d.sentAtUtcMs) / 1000));
        targetPos += transitSec * rate;
    }

    if (ytPlayer && typeof ytPlayer.getCurrentTime === 'function') {
        const cur = ytPlayer.getCurrentTime() || 0;
        if (Math.abs(cur - targetPos) > 2.3) {
            suppressEvents(900);
            ytPlayer.seekTo(targetPos, true);
            lastYtTime = targetPos;
            lastYtStamp = Date.now();
        }
        if (typeof ytPlayer.setPlaybackRate === 'function' && typeof ytPlayer.getPlaybackRate === 'function') {
            if (Math.abs((ytPlayer.getPlaybackRate() || 1) - rate) > 0.05) {
                suppressEvents(500);
                ytPlayer.setPlaybackRate(rate);
            }
        }
    } else if (htmlVideo) {
        if (Math.abs(htmlVideo.currentTime - targetPos) > 2.2) {
            suppressEvents(900);
            htmlVideo.currentTime = targetPos;
        }
        if (Math.abs((htmlVideo.playbackRate || 1) - rate) > 0.05) {
            suppressEvents(500);
            htmlVideo.playbackRate = rate;
        }
    }
};

// ============================================================
// QUICK ROOM POLLS
// ============================================================
window.openPollModal = () => {
    if (!currentRoom) {
        showToast('Спочатку увійдіть у кімнату', 'warning');
        return;
    }
    const bg = document.getElementById('poll-bg');
    if (bg) bg.classList.add('open');
    setTimeout(() => document.getElementById('poll-q')?.focus(), 50);
};

window.closePollModal = () => {
    const bg = document.getElementById('poll-bg');
    if (bg) bg.classList.remove('open');
};

window.fillPollPreset = (q, opts) => {
    const pq = document.getElementById('poll-q'); if (pq) pq.value = q || '';
    const o1 = document.getElementById('poll-o1'); if (o1) o1.value = opts[0] || '';
    const o2 = document.getElementById('poll-o2'); if (o2) o2.value = opts[1] || '';
    const o3 = document.getElementById('poll-o3'); if (o3) o3.value = opts[2] || '';
};

window.submitNewPoll = () => {
    if (!conn || !currentRoom) return;
    const q = (document.getElementById('poll-q')?.value || '').trim();
    const opts = [
        (document.getElementById('poll-o1')?.value || '').trim(),
        (document.getElementById('poll-o2')?.value || '').trim(),
        (document.getElementById('poll-o3')?.value || '').trim()
    ].filter(Boolean);
    if (q.length < 2 || opts.length < 2) {
        return showToast('Введіть питання та мінімум 2 варіанти', 'warning');
    }
    conn.invoke('CreatePoll', currentRoom.code, q, opts).catch(() => {});
    window.closePollModal();
    ['poll-q', 'poll-o1', 'poll-o2', 'poll-o3'].forEach(id => {
        const el = document.getElementById(id);
        if (el) el.value = '';
    });
};

window.voteActivePoll = (idx) => {
    if (!conn || !currentRoom) return;
    conn.invoke('VotePoll', currentRoom.code, idx).catch(() => {});
};

window.closeActivePoll = () => {
    if (!conn || !currentRoom) return;
    conn.invoke('ClosePoll', currentRoom.code).catch(() => {});
};

window.renderRoomPoll = (poll) => {
    activeRoomPoll = poll || null;
    const box = document.getElementById('room-poll-box');
    if (!box) return;
    if (!poll) {
        box.style.display = 'none';
        box.innerHTML = '';
        return;
    }
    const myId = parseInt(uid, 10) || 0;
    const total = Math.max(0, Number(poll.totalVotes) || 0);
    const canClose = isHost || poll.authorUserId === myId;
    box.style.display = 'block';
    box.innerHTML = `
        <div style="display:flex;justify-content:space-between;align-items:center;gap:6px;margin-bottom:6px;">
            <strong style="font-size:12.5px;color:#f4f4f5;">📊 ${escapeHtml(poll.question)}</strong>
            ${canClose ? `<button type="button" class="d-btn-outline" style="padding:1px 6px;font-size:11px;flex-shrink:0;" onclick="closeActivePoll()" title="Закрити опитування">×</button>` : ''}
        </div>
        <div style="display:flex;flex-direction:column;gap:5px;">
            ${(poll.options || []).map(o => {
                const votes = Math.max(0, Number(o.votes) || 0);
                const pct = total > 0 ? Math.min(100, Math.round((votes / total) * 100)) : 0;
                const voted = Array.isArray(o.voters) && o.voters.includes(myId);
                return `
                    <button type="button" class="poll-opt-btn ${voted ? 'voted' : ''}" onclick="voteActivePoll(${o.index})">
                        <span class="poll-opt-fill" style="width:${pct}%;"></span>
                        <span style="position:relative;z-index:1;">${voted ? '✓ ' : ''}${escapeHtml(o.text)}</span>
                        <span style="position:relative;z-index:1;font-weight:700;font-size:11px;flex-shrink:0;">${votes} (${pct}%)</span>
                    </button>`;
            }).join('')}
        </div>`;
};

// ============================================================
// KEYBOARD SHORTCUTS IN WATCH ROOM (Layout-Independent via e.code)
// ============================================================
function hasOpenOverlayModal() {
    return !!document.querySelector('.modal-bg.open, #cmdk-bg.open, #mob-sheet-bg.open');
}

document.addEventListener('keydown', (e) => {
    if (!currentRoom) return;
    if (hasOpenOverlayModal()) return;

    const tag = (document.activeElement?.tagName || '').toLowerCase();
    if (tag === 'input' || tag === 'textarea' || tag === 'select' || document.activeElement?.isContentEditable) return;
    if (e.ctrlKey || e.metaKey || e.altKey) return;

    const code = e.code || '';
    const key = (e.key || '').toLowerCase();

    if (code === 'KeyC' || key === 'c') {
        e.preventDefault();
        window.toggleCursorsVisibility();
    } else if (code === 'KeyP' || key === 'p') {
        e.preventDefault();
        window.togglePointerMode();
    } else if ((code === 'KeyX' || key === 'x') && (isPointerOverlayInteractive() || laserStrokes.length > 0)) {
        e.preventDefault();
        window.clearRoomDrawings();
    } else if (code === 'KeyF' || key === 'f') {
        e.preventDefault();
        if (typeof toggleTheaterMode === 'function') toggleTheaterMode();
    } else if ((code === 'KeyM' || key === 'm') && inVoice) {
        e.preventDefault();
        if (typeof toggleVoiceMute === 'function') {
            Promise.resolve(toggleVoiceMute()).then(() => {
                if (typeof window.syncPipMicButton === 'function') window.syncPipMicButton();
            });
        }
    } else if ((code === 'Space' || code === 'KeyK' || key === 'k') && canControlPlayer()) {
        e.preventDefault();
        if (ytPlayer && typeof ytPlayer.getPlayerState === 'function') {
            const st = ytPlayer.getPlayerState();
            if (typeof YT !== 'undefined' && st === YT.PlayerState.PLAYING) ytPlayer.pauseVideo();
            else ytPlayer.playVideo();
        } else if (htmlVideo) {
            if (htmlVideo.paused) htmlVideo.play().catch(() => {});
            else htmlVideo.pause();
        }
    } else if ((e.key === 'ArrowLeft' || e.key === 'ArrowRight') && canControlPlayer()) {
        e.preventDefault();
        const delta = e.key === 'ArrowRight' ? 5 : -5;
        if (ytPlayer && typeof ytPlayer.getCurrentTime === 'function') {
            const next = Math.max(0, (ytPlayer.getCurrentTime() || 0) + delta);
            const r = ytPlayer.getPlaybackRate ? (ytPlayer.getPlaybackRate() || 1) : 1;
            ytPlayer.seekTo(next, true);
            lastYtTime = next;
            lastYtStamp = Date.now();
            if (conn) conn.invoke('SyncPlayback', currentRoom.code, 'seek', next, r).catch(() => {});
        } else if (htmlVideo) {
            const next = Math.max(0, (htmlVideo.currentTime || 0) + delta);
            htmlVideo.currentTime = next;
            if (conn) conn.invoke('SyncPlayback', currentRoom.code, 'seek', next, htmlVideo.playbackRate || 1).catch(() => {});
        }
    }
});

document.addEventListener('DOMContentLoaded', () => {
    initCursorAndLaserListeners();
    updateCursorToolbarButtons();
});
