// @ts-nocheck
// Terasa Watch Together — Auto-Ducking, Movie Tinder Roulette, Shared Moments & Summary Card

// AUTO-DUCKING ENGINE (Whisper Mode — Smooth Volume Lowering)
// ============================================================
function toggleAutoDucking() {
    autoDuckEnabled = !autoDuckEnabled;
    saveTerasaSettings({ autoDucking: autoDuckEnabled });
    if (!autoDuckEnabled) restoreDuckingImmediate();
    updateVoiceButtons();
    showToast(autoDuckEnabled ? 'Авто-приглушення фільму увімкнено' : 'Авто-приглушення вимкнено', 'info');
}

function setMediaVolumeSmooth(targetNorm) {
    const v = Math.max(0, Math.min(1, targetNorm));
    if (htmlVideo) {
        try { htmlVideo.volume = v; } catch { }
    }
    if (ytPlayer && typeof ytPlayer.setVolume === 'function') {
        try { ytPlayer.setVolume(Math.round(v * 100)); } catch { }
    }
}

function updateAutoDucking(someoneSpeaking) {
    if (!autoDuckEnabled || !inVoice) {
        if (isDucked) restoreDuckingImmediate();
        return;
    }
    const pill = document.getElementById('duck-pill');
    if (someoneSpeaking) {
        if (duckReleaseTimer) { clearTimeout(duckReleaseTimer); duckReleaseTimer = null; }
        if (!isDucked) {
            if (htmlVideo && htmlVideo.volume > 0.35) duckBaselineHtmlVol = htmlVideo.volume;
            if (ytPlayer && typeof ytPlayer.getVolume === 'function') {
                const yv = ytPlayer.getVolume();
                if (yv > 35) duckBaselineYtVol = yv;
            }
            isDucked = true;
            setMediaVolumeSmooth(Math.min(0.28, (htmlVideo ? duckBaselineHtmlVol : duckBaselineYtVol / 100) * 0.3));
            if (pill) pill.classList.add('active');
        }
    } else if (isDucked && !duckReleaseTimer) {
        duckReleaseTimer = setTimeout(() => {
            duckReleaseTimer = null;
            restoreDuckingImmediate();
        }, 750);
    }
}

function restoreDuckingImmediate() {
    if (duckReleaseTimer) { clearTimeout(duckReleaseTimer); duckReleaseTimer = null; }
    if (isDucked) {
        isDucked = false;
        if (htmlVideo) { try { htmlVideo.volume = Math.max(0.1, Math.min(1, duckBaselineHtmlVol)); } catch { } }
        if (ytPlayer && typeof ytPlayer.setVolume === 'function') {
            try { ytPlayer.setVolume(Math.max(10, Math.min(100, duckBaselineYtVol))); } catch { }
        }
    }
    const pill = document.getElementById('duck-pill');
    if (pill) pill.classList.remove('active');
}

// ============================================================
// MOVIE TINDER / BLIND ROULETTE
// ============================================================
function openRouletteModal() {
    document.getElementById('roulette-bg').classList.add('open');
    renderRoulette(roomRoulette);
}
function closeRouletteModal() {
    document.getElementById('roulette-bg').classList.remove('open');
}
function setRlSource(src, btn) {
    rlSourceType = src;
    document.querySelectorAll('#rl-src-tabs .src-tab').forEach(b => b.classList.remove('active'));
    btn.classList.add('active');
    document.getElementById('rl-url-wrap').style.display = src === 'catalog' ? 'none' : 'block';
    document.getElementById('rl-cat-wrap').style.display = src === 'catalog' ? 'block' : 'none';
    document.getElementById('rl-url').placeholder = src === 'youtube' ? 'https://www.youtube.com/watch?v=...' : 'https://.../movie.mp4 або .m3u8';
}
function addRouletteItem() {
    if (!conn || !currentRoom) return;
    let src = rlSourceType, mid = null, title = '', url = '';
    if (src === 'catalog') {
        mid = parseInt(document.getElementById('rl-cat-sel').value) || null;
        const m = catalogMedia.find(x => x.id === mid);
        if (!m) return showToast('Оберіть фільм із Кінозалу', 'warning');
        title = m.title;
        const defTr = (m.audioTracks || []).find(a => a.trackKind === 'VideoDub' && a.isDefault)
                   || (m.audioTracks || []).find(a => a.trackKind === 'VideoDub');
        url = defTr ? defTr.streamUrl : (m.streamUrl || '');
        if (!url) return showToast('У цього фільму ще немає відеопотоку', 'warning');
    } else {
        url = document.getElementById('rl-url').value.trim();
        title = document.getElementById('rl-title').value.trim() || 'Варіант відео';
        if (!url) return showToast('Вставте посилання на відео', 'warning');
    }
    conn.invoke('AddRouletteCandidate', currentRoom.code, src, mid, title, url).catch(() => {});
    document.getElementById('rl-title').value = '';
    document.getElementById('rl-url').value = '';
}
function removeRouletteItem(id) {
    if (conn && currentRoom) conn.invoke('RemoveRouletteCandidate', currentRoom.code, id).catch(() => {});
}
function startRouletteSwipe() {
    if (conn && currentRoom) conn.invoke('StartRouletteSwipe', currentRoom.code).catch(() => {});
}
function castSwipe(id, liked) {
    if (conn && currentRoom) conn.invoke('CastRouletteSwipe', currentRoom.code, id, liked).catch(() => {});
}
function resetRoulette(clearAll) {
    if (conn && currentRoom) conn.invoke('ResetRoulette', currentRoom.code, !!clearAll).catch(() => {});
}
function playRouletteWinner() {
    if (conn && currentRoom) {
        conn.invoke('PlayRouletteWinner', currentRoom.code).catch(() => {});
        closeRouletteModal();
    }
}

function renderRoulette(r) {
    roomRoulette = r || { phase: 'lobby', winnerId: '', exactMatch: false, participantsCount: 1, candidates: [] };
    const cands = roomRoulette.candidates || [];
    const badge = document.getElementById('rl-btn-badge');
    if (badge) {
        badge.textContent = roomRoulette.phase === 'swiping' ? '🔥' : (cands.length > 0 ? `(${cands.length})` : '');
    }

    const pLobby = document.getElementById('rl-phase-lobby');
    const pSwipe = document.getElementById('rl-phase-swipe');
    const pResult = document.getElementById('rl-phase-result');
    if (!pLobby) return;

    pLobby.style.display = roomRoulette.phase === 'lobby' ? 'block' : 'none';
    pSwipe.style.display = roomRoulette.phase === 'swiping' ? 'block' : 'none';
    pResult.style.display = roomRoulette.phase === 'result' ? 'block' : 'none';

    const myUidNum = parseInt(uid) || 0;

    if (roomRoulette.phase === 'lobby') {
        const listEl = document.getElementById('rl-list');
        listEl.innerHTML = cands.map((c, idx) => `
            <div class="part-row">
                <div style="min-width:0;">
                    <div style="font-weight:700;font-size:13px;">${idx + 1}. ${escapeHtml(c.title)}</div>
                    <div style="font-size:11.5px;color:#a1a1aa;">Додав: ${escapeHtml(c.addedBy)} • ${escapeHtml(c.sourceType)}</div>
                </div>
                ${(isHost || c.addedByUserId === myUidNum) ? `<button class="d-btn-outline" style="padding:3px 8px;" onclick="removeRouletteItem('${escapeJsArg(c.id)}')">×</button>` : ''}
            </div>`).join('') || '<div style="text-align:center;color:#a1a1aa;font-size:13px;padding:14px;">Варіантів поки немає. Додайте хоча б 2!</div>';

        const sBtn = document.getElementById('rl-start-btn');
        const clBtn = document.getElementById('rl-clear-btn');
        if (sBtn) sBtn.style.display = canControlPlayer() ? 'block' : 'none';
        if (clBtn) clBtn.style.display = canControlPlayer() ? 'block' : 'none';
    } else if (roomRoulette.phase === 'swiping') {
        const remaining = cands.filter(c => !(c.likedBy || []).includes(myUidNum) && !(c.dislikedBy || []).includes(myUidNum));
        const doneCount = cands.length - remaining.length;
        const stage = document.getElementById('rl-swipe-stage');

        if (remaining.length > 0) {
            const cur = remaining[0];
            stage.innerHTML = `
                <div style="display:flex;justify-content:space-between;font-size:12px;color:#a1a1aa;margin-bottom:6px;">
                    <span>Сліпий свайп (інші не бачать ваш вибір)</span>
                    <span>${doneCount + 1} / ${cands.length}</span>
                </div>
                <div class="tinder-card">
                    <span class="pill pill-amber" style="margin-bottom:8px;">${escapeHtml(cur.sourceType.toUpperCase())}</span>
                    <h4>${escapeHtml(cur.title)}</h4>
                    <div style="font-size:12.5px;color:#a1a1aa;">Запропонував: ${escapeHtml(cur.addedBy)}</div>
                    <div class="tinder-actions">
                        <button type="button" class="tinder-no" onclick="castSwipe('${escapeJsArg(cur.id)}', false)">👎 Пропустити (←)</button>
                        <button type="button" class="tinder-yes" onclick="castSwipe('${escapeJsArg(cur.id)}', true)">❤️ Хочу! (→)</button>
                    </div>
                </div>`;
        } else {
            stage.innerHTML = `
                <div class="tinder-card">
                    <h4>Ви проголосували за всі ${cands.length} варіанти!</h4>
                    <div style="font-size:13px;color:#a1a1aa;margin-top:6px;">Чекаємо на решту учасників кімнати… Щойно буде 100% збіг або всі закінчать, з'явиться переможець.</div>
                    ${canControlPlayer() ? `<button class="d-btn-outline" style="margin-top:14px;" onclick="resetRoulette(false)">Повернутись до списку</button>` : ''}
                </div>`;
        }
    } else if (roomRoulette.phase === 'result') {
        const winner = cands.find(c => c.id === roomRoulette.winnerId) || cands[0];
        const ranked = [...cands].sort((a, b) => (b.likesCount || 0) - (a.likesCount || 0));
        const st = document.getElementById('rl-result-stage');
        st.innerHTML = `
            <div class="tinder-card" style="border-color:#22c55e;">
                <div style="font-size:13px;font-weight:700;color:#4ade80;margin-bottom:6px;">
                    ${roomRoulette.exactMatch ? '💘 100% ЗБІГ УСІЄЇ КОМПАНІЇ!' : '🎲 ПЕРЕМОЖЕЦЬ РУЛЕТКИ'}
                </div>
                <h4>${escapeHtml(winner?.title || 'Переможець')}</h4>
                <div style="font-size:13px;color:#d4d4d8;margin-top:4px;">❤️ ${winner?.likesCount || 0} / ${roomRoulette.participantsCount} (${winner?.matchPercent || 0}% збіг)</div>
                ${canControlPlayer() ? `
                    <div style="display:flex;gap:8px;margin-top:16px;justify-content:center;flex-wrap:wrap;">
                        <button class="d-btn-green" style="padding:10px 18px;" onclick="playRouletteWinner()">▶ Запустити переможця зараз</button>
                        <button class="d-btn-outline" onclick="resetRoulette(false)">Зіграти ще</button>
                    </div>` : ''}
            </div>
            <div style="font-size:12px;color:#a1a1aa;margin:10px 0 6px 0;">Усі результати:</div>
            ${ranked.map((c, i) => `
                <div class="part-row">
                    <span style="font-size:13px;">${i + 1}. ${escapeHtml(c.title)}</span>
                    <span style="font-size:12px;color:#4ade80;font-weight:700;">❤️ ${c.likesCount} (${c.matchPercent}%)</span>
                </div>`).join('')}`;
    }
}

// Keyboard ArrowLeft / ArrowRight support during Movie Tinder swiping
document.addEventListener('keydown', (e) => {
    const bg = document.getElementById('roulette-bg');
    if (!bg || !bg.classList.contains('open') || roomRoulette.phase !== 'swiping') return;
    const myUidNum = parseInt(uid) || 0;
    const rem = (roomRoulette.candidates || []).filter(c => !(c.likedBy || []).includes(myUidNum) && !(c.dislikedBy || []).includes(myUidNum));
    if (!rem.length) return;
    if (e.key === 'ArrowLeft') { e.preventDefault(); castSwipe(rem[0].id, false); }
    else if (e.key === 'ArrowRight') { e.preventDefault(); castSwipe(rem[0].id, true); }
});

// ============================================================
// SHARED MOMENTS + POST-WATCH PNG SUMMARY CARD
// ============================================================
function getCurrentPlayerSec() {
    if (htmlVideo && Number.isFinite(htmlVideo.currentTime)) return htmlVideo.currentTime;
    if (ytPlayer && typeof ytPlayer.getCurrentTime === 'function') return ytPlayer.getCurrentTime() || 0;
    return currentRoom?.positionSeconds || 0;
}

function tryCaptureVideoFrame() {
    if (!htmlVideo || htmlVideo.readyState < 2 || !htmlVideo.videoWidth) return '';
    try {
        const c = document.createElement('canvas');
        c.width = 360;
        c.height = Math.max(140, Math.round(360 * (htmlVideo.videoHeight / htmlVideo.videoWidth)));
        const ctx = c.getContext('2d');
        ctx.drawImage(htmlVideo, 0, 0, c.width, c.height);
        const dataUrl = c.toDataURL('image/jpeg', 0.62);
        return dataUrl.length <= 80000 ? dataUrl : '';
    } catch {
        return ''; // Cross-origin video streams cannot be captured to canvas
    }
}

function openMomentModal() {
    momTimeSec = getCurrentPlayerSec();
    momFrameData = tryCaptureVideoFrame();
    document.getElementById('mom-time-info').textContent = `Таймкод: ${formatTime(momTimeSec)} • ${currentRoom?.videoTitle || ''}`;
    const img = document.getElementById('mom-frame-prev');
    if (momFrameData) { img.src = momFrameData; img.style.display = 'block'; }
    else { img.style.display = 'none'; }
    document.getElementById('mom-caption').value = '';
    document.getElementById('moment-bg').classList.add('open');
    setTimeout(() => document.getElementById('mom-caption').focus(), 60);
}
function closeMomentModal() { document.getElementById('moment-bg').classList.remove('open'); }
function pickMomEmoji(em, btn) {
    momEmoji = em;
    document.querySelectorAll('.emoji-pick').forEach(b => b.classList.remove('active'));
    btn.classList.add('active');
}
function submitMoment() {
    if (!conn || !currentRoom) return;
    const cap = document.getElementById('mom-caption').value.trim() || 'Топ момент!';
    conn.invoke('SaveWatchMoment', currentRoom.code, momTimeSec, cap, momEmoji, momFrameData).catch(() => {});
    closeMomentModal();
    showToast('Момент збережено у стрічку кімнати!', 'success');
}
function deleteMoment(id) {
    if (conn && currentRoom) conn.invoke('DeleteWatchMoment', currentRoom.code, id).catch(() => {});
}

function renderMoments(list) {
    roomMoments = list || [];
    const cnt = document.getElementById('mom-cnt');
    if (cnt) cnt.textContent = roomMoments.length;
    const box = document.getElementById('moments-list');
    if (!box) return;
    if (!roomMoments.length) {
        box.innerHTML = '<div style="text-align:center;color:#a1a1aa;font-size:13px;padding:24px 10px;">Моментів ще немає.<br>Натисніть «📸 Момент» під відео, щоб зберегти смішну або епічну сцену!</div>';
        return;
    }
    const myUidNum = parseInt(uid) || 0;
    box.innerHTML = roomMoments.map(m => `
        <div class="moment-card">
            ${m.frameDataUrl ? `<img src="${m.frameDataUrl}" alt="">` : ''}
            <div style="display:flex;justify-content:space-between;align-items:center;gap:6px;">
                <button type="button" class="tc-link" onclick="jumpToTimecode(${Math.floor(m.timeSeconds)})">▶ ${escapeHtml(m.timeLabel)}</button>
                <div style="display:flex;align-items:center;gap:6px;">
                    <span style="font-size:11px;color:#a1a1aa;">${escapeHtml(m.author)}</span>
                    ${(isHost || m.userId === myUidNum) ? `<button class="d-btn-outline" style="padding:1px 6px;font-size:11px;" onclick="deleteMoment('${escapeJsArg(m.id)}')">×</button>` : ''}
                </div>
            </div>
            <div style="font-size:13px;color:#f4f4f5;">${escapeHtml(m.emoji)} ${escapeHtml(m.caption)}</div>
        </div>`).join('');
    if (document.getElementById('summary-bg')?.classList.contains('open')) drawSummaryCanvas();
}

function openSummaryModal() {
    document.getElementById('sum-title').textContent = currentRoom?.videoTitle || 'Фільм';
    document.getElementById('summary-bg').classList.add('open');
    renderRatings(roomRatings);
    drawSummaryCanvas();
}
function closeSummaryModal() { document.getElementById('summary-bg').classList.remove('open'); }

function submitMyRating(score) {
    if (conn && currentRoom) conn.invoke('SubmitRoomRating', currentRoom.code, score).catch(() => {});
}

function renderRatings(r) {
    roomRatings = r || { average: 0, count: 0, entries: [] };
    const myUidNum = parseInt(uid) || 0;
    const myEntry = (roomRatings.entries || []).find(e => e.userId === myUidNum);
    const grid = document.getElementById('sum-score-grid');
    if (grid) {
        grid.innerHTML = Array.from({ length: 10 }, (_, i) => i + 1).map(n =>
            `<button type="button" class="score-btn ${myEntry?.score === n ? 'active' : ''}" onclick="submitMyRating(${n})">${n}</button>`
        ).join('');
    }
    const box = document.getElementById('sum-ratings-box');
    if (box) {
        if (!roomRatings.count) {
            box.innerHTML = '<span style="color:#a1a1aa;">Оцінок поки немає — оберіть бал від 1 до 10 вище!</span>';
        } else {
            box.innerHTML = `
                <div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:6px;">
                    <strong>Середня оцінка компанії</strong>
                    <span style="font-size:17px;font-weight:700;color:#fbbf24;">★ ${roomRatings.average} / 10</span>
                </div>
                <div style="display:flex;gap:6px;flex-wrap:wrap;">
                    ${roomRatings.entries.map(e => `<span class="pill pill-gray" style="background:#262634;color:#e4e4e7;">${escapeHtml(e.username)}: <b>${e.score}/10</b></span>`).join('')}
                </div>`;
        }
    }
    if (document.getElementById('summary-bg')?.classList.contains('open')) drawSummaryCanvas();
}

function drawSummaryCanvas() {
    const c = document.getElementById('summary-canvas');
    if (!c) return;
    const ctx = c.getContext('2d');
    const W = c.width, H = c.height;

    // Rich dark cinema gradient background
    const bg = ctx.createLinearGradient(0, 0, W, H);
    bg.addColorStop(0, '#13131a');
    bg.addColorStop(0.5, '#191622');
    bg.addColorStop(1, '#111116');
    ctx.fillStyle = bg;
    ctx.fillRect(0, 0, W, H);

    // Soft crimson spotlight glow
    const glow = ctx.createRadialGradient(W * 0.8, 120, 20, W * 0.8, 120, 420);
    glow.addColorStop(0, 'rgba(225, 29, 72, 0.28)');
    glow.addColorStop(1, 'rgba(225, 29, 72, 0)');
    ctx.fillStyle = glow;
    ctx.fillRect(0, 0, W, H);

    // Outer frame
    ctx.strokeStyle = 'rgba(255,255,255,0.12)';
    ctx.lineWidth = 3;
    ctx.strokeRect(28, 28, W - 56, H - 56);

    // Brand header
    ctx.fillStyle = '#e11d48';
    ctx.beginPath(); ctx.arc(72, 84, 9, 0, Math.PI * 2); ctx.fill();
    ctx.fillStyle = '#f4f4f5';
    ctx.font = '700 26px Inter, Arial, sans-serif';
    ctx.fillText('TERASA · WATCH TOGETHER', 94, 93);
    ctx.fillStyle = '#9ca3af';
    ctx.font = '500 20px Inter, Arial, sans-serif';
    ctx.fillText(new Date().toLocaleDateString('uk-UA'), W - 180, 93);

    // Movie title (wrap up to 2 lines)
    ctx.fillStyle = '#ffffff';
    ctx.font = '700 44px Inter, Arial, sans-serif';
    const title = currentRoom?.videoTitle || 'Спільний перегляд';
    const words = title.split(' ');
    let line1 = '', line2 = '';
    for (const wd of words) {
        if ((line1 + ' ' + wd).trim().length <= 26) line1 = (line1 + ' ' + wd).trim();
        else line2 = (line2 + ' ' + wd).trim();
    }
    ctx.fillText(line1, 64, 185);
    if (line2) ctx.fillText(line2.slice(0, 28), 64, 240);

    ctx.fillStyle = '#a1a1aa';
    ctx.font = '500 22px Inter, Arial, sans-serif';
    ctx.fillText(`Кімната: ${currentRoom?.name || ''}  •  Глядачів: ${roomParticipants.length}`, 64, line2 ? 286 : 235);

    // Rating Box
    const rTop = line2 ? 325 : 280;
    ctx.fillStyle = 'rgba(255,255,255,0.05)';
    ctx.fillRect(64, rTop, W - 128, 170);
    ctx.strokeStyle = 'rgba(255,255,255,0.1)';
    ctx.lineWidth = 2;
    ctx.strokeRect(64, rTop, W - 128, 170);

    ctx.fillStyle = '#fbbf24';
    ctx.font = '700 58px Inter, Arial, sans-serif';
    ctx.fillText(roomRatings.count > 0 ? `★ ${roomRatings.average} / 10` : '★ — / 10', 92, rTop + 82);

    ctx.fillStyle = '#d4d4d8';
    ctx.font = '500 22px Inter, Arial, sans-serif';
    const rLine = roomRatings.count > 0
        ? roomRatings.entries.slice(0, 5).map(e => `${e.username}: ${e.score}/10`).join('   ·   ')
        : 'Оцініть фільм у вікні вище, щоб додати бали друзів';
    ctx.fillText(rLine.slice(0, 62), 92, rTop + 134);

    // Top Moments Section
    let y = rTop + 230;
    ctx.fillStyle = '#fda4af';
    ctx.font = '700 24px Inter, Arial, sans-serif';
    ctx.fillText(`ТОП-МОМЕНТИ ВЕЧОРА (${roomMoments.length})`, 64, y);
    y += 32;

    const topMoms = roomMoments.slice(0, 4);
    if (!topMoms.length) {
        ctx.fillStyle = '#9ca3af';
        ctx.font = '500 22px Inter, Arial, sans-serif';
        ctx.fillText('Зберігайте найкращі сцени кнопкою «📸 Момент» під плеєром', 64, y + 36);
    } else {
        topMoms.forEach(m => {
            ctx.fillStyle = 'rgba(255,255,255,0.045)';
            ctx.fillRect(64, y, W - 128, 92);
            ctx.fillStyle = '#fda4af';
            ctx.font = '700 21px Consolas, monospace';
            ctx.fillText(m.timeLabel, 86, y + 36);
            ctx.fillStyle = '#9ca3af';
            ctx.font = '500 19px Inter, Arial, sans-serif';
            ctx.fillText(`— ${m.author}`, 180, y + 36);
            ctx.fillStyle = '#ffffff';
            ctx.font = '600 23px Inter, Arial, sans-serif';
            ctx.fillText(`${m.emoji} ${m.caption}`.slice(0, 52), 86, y + 72);
            y += 108;
        });
    }

    // Footer
    ctx.fillStyle = '#71717a';
    ctx.font = '500 19px Inter, Arial, sans-serif';
    ctx.fillText('Створено безкоштовно в Terasa Watch Together', 64, H - 56);
}

function downloadSummaryPng() {
    drawSummaryCanvas();
    const c = document.getElementById('summary-canvas');
    const a = document.createElement('a');
    a.download = `terasa_watch_summary_${Date.now()}.png`;
    a.href = c.toDataURL('image/png');
    a.click();
    showToast('PNG-картку підсумку збережено!', 'success');
}

function copySummaryTelegram() {
    const lines = [
        `🎬 Підсумок вечора в Terasa Watch Together`,
        `Фільм: ${currentRoom?.videoTitle || ''}`,
        roomRatings.count > 0
            ? `⭐ Оцінка компанії: ${roomRatings.average}/10 (${roomRatings.entries.map(e => `${e.username} ${e.score}`).join(', ')})`
            : `⭐ Оцінок ще немає`,
        ...(roomMoments.length ? ['', '📸 Топ-моменти:', ...roomMoments.slice(0, 5).map(m => `• [${m.timeLabel}] ${m.emoji} ${m.caption} (${m.author})`)] : [])
    ];
    navigator.clipboard?.writeText(lines.join('\n'));
    showToast('Підсумок скопійовано для Telegram!', 'success');
}


// ============================================================
// DOCUMENT PICTURE-IN-PICTURE API (Floating Video + Live Chat + Mic)
// ============================================================
let activePipWindow = null;
let pipVideoPlaceholder = null;

function updatePipButtonState(open) {
    const btn = document.getElementById('btn-doc-pip');
    if (!btn) return;
    btn.textContent = open ? '↩ Повернути вікно' : '🪟 Міні-вікно';
    btn.style.borderColor = open ? '#e11d48' : '';
}

window.closeDocumentPiP = () => {
    if (activePipWindow && !activePipWindow.closed) {
        try { activePipWindow.close(); } catch { }
    }
    restoreVideoFromPip();
};

function restoreVideoFromPip() {
    const vbox = activePipWindow?.document?.getElementById('video-box') || document.getElementById('video-box');
    const stageCard = document.getElementById('stage-card');
    if (vbox && pipVideoPlaceholder && pipVideoPlaceholder.parentNode) {
        pipVideoPlaceholder.parentNode.replaceChild(vbox, pipVideoPlaceholder);
        pipVideoPlaceholder = null;
    } else if (vbox && stageCard && !stageCard.contains(vbox)) {
        const subBar = document.getElementById('sub-bar');
        if (subBar) stageCard.insertBefore(vbox, subBar);
        else stageCard.appendChild(vbox);
    }
    activePipWindow = null;
    updatePipButtonState(false);
}

window.syncMessageToPip = (m) => {
    if (!activePipWindow || activePipWindow.closed) return;
    const feed = activePipWindow.document.getElementById('pip-chat-feed');
    if (!feed) return;
    const row = activePipWindow.document.createElement('div');
    row.className = 'pip-msg' + (m.isSystem ? ' sys' : '');
    row.innerHTML = m.isSystem
        ? `<span>${escapeHtml(m.text)}</span>`
        : `<strong>${escapeHtml(m.sender)}:</strong> <span>${escapeHtml(m.text)}</span>`;
    feed.appendChild(row);
    while (feed.children.length > 35) feed.firstChild.remove();
    feed.scrollTop = feed.scrollHeight;
};

window.toggleDocumentPiP = async () => {
    if (activePipWindow && !activePipWindow.closed) {
        window.closeDocumentPiP();
        return;
    }

    // Native Document Picture-in-Picture (Chrome / Edge / Firefox 151+)
    if ('documentPictureInPicture' in window) {
        const videoBox = document.getElementById('video-box');
        if (!videoBox) return;

        try {
            const pipWin = await window.documentPictureInPicture.requestWindow({
                width: 460,
                height: 410
            });
            activePipWindow = pipWin;

            // Minimal crisp dark styles inside the floating mini-window
            const style = pipWin.document.createElement('style');
            style.textContent = `
                * { box-sizing: border-box; }
                html, body { margin:0; padding:0; height:100%; background:#0e0e12; color:#f4f4f5; font-family:Inter,system-ui,sans-serif; overflow:hidden; }
                .pip-shell { display:flex; flex-direction:column; height:100vh; }
                .pip-bar { display:flex; justify-content:space-between; align-items:center; gap:6px; padding:6px 10px; background:#16161d; border-bottom:1px solid #262632; font-size:12px; }
                .pip-btn { padding:4px 8px; border-radius:6px; border:1px solid #343442; background:#1f1f29; color:#f4f4f5; font-size:11.5px; font-weight:600; cursor:pointer; }
                .pip-btn:hover { border-color:#e11d48; }
                #video-box { width:100%; aspect-ratio:16/9; background:#000; position:relative; flex-shrink:0; display:grid; place-items:center; overflow:hidden; }
                #video-box video, #video-box iframe, #yt-player-host { width:100%; height:100%; border:0; }
                .reactions-layer { position:absolute; right:10px; bottom:24px; top:10px; width:80px; pointer-events:none; overflow:hidden; }
                .float-react { position:absolute; bottom:0; font-size:22px; animation: floatUp 2.1s ease-out forwards; }
                @keyframes floatUp { 0%{transform:translateY(0);opacity:1} 100%{transform:translateY(-140px);opacity:0} }
                .pip-chat { flex:1; overflow-y:auto; padding:8px 10px; display:flex; flex-direction:column; gap:5px; font-size:12px; }
                .pip-msg { background:#1a1a23; padding:5px 8px; border-radius:7px; word-break:break-word; }
                .pip-msg.sys { background:transparent; color:#9ca3af; font-size:11px; text-align:center; padding:2px; }
                .pip-form { display:flex; gap:6px; padding:7px 9px; border-top:1px solid #262632; background:#14141a; }
                .pip-inp { flex:1; padding:6px 9px; border-radius:6px; border:1px solid #323240; background:#0e0e13; color:#fff; font-size:12.5px; outline:none; }
                .pip-inp:focus { border-color:#e11d48; }
                .pip-send { padding:6px 11px; border-radius:6px; border:none; background:#e11d48; color:#fff; font-weight:700; cursor:pointer; }
            `;
            pipWin.document.head.appendChild(style);
            pipWin.document.title = `Terasa · ${currentRoom?.name || 'Watch Together'}`;

            const shell = pipWin.document.createElement('div');
            shell.className = 'pip-shell';
            shell.innerHTML = `
                <div class="pip-bar">
                    <strong style="white-space:nowrap;overflow:hidden;text-overflow:ellipsis;">${escapeHtml(currentRoom?.videoTitle || 'Watch Together')}</strong>
                    <div style="display:flex;gap:5px;flex-shrink:0;">
                        <button type="button" id="pip-mic-btn" class="pip-btn">${inVoice ? (voiceMuted ? '🔇 Мікро' : '🎙 Мікро') : '🎙 Голос'}</button>
                        <button type="button" id="pip-back-btn" class="pip-btn">↩ Назад</button>
                    </div>
                </div>
                <div id="pip-video-slot"></div>
                <div id="pip-chat-feed" class="pip-chat"></div>
                <form id="pip-chat-form" class="pip-form">
                    <input type="text" id="pip-chat-inp" class="pip-inp" placeholder="Написати в чат..." maxlength="300" autocomplete="off">
                    <button type="submit" class="pip-send">→</button>
                </form>
            `;
            pipWin.document.body.appendChild(shell);

            // Leave a tidy placeholder in the main window & move live videoBox into PiP
            pipVideoPlaceholder = document.createElement('div');
            pipVideoPlaceholder.style.cssText = 'aspect-ratio:16/9;background:#111116;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:10px;color:#a1a1aa;font-size:13.5px;';
            pipVideoPlaceholder.innerHTML = '<div>🪟 Відео відкрито в міні-вікні поверх усіх програм</div><button type="button" class="d-btn-outline" onclick="closeDocumentPiP()">Повернути на сторінку</button>';
            videoBox.parentNode.replaceChild(pipVideoPlaceholder, videoBox);

            const slot = pipWin.document.getElementById('pip-video-slot');
            slot.replaceWith(videoBox);

            // Copy last 12 chat items into mini-chat
            const mainFeed = document.getElementById('chat-feed');
            const pipFeed = pipWin.document.getElementById('pip-chat-feed');
            if (mainFeed && pipFeed) {
                Array.from(mainFeed.children).slice(-12).forEach(el => {
                    const row = pipWin.document.createElement('div');
                    row.className = 'pip-msg' + (el.classList.contains('sys') ? ' sys' : '');
                    row.textContent = el.textContent;
                    pipFeed.appendChild(row);
                });
                pipFeed.scrollTop = pipFeed.scrollHeight;
            }

            // Wire PiP controls
            pipWin.document.getElementById('pip-back-btn').onclick = () => window.closeDocumentPiP();
            const micBtn = pipWin.document.getElementById('pip-mic-btn');
            micBtn.onclick = async () => {
                if (!inVoice) await toggleVoiceChat(false);
                else await toggleVoiceMute();
                micBtn.textContent = inVoice ? (voiceMuted ? '🔇 Мікро' : '🎙 Мікро') : '🎙 Голос';
            };
            pipWin.document.getElementById('pip-chat-form').onsubmit = (e) => {
                e.preventDefault();
                const inp = pipWin.document.getElementById('pip-chat-inp');
                const txt = (inp.value || '').trim();
                if (!txt || !conn || !currentRoom) return;
                conn.invoke('SendChat', currentRoom.code, txt).catch(() => {});
                inp.value = '';
            };

            pipWin.addEventListener('pagehide', () => restoreVideoFromPip());
            updatePipButtonState(true);
            return;
        } catch (err) {
            restoreVideoFromPip();
            showToast('Не вдалося відкрити міні-вікно: ' + (err?.message || ''), 'warning');
        }
    }

    // Fallback: standard Video Picture-in-Picture for HTML5 <video>
    if (htmlVideo && document.pictureInPictureEnabled && typeof htmlVideo.requestPictureInPicture === 'function') {
        try {
            if (document.pictureInPictureElement) await document.exitPictureInPicture();
            else await htmlVideo.requestPictureInPicture();
            return;
        } catch { }
    }
    showToast('Міні-вікно поверх усіх програм підтримується в Chrome, Edge та Firefox 151+', 'info');
};
